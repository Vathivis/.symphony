using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Symphony.Workspace;

namespace Symphony.Codex;

public sealed partial class CodexAppServerClient(
	IAppServerProcessFactory processFactory,
	TimeProvider timeProvider,
	ILogger<CodexAppServerClient> logger) : ICodexAppServerClient {
	public async Task<ICodexSession> StartSessionAsync(
		CodexSessionOptions options,
		Func<CodexEvent, ValueTask> onEvent,
		CancellationToken cancellationToken) {
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(onEvent);

		IAppServerProcess process;
		try {
			process = processFactory.Start(options.Process);
		}
		catch (WorkspaceException exception) {
			await EmitLaunchFailureAsync(onEvent).ConfigureAwait(false);
			throw new CodexClientException(
				CodexErrorCategory.InvalidWorkspaceCwd,
				exception.Message,
				exception);
		}
		catch (CodexClientException) {
			await EmitLaunchFailureAsync(onEvent).ConfigureAwait(false);
			throw;
		}

		var session = new CodexAppServerSession(
			process,
			options,
			onEvent,
			timeProvider,
			logger);
		try {
			await session.InitializeAsync(cancellationToken).ConfigureAwait(false);
			return session;
		}
		catch {
			await session.EmitStartupFailedAsync().ConfigureAwait(false);
			await session.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	private async ValueTask EmitLaunchFailureAsync(Func<CodexEvent, ValueTask> onEvent) {
		try {
			await onEvent(new CodexEvent(
				"startup_failed",
				timeProvider.GetUtcNow(),
				null)).ConfigureAwait(false);
		}
		catch (Exception exception) {
			LogEventSinkFailed(logger, "startup_failed", exception);
		}
	}

	private sealed class CodexAppServerSession : ICodexSession {
		private const int MaximumProtocolLineCharacters = 10 * 1024 * 1024;
		private const int MaximumStderrLineCharacters = 4 * 1024;
		private const int UnsupportedRequestErrorCode = -32_601;

		private readonly IAppServerProcess _process;
		private readonly CodexSessionOptions _options;
		private readonly Func<CodexEvent, ValueTask> _onEvent;
		private readonly TimeProvider _timeProvider;
		private readonly ILogger _logger;
		private readonly CancellationTokenSource _lifetime = new();
		private readonly SemaphoreSlim _writeLock = new(1, 1);
		private readonly SemaphoreSlim _turnLock = new(1, 1);
		private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pendingResponses = [];
		private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _turnCompletions = [];
		private readonly ConcurrentDictionary<string, JsonElement> _earlyTurnCompletions = [];
		private readonly Channel<bool> _outputSignals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) {
			FullMode = BoundedChannelFullMode.DropOldest,
			SingleReader = true,
			SingleWriter = true
		});
		private readonly Task _readerTask;
		private readonly Task _stderrTask;
		private readonly Task<int> _exitTask;
		private long _nextRequestId;
		private bool _disposed;

		public CodexAppServerSession(
			IAppServerProcess process,
			CodexSessionOptions options,
			Func<CodexEvent, ValueTask> onEvent,
			TimeProvider timeProvider,
			ILogger logger) {
			_process = process;
			_options = options;
			_onEvent = onEvent;
			_timeProvider = timeProvider;
			_logger = logger;
			_readerTask = ReadProtocolAsync(_lifetime.Token);
			_stderrTask = ReadStandardErrorAsync(_lifetime.Token);
			_exitTask = ObserveExitAsync();
		}

		public string ThreadId { get; private set; } = string.Empty;
		public int ProcessId => _process.ProcessId;

		public async Task InitializeAsync(CancellationToken cancellationToken) {
			var initializeResult = await SendRequestAsync(
				"initialize",
				new JsonObject {
					["clientInfo"] = new JsonObject {
						["name"] = ".symphony",
						["title"] = ".symphony",
						["version"] = "0.1.0"
					},
					["capabilities"] = new JsonObject { ["experimentalApi"] = true }
				},
				TimeSpan.FromMilliseconds(_options.Config.ReadTimeoutMs),
				cancellationToken).ConfigureAwait(false);
			_ = initializeResult;

			await SendNotificationAsync(
				"initialized",
				[],
				cancellationToken).ConfigureAwait(false);

			var threadResult = await SendRequestAsync(
				"thread/start",
				new JsonObject {
					["cwd"] = _process.AgentWorkingDirectory,
					["approvalPolicy"] = _options.Config.ApprovalPolicy.DeepClone(),
					["sandbox"] = _options.Config.ThreadSandbox,
					["serviceName"] = ".symphony"
				},
				TimeSpan.FromMilliseconds(_options.Config.ReadTimeoutMs),
				cancellationToken).ConfigureAwait(false);

			if (threadResult.ValueKind != JsonValueKind.Object
				|| !threadResult.TryGetProperty("thread", out var thread)
				|| !TryGetString(thread, "id", out var threadId)) {
				throw new CodexClientException(
					CodexErrorCategory.ResponseError,
					"thread/start response did not contain thread.id.");
			}

			ThreadId = threadId;
		}

		public async Task<CodexTurnResult> RunTurnAsync(
			string prompt,
			CancellationToken cancellationToken) {
			ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
			await _turnLock.WaitAsync(cancellationToken).ConfigureAwait(false);
			string? turnId = null;
			try {
				var turnResult = await SendRequestAsync(
					"turn/start",
					new JsonObject {
						["threadId"] = ThreadId,
						["input"] = new JsonArray
						{
							new JsonObject
							{
								["type"] = "text",
								["text"] = prompt
							}
						},
						["cwd"] = _process.AgentWorkingDirectory,
						["approvalPolicy"] = _options.Config.ApprovalPolicy.DeepClone(),
						["sandboxPolicy"] = CreateTurnSandboxPolicy()
					},
					TimeSpan.FromMilliseconds(_options.Config.ReadTimeoutMs),
					cancellationToken).ConfigureAwait(false);

				if (turnResult.ValueKind != JsonValueKind.Object
					|| !turnResult.TryGetProperty("turn", out var turn)
					|| !TryGetString(turn, "id", out turnId)) {
					throw new CodexClientException(
						CodexErrorCategory.ResponseError,
						"turn/start response did not contain turn.id.");
				}

				while (_outputSignals.Reader.TryRead(out _)) {
				}

				var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
				if (!_turnCompletions.TryAdd(turnId, completion)) {
					throw new CodexClientException(
						CodexErrorCategory.ResponseError,
						$"Turn '{turnId}' is already active.");
				}

				if (_earlyTurnCompletions.TryRemove(turnId, out var earlyCompletion)) {
					completion.TrySetResult(earlyCompletion);
				}

				var sessionId = $"{ThreadId}-{turnId}";
				await EmitEventAsync(new CodexEvent(
					"session_started",
					_timeProvider.GetUtcNow(),
					ProcessId,
					ThreadId,
					turnId,
					sessionId)).ConfigureAwait(false);

				JsonElement completedTurn;
				try {
					completedTurn = await WaitForTurnCompletionAsync(
						completion.Task,
						turnId,
						cancellationToken).ConfigureAwait(false);
				}
				finally {
					_turnCompletions.TryRemove(turnId, out _);
				}

				var status = TryGetString(completedTurn, "status", out var completedStatus)
					? completedStatus
					: throw new CodexClientException(
						CodexErrorCategory.ResponseError,
						"turn/completed notification did not contain turn.status.");

				return status switch {
					"completed" => new CodexTurnResult(ThreadId, turnId, sessionId, status),
					"interrupted" => throw new CodexClientException(
						CodexErrorCategory.TurnCancelled,
						$"Codex turn '{turnId}' was interrupted."),
					"failed" => throw new CodexClientException(
						CodexErrorCategory.TurnFailed,
						GetTurnError(completedTurn)),
					_ => throw new CodexClientException(
						CodexErrorCategory.ResponseError,
						$"Codex turn '{turnId}' completed with unknown status '{status}'.")
				};
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				if (turnId is not null) {
					await BestEffortInterruptAsync(turnId).ConfigureAwait(false);
				}

				throw;
			}
			finally {
				_turnLock.Release();
			}
		}

		public async Task InterruptAsync(string turnId, CancellationToken cancellationToken) {
			ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
			_ = await SendRequestAsync(
				"turn/interrupt",
				new JsonObject {
					["threadId"] = ThreadId,
					["turnId"] = turnId
				},
				TimeSpan.FromMilliseconds(_options.Config.ReadTimeoutMs),
				cancellationToken).ConfigureAwait(false);
		}

		public async ValueTask DisposeAsync() {
			if (_disposed) {
				return;
			}

			_disposed = true;
			_lifetime.Cancel();
			_process.Kill();
			await IgnoreTeardownExceptionAsync(_readerTask).ConfigureAwait(false);
			await IgnoreTeardownExceptionAsync(_stderrTask).ConfigureAwait(false);
			await IgnoreTeardownExceptionAsync(_exitTask).ConfigureAwait(false);
			await _process.DisposeAsync().ConfigureAwait(false);
			_lifetime.Dispose();
			_writeLock.Dispose();
			_turnLock.Dispose();
		}

		public ValueTask EmitStartupFailedAsync() => EmitEventAsync(new CodexEvent(
			"startup_failed",
			_timeProvider.GetUtcNow(),
			ProcessId));

		private async Task<JsonElement> WaitForTurnCompletionAsync(
			Task<JsonElement> completion,
			string turnId,
			CancellationToken cancellationToken) {
			var silenceTimeout = TimeSpan.FromMilliseconds(_options.Config.TurnTimeoutMs);
			while (true) {
				using var iterationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				var signal = _outputSignals.Reader.ReadAsync(iterationSource.Token).AsTask();
				var delay = Task.Delay(silenceTimeout, _timeProvider, iterationSource.Token);
				var winner = await Task.WhenAny(completion, signal, _exitTask, delay).ConfigureAwait(false);
				await iterationSource.CancelAsync().ConfigureAwait(false);

				if (winner == completion) {
					return await completion.ConfigureAwait(false);
				}

				if (winner == _exitTask) {
					var exitCode = await _exitTask.ConfigureAwait(false);
					throw new CodexClientException(
						CodexErrorCategory.PortExit,
						$"Codex app-server exited with code {exitCode} during turn '{turnId}'.");
				}

				if (winner == delay) {
					await BestEffortInterruptAsync(turnId).ConfigureAwait(false);
					throw new CodexClientException(
						CodexErrorCategory.TurnTimeout,
						$"Codex turn '{turnId}' produced no output for {_options.Config.TurnTimeoutMs} ms.");
				}

				try {
					await signal.ConfigureAwait(false);
				}
				catch (ChannelClosedException exception) {
					throw new CodexClientException(
						CodexErrorCategory.PortExit,
						"Codex app-server closed its protocol output during the active turn.",
						exception);
				}
			}
		}

		private async Task<JsonElement> SendRequestAsync(
			string method,
			JsonObject parameters,
			TimeSpan timeout,
			CancellationToken cancellationToken) {
			var id = Interlocked.Increment(ref _nextRequestId);
			var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
			if (!_pendingResponses.TryAdd(id, response)) {
				throw new InvalidOperationException($"Duplicate JSON-RPC request id {id}.");
			}

			try {
				await WriteMessageAsync(new JsonObject {
					["id"] = id,
					["method"] = method,
					["params"] = parameters
				}, cancellationToken).ConfigureAwait(false);

				try {
					return await response.Task.WaitAsync(timeout, _timeProvider, cancellationToken).ConfigureAwait(false);
				}
				catch (TimeoutException exception) {
					throw new CodexClientException(
						CodexErrorCategory.ResponseTimeout,
						$"Codex app-server did not answer '{method}' within {timeout.TotalMilliseconds} ms.",
						exception);
				}
			}
			finally {
				_pendingResponses.TryRemove(id, out _);
			}
		}

		private Task SendNotificationAsync(
			string method,
			JsonObject parameters,
			CancellationToken cancellationToken) => WriteMessageAsync(new JsonObject {
				["method"] = method,
				["params"] = parameters
			}, cancellationToken);

		private async Task WriteMessageAsync(JsonObject message, CancellationToken cancellationToken) {
			var line = message.ToJsonString();
			await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				await _process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
				await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is IOException or ObjectDisposedException) {
				throw new CodexClientException(
					CodexErrorCategory.PortExit,
					"Could not write to the Codex app-server protocol stream.",
					exception);
			}
			finally {
				_writeLock.Release();
			}
		}

		private async Task ReadProtocolAsync(CancellationToken cancellationToken) {
			try {
				while (true) {
					var line = await _process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
					if (line is null) {
						if (!cancellationToken.IsCancellationRequested) {
							FailPending(new CodexClientException(
								CodexErrorCategory.PortExit,
								"Codex app-server closed its protocol output."));
							_process.Kill();
						}

						break;
					}

					_outputSignals.Writer.TryWrite(true);
					if (line.Length > MaximumProtocolLineCharacters) {
						throw new CodexClientException(
							CodexErrorCategory.MalformedMessage,
							"Codex app-server emitted a protocol line larger than 10 MB.");
					}

					if (string.IsNullOrWhiteSpace(line)) {
						continue;
					}

					using var document = JsonDocument.Parse(line);
					await HandleMessageAsync(document.RootElement).ConfigureAwait(false);
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			}
			catch (Exception exception) when (exception is JsonException or CodexClientException or IOException) {
				await EmitEventAsync(new CodexEvent(
					"malformed",
					_timeProvider.GetUtcNow(),
					ProcessId,
					ThreadId.Length == 0 ? null : ThreadId,
					Message: exception.Message)).ConfigureAwait(false);
				FailPending(exception is CodexClientException codexException
					? codexException
					: new CodexClientException(
						CodexErrorCategory.MalformedMessage,
						"Codex app-server protocol stream became invalid.",
						exception));
				_process.Kill();
			}
			finally {
				_outputSignals.Writer.TryComplete();
			}
		}

		private async Task HandleMessageAsync(JsonElement message) {
			if (message.ValueKind != JsonValueKind.Object) {
				throw new CodexClientException(
					CodexErrorCategory.MalformedMessage,
					"Codex app-server message is not a JSON object.");
			}

			if (message.TryGetProperty("method", out var methodNode)
				&& methodNode.ValueKind == JsonValueKind.String) {
				var method = methodNode.GetString()!;
				if (message.TryGetProperty("id", out var requestId)) {
					await HandleServerRequestAsync(method, requestId, message).ConfigureAwait(false);
				}
				else {
					await HandleNotificationAsync(method, message).ConfigureAwait(false);
				}

				return;
			}

			if (!message.TryGetProperty("id", out var idNode) || !idNode.TryGetInt64(out var id)) {
				throw new CodexClientException(
					CodexErrorCategory.MalformedMessage,
					"Codex app-server response has no numeric id.");
			}

			if (!_pendingResponses.TryGetValue(id, out var pending)) {
				return;
			}

			if (message.TryGetProperty("error", out var error)) {
				var errorMessage = TryGetString(error, "message", out var text)
					? text
					: "unknown protocol error";
				pending.TrySetException(new CodexClientException(
					CodexErrorCategory.ResponseError,
					$"Codex app-server returned an error: {errorMessage}"));
				return;
			}

			if (!message.TryGetProperty("result", out var result)) {
				pending.TrySetException(new CodexClientException(
					CodexErrorCategory.ResponseError,
					"Codex app-server response has neither result nor error."));
				return;
			}

			pending.TrySetResult(result.Clone());
		}

		private async Task HandleNotificationAsync(string method, JsonElement message) {
			var parameters = TryGetProperty(message, "params", out var value) ? value : default;
			var threadId = TryGetString(parameters, "threadId", out var parsedThreadId) ? parsedThreadId : ThreadId;
			var turnId = TryGetString(parameters, "turnId", out var parsedTurnId)
				? parsedTurnId
				: TryGetProperty(parameters, "turn", out var turn)
					&& TryGetString(turn, "id", out var nestedTurnId)
						? nestedTurnId
						: null;
			var sessionId = threadId.Length > 0 && turnId is not null ? $"{threadId}-{turnId}" : null;
			string eventName;
			string? eventMessage = null;
			CodexTokenUsage? usage = null;
			JsonObject? rateLimits = null;

			switch (method) {
				case "turn/completed":
					eventName = TryGetProperty(parameters, "turn", out var completedTurnForStatus)
						&& TryGetString(completedTurnForStatus, "status", out var notificationStatus)
						? notificationStatus switch {
							"failed" => "turn_failed",
							"interrupted" => "turn_cancelled",
							_ => "turn_completed"
						}
						: "turn_completed";
					if (TryGetProperty(parameters, "turn", out var completedTurn)
						&& TryGetString(completedTurn, "id", out var completedTurnId)) {
						var clone = completedTurn.Clone();
						if (_turnCompletions.TryGetValue(completedTurnId, out var completion)) {
							completion.TrySetResult(clone);
						}
						else {
							_earlyTurnCompletions[completedTurnId] = clone;
							if (_turnCompletions.TryGetValue(completedTurnId, out completion)
								&& _earlyTurnCompletions.TryRemove(completedTurnId, out var bufferedCompletion)) {
								completion.TrySetResult(bufferedCompletion);
							}
						}
					}
					break;
				case "turn/started":
					eventName = "turn_started";
					break;
				case "item/agentMessage/delta":
					eventName = "notification";
					eventMessage = TryGetString(parameters, "delta", out var delta) ? delta : null;
					break;
				case "thread/tokenUsage/updated":
					eventName = "token_usage";
					usage = ReadAbsoluteUsage(parameters);
					break;
				case "account/rateLimits/updated":
					eventName = "rate_limits";
					if (TryGetProperty(parameters, "rateLimits", out var rateLimitNode)
						&& JsonNode.Parse(rateLimitNode.GetRawText()) is JsonObject parsedRateLimits) {
						rateLimits = parsedRateLimits;
					}
					break;
				case "error":
					eventName = "error";
					eventMessage = TryGetProperty(parameters, "error", out var error)
						&& TryGetString(error, "message", out var errorText)
							? errorText
							: null;
					break;
				default:
					eventName = "notification";
					break;
			}

			await EmitEventAsync(new CodexEvent(
				eventName,
				_timeProvider.GetUtcNow(),
				ProcessId,
				threadId.Length == 0 ? null : threadId,
				turnId,
				sessionId,
				eventMessage,
				usage,
				rateLimits)).ConfigureAwait(false);
		}

		private async Task HandleServerRequestAsync(
			string method,
			JsonElement requestId,
			JsonElement message) {
			var id = JsonNode.Parse(requestId.GetRawText());
			var parameters = TryGetProperty(message, "params", out var value) ? value : default;
			JsonNode? result;
			string eventName;

			switch (method) {
				case "item/commandExecution/requestApproval":
				case "item/fileChange/requestApproval":
					result = new JsonObject { ["decision"] = "decline" };
					eventName = "approval_declined";
					break;
				case "item/permissions/requestApproval":
					result = new JsonObject { ["permissions"] = new JsonObject() };
					eventName = "approval_declined";
					break;
				case "applyPatchApproval":
				case "execCommandApproval":
					result = new JsonObject {
						["decision"] = new JsonObject {
							["denied"] = new JsonObject {
								["rejection"] = ".symphony does not grant interactive approvals."
							}
						}
					};
					eventName = "approval_declined";
					break;
				case "item/tool/requestUserInput":
					result = CreateEmptyUserInputResponse(parameters);
					eventName = "turn_input_required";
					break;
				case "item/tool/call":
					result = new JsonObject {
						["success"] = false,
						["contentItems"] = new JsonArray
						{
							new JsonObject
							{
								["type"] = "inputText",
								["text"] = "No provider-native tools are enabled for this client."
							}
						}
					};
					eventName = "unsupported_tool_call";
					break;
				default:
					await WriteMessageAsync(new JsonObject {
						["id"] = id,
						["error"] = new JsonObject {
							["code"] = UnsupportedRequestErrorCode,
							["message"] = $"Unsupported app-server request '{method}'."
						}
					}, _lifetime.Token).ConfigureAwait(false);
					await EmitEventAsync(CreateServerRequestEvent("other_message", parameters)).ConfigureAwait(false);
					return;
			}

			await WriteMessageAsync(new JsonObject {
				["id"] = id,
				["result"] = result
			}, _lifetime.Token).ConfigureAwait(false);
			await EmitEventAsync(CreateServerRequestEvent(eventName, parameters)).ConfigureAwait(false);
		}

		private CodexEvent CreateServerRequestEvent(string eventName, JsonElement parameters) {
			var threadId = TryGetString(parameters, "threadId", out var parsedThreadId) ? parsedThreadId : ThreadId;
			var turnId = TryGetString(parameters, "turnId", out var parsedTurnId) ? parsedTurnId : null;
			return new CodexEvent(
				eventName,
				_timeProvider.GetUtcNow(),
				ProcessId,
				threadId.Length == 0 ? null : threadId,
				turnId,
				threadId.Length > 0 && turnId is not null ? $"{threadId}-{turnId}" : null);
		}

		private JsonObject CreateTurnSandboxPolicy() => _options.Config.TurnSandboxPolicy?.DeepClone().AsObject()
			?? new JsonObject {
				["type"] = "workspaceWrite",
				["writableRoots"] = new JsonArray(_process.AgentWorkingDirectory),
				["networkAccess"] = false
			};

		private static JsonObject CreateEmptyUserInputResponse(JsonElement parameters) {
			var answers = new JsonObject();
			if (TryGetProperty(parameters, "questions", out var questions)
				&& questions.ValueKind == JsonValueKind.Array) {
				foreach (var question in questions.EnumerateArray()) {
					if (TryGetString(question, "id", out var questionId)) {
						answers[questionId] = new JsonObject { ["answers"] = new JsonArray() };
					}
				}
			}

			return new JsonObject { ["answers"] = answers };
		}

		private async Task<int> ObserveExitAsync() {
			var exitCode = await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
			if (!_lifetime.IsCancellationRequested) {
				FailPending(new CodexClientException(
					CodexErrorCategory.PortExit,
					$"Codex app-server exited with code {exitCode}."));
			}

			return exitCode;
		}

		private async Task ReadStandardErrorAsync(CancellationToken cancellationToken) {
			try {
				while (true) {
					var line = await _process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false);
					if (line is null) {
						return;
					}

					if (line.Length > MaximumStderrLineCharacters) {
						line = string.Concat(line.AsSpan(0, MaximumStderrLineCharacters), " [truncated]");
					}

					LogStandardError(_logger, ProcessId, line);
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			}
			catch (IOException exception) {
				LogStandardErrorReadFailed(_logger, ProcessId, exception);
			}
		}

		private async ValueTask EmitEventAsync(CodexEvent codexEvent) {
			try {
				await _onEvent(codexEvent).ConfigureAwait(false);
			}
			catch (Exception exception) {
				LogEventSinkFailed(_logger, codexEvent.Event, exception);
			}
		}

		private void FailPending(CodexClientException exception) {
			foreach (var pending in _pendingResponses.Values) {
				pending.TrySetException(exception);
			}

			foreach (var completion in _turnCompletions.Values) {
				completion.TrySetException(exception);
			}
		}

		private async Task BestEffortInterruptAsync(string turnId) {
			using var timeout = new CancellationTokenSource(
				TimeSpan.FromMilliseconds(_options.Config.ReadTimeoutMs),
				_timeProvider);
			try {
				await InterruptAsync(turnId, timeout.Token).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is CodexClientException or OperationCanceledException) {
				LogInterruptFailed(_logger, turnId, exception);
			}
		}

		private static CodexTokenUsage? ReadAbsoluteUsage(JsonElement parameters) {
			if (!TryGetProperty(parameters, "tokenUsage", out var tokenUsage)
				|| !TryGetProperty(tokenUsage, "total", out var total)) {
				return null;
			}

			return new CodexTokenUsage(
				GetInt64(total, "inputTokens"),
				GetInt64(total, "outputTokens"),
				GetInt64(total, "totalTokens"));
		}

		private static long GetInt64(JsonElement node, string propertyName) =>
			TryGetProperty(node, propertyName, out var value) && value.TryGetInt64(out var result)
				? result
				: 0;

		private static string GetTurnError(JsonElement turn) {
			if (TryGetProperty(turn, "error", out var error)
				&& TryGetString(error, "message", out var message)) {
				return message;
			}

			return "Codex turn failed without an error message.";
		}

		private static bool TryGetString(JsonElement node, string propertyName, out string value) {
			if (TryGetProperty(node, propertyName, out var property)
				&& property.ValueKind == JsonValueKind.String
				&& property.GetString() is { } text) {
				value = text;
				return true;
			}

			value = string.Empty;
			return false;
		}

		private static bool TryGetProperty(
			JsonElement node,
			string propertyName,
			out JsonElement value) {
			if (node.ValueKind == JsonValueKind.Object
				&& node.TryGetProperty(propertyName, out value)) {
				return true;
			}

			value = default;
			return false;
		}

		private static async Task IgnoreTeardownExceptionAsync(Task task) {
			try {
				await task.ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is IOException or CodexClientException or OperationCanceledException) {
			}
		}
	}

	[LoggerMessage(
		EventId = 3001,
		Level = LogLevel.Warning,
		Message = "event=codex_stderr process_id={ProcessId} message={Message}")]
	private static partial void LogStandardError(ILogger logger, int processId, string message);

	[LoggerMessage(
		EventId = 3002,
		Level = LogLevel.Warning,
		Message = "event=codex_stderr_read_failed process_id={ProcessId}")]
	private static partial void LogStandardErrorReadFailed(
		ILogger logger,
		int processId,
		Exception exception);

	[LoggerMessage(
		EventId = 3003,
		Level = LogLevel.Warning,
		Message = "event=codex_event_sink_failed codex_event={CodexEvent}")]
	private static partial void LogEventSinkFailed(
		ILogger logger,
		string codexEvent,
		Exception exception);

	[LoggerMessage(
		EventId = 3004,
		Level = LogLevel.Debug,
		Message = "event=codex_interrupt_failed turn_id={TurnId}")]
	private static partial void LogInterruptFailed(ILogger logger, string turnId, Exception exception);
}
