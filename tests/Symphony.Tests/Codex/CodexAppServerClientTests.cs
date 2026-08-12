using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Symphony.Codex;
using Symphony.Configuration;

namespace Symphony.Tests.Codex;

public sealed class CodexAppServerClientTests {
	[Fact]
	public async Task UsesTargetProtocolAndExtractsEvents() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = Task.Run(async () => {
			var initialize = await process.ReadClientMessageAsync();
			Assert.Equal("initialize", initialize["method"]!.GetValue<string>());
			Assert.Equal(".symphony", initialize["params"]!["clientInfo"]!["name"]!.GetValue<string>());
			Assert.True(initialize["params"]!["capabilities"]!["experimentalApi"]!.GetValue<bool>());
			await process.SendServerMessageAsync(Response(initialize, new JsonObject()));

			var initialized = await process.ReadClientMessageAsync();
			Assert.Equal("initialized", initialized["method"]!.GetValue<string>());

			var threadStart = await process.ReadClientMessageAsync();
			Assert.Equal("thread/start", threadStart["method"]!.GetValue<string>());
			Assert.Equal(directory.Path, threadStart["params"]!["cwd"]!.GetValue<string>());
			Assert.Equal("never", threadStart["params"]!["approvalPolicy"]!.GetValue<string>());
			await process.SendServerMessageAsync(Response(threadStart, new JsonObject {
				["thread"] = new JsonObject { ["id"] = "thread-1" }
			}));

			var turnStart = await process.ReadClientMessageAsync();
			Assert.Equal("turn/start", turnStart["method"]!.GetValue<string>());
			Assert.Equal("Do the work.", turnStart["params"]!["input"]![0]!["text"]!.GetValue<string>());
			Assert.Equal("workspaceWrite", turnStart["params"]!["sandboxPolicy"]!["type"]!.GetValue<string>());
			await process.SendServerMessageAsync(Response(turnStart, new JsonObject {
				["turn"] = new JsonObject { ["id"] = "turn-1" }
			}));
			await process.SendServerMessageAsync(Notification(
				"thread/tokenUsage/updated",
				new JsonObject {
					["threadId"] = "thread-1",
					["turnId"] = "turn-1",
					["tokenUsage"] = new JsonObject {
						["total"] = new JsonObject {
							["inputTokens"] = 10,
							["outputTokens"] = 5,
							["totalTokens"] = 15
						}
					}
				}));
			await process.SendServerMessageAsync(Notification(
				"account/rateLimits/updated",
				new JsonObject { ["rateLimits"] = new JsonObject { ["planType"] = "plus" } }));
			await process.SendServerMessageAsync(Notification(
				"item/agentMessage/delta",
				new JsonObject {
					["threadId"] = "thread-1",
					["turnId"] = "turn-1",
					["delta"] = "Working"
				}));
			await process.SendServerMessageAsync(TurnCompleted("thread-1", "turn-1", "completed"));
		});
		var events = new ConcurrentQueue<CodexEvent>();
		var client = CreateClient(process);

		await using var session = await client.StartSessionAsync(
			CreateOptions(directory.Path),
			codexEvent => {
				events.Enqueue(codexEvent);
				return ValueTask.CompletedTask;
			},
			CancellationToken.None);
		var result = await session.RunTurnAsync("Do the work.", CancellationToken.None);
		await server;

		Assert.Equal("thread-1-turn-1", result.SessionId);
		Assert.Contains(events, static codexEvent =>
			codexEvent.Event == "token_usage"
			&& codexEvent.AbsoluteUsage == new CodexTokenUsage(10, 5, 15));
		Assert.Contains(events, static codexEvent => codexEvent.Event == "session_started");
		Assert.Contains(events, static codexEvent =>
			codexEvent.Event == "turn_completed"
			&& codexEvent.TurnId == "turn-1"
			&& codexEvent.SessionId == "thread-1-turn-1");
		Assert.Contains(events, static codexEvent => codexEvent.Event == "rate_limits");
		Assert.Contains(events, static codexEvent => codexEvent.Message == "Working");
		Assert.Equal("codex app-server", process.Launch!.Command);
		Assert.Contains("LINEAR_API_KEY", process.Launch.SecretEnvironmentNames);
	}

	[Fact]
	public async Task TurnSilenceTimeoutResetsOnEachProtocolLine() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = RunStartupAsync(process, async turnStart => {
			await process.SendServerMessageAsync(Response(turnStart, new JsonObject {
				["turn"] = new JsonObject { ["id"] = "turn-1" }
			}));
			for (var index = 0; index < 3; index++) {
				await Task.Delay(35);
				await process.SendServerMessageAsync(Notification(
					"item/agentMessage/delta",
					new JsonObject {
						["threadId"] = "thread-1",
						["turnId"] = "turn-1",
						["delta"] = "."
					}));
			}

			await process.SendServerMessageAsync(TurnCompleted("thread-1", "turn-1", "completed"));
		});
		var client = CreateClient(process);

		await using var session = await client.StartSessionAsync(
			CreateOptions(directory.Path, turnTimeoutMs: 60),
			static _ => ValueTask.CompletedTask,
			CancellationToken.None);
		var result = await session.RunTurnAsync("work", CancellationToken.None);
		await server;

		Assert.Equal("completed", result.Status);
	}

	[Fact]
	public async Task TurnTimeoutInterruptsTheActiveTurn() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = RunStartupAsync(process, async turnStart => {
			await process.SendServerMessageAsync(Response(turnStart, new JsonObject {
				["turn"] = new JsonObject { ["id"] = "turn-1" }
			}));
			var interrupt = await process.ReadClientMessageAsync();
			Assert.Equal("turn/interrupt", interrupt["method"]!.GetValue<string>());
			Assert.Equal("turn-1", interrupt["params"]!["turnId"]!.GetValue<string>());
			await process.SendServerMessageAsync(Response(interrupt, new JsonObject()));
		});
		var client = CreateClient(process);

		await using var session = await client.StartSessionAsync(
			CreateOptions(directory.Path, turnTimeoutMs: 40),
			static _ => ValueTask.CompletedTask,
			CancellationToken.None);
		var exception = await Assert.ThrowsAsync<CodexClientException>(
			() => session.RunTurnAsync("work", CancellationToken.None));
		await server;

		Assert.Equal(CodexErrorCategory.TurnTimeout, exception.Category);
	}

	[Fact]
	public async Task ApprovalAndInputRequestsAreResolvedWithoutStalling() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = RunStartupAsync(process, async turnStart => {
			await process.SendServerMessageAsync(Response(turnStart, new JsonObject {
				["turn"] = new JsonObject { ["id"] = "turn-1" }
			}));
			await process.SendServerMessageAsync(ServerRequest(
				"approval-1",
				"item/commandExecution/requestApproval",
				new JsonObject { ["threadId"] = "thread-1", ["turnId"] = "turn-1" }));
			var approval = await process.ReadClientMessageAsync();
			Assert.Equal("decline", approval["result"]!["decision"]!.GetValue<string>());

			await process.SendServerMessageAsync(ServerRequest(
				"input-1",
				"item/tool/requestUserInput",
				new JsonObject {
					["threadId"] = "thread-1",
					["turnId"] = "turn-1",
					["questions"] = new JsonArray
					{
						new JsonObject { ["id"] = "question-1", ["header"] = "Choice", ["question"] = "Pick" }
					}
				}));
			var input = await process.ReadClientMessageAsync();
			Assert.Empty(input["result"]!["answers"]!["question-1"]!["answers"]!.AsArray());
			await process.SendServerMessageAsync(TurnCompleted("thread-1", "turn-1", "completed"));
		});
		var events = new ConcurrentQueue<CodexEvent>();
		var client = CreateClient(process);

		await using var session = await client.StartSessionAsync(
			CreateOptions(directory.Path),
			codexEvent => {
				events.Enqueue(codexEvent);
				return ValueTask.CompletedTask;
			},
			CancellationToken.None);
		await session.RunTurnAsync("work", CancellationToken.None);
		await server;

		Assert.Contains(events, static codexEvent => codexEvent.Event == "approval_declined");
		Assert.Contains(events, static codexEvent => codexEvent.Event == "turn_input_required");
	}

	[Fact]
	public async Task StartupResponseTimeoutUsesStableCategory() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var readRequest = Task.Run(() => process.ReadClientMessageAsync());
		var client = CreateClient(process);

		var exception = await Assert.ThrowsAsync<CodexClientException>(
			() => client.StartSessionAsync(
				CreateOptions(directory.Path, readTimeoutMs: 30),
				static _ => ValueTask.CompletedTask,
				CancellationToken.None));
		await readRequest;

		Assert.Equal(CodexErrorCategory.ResponseTimeout, exception.Category);
	}

	[Fact]
	public async Task UnsupportedToolCallReturnsFailureAndTurnContinues() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = RunStartupAsync(process, async turnStart => {
			await process.SendServerMessageAsync(Response(turnStart, new JsonObject {
				["turn"] = new JsonObject { ["id"] = "turn-1" }
			}));
			await process.SendServerMessageAsync(ServerRequest(
				"tool-1",
				"item/tool/call",
				new JsonObject { ["threadId"] = "thread-1", ["turnId"] = "turn-1" }));
			var toolResult = await process.ReadClientMessageAsync();
			Assert.False(toolResult["result"]!["success"]!.GetValue<bool>());
			Assert.Equal(
				"inputText",
				toolResult["result"]!["contentItems"]![0]!["type"]!.GetValue<string>());
			await process.SendServerMessageAsync(TurnCompleted("thread-1", "turn-1", "completed"));
		});
		var events = new ConcurrentQueue<CodexEvent>();
		var client = CreateClient(process);

		await using var session = await client.StartSessionAsync(
			CreateOptions(directory.Path),
			codexEvent => {
				events.Enqueue(codexEvent);
				return ValueTask.CompletedTask;
			},
			CancellationToken.None);
		var result = await session.RunTurnAsync("work", CancellationToken.None);
		await server;

		Assert.Equal("completed", result.Status);
		Assert.Contains(events, static codexEvent => codexEvent.Event == "unsupported_tool_call");
	}

	[Fact]
	public async Task NotificationWithoutParamsDoesNotCorruptTheProtocol() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = RunStartupAsync(process, async turnStart => {
			await process.SendServerMessageAsync(Response(turnStart, new JsonObject {
				["turn"] = new JsonObject { ["id"] = "turn-1" }
			}));
			await process.SendServerMessageAsync(new JsonObject { ["method"] = "server/notice" });
			await process.SendServerMessageAsync(TurnCompleted("thread-1", "turn-1", "completed"));
		});
		var events = new ConcurrentQueue<CodexEvent>();
		var client = CreateClient(process);

		await using var session = await client.StartSessionAsync(
			CreateOptions(directory.Path),
			codexEvent => {
				events.Enqueue(codexEvent);
				return ValueTask.CompletedTask;
			},
			CancellationToken.None);
		var result = await session.RunTurnAsync("work", CancellationToken.None);
		await server;

		Assert.Equal("completed", result.Status);
		Assert.Contains(events, static codexEvent =>
			codexEvent.Event == "notification" && codexEvent.ThreadId == "thread-1");
	}

	[Fact]
	public async Task ClosedProtocolOutputDuringTurnUsesStablePortExitCategory() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = RunStartupAsync(process, async turnStart => {
			await process.SendServerMessageAsync(Response(turnStart, new JsonObject {
				["turn"] = new JsonObject { ["id"] = "turn-1" }
			}));
			process.CompleteProtocolOutput();
		});
		var client = CreateClient(process);

		await using var session = await client.StartSessionAsync(
			CreateOptions(directory.Path),
			static _ => ValueTask.CompletedTask,
			CancellationToken.None);
		var exception = await Assert.ThrowsAsync<CodexClientException>(
			() => session.RunTurnAsync("work", CancellationToken.None));
		await server;

		Assert.Equal(CodexErrorCategory.PortExit, exception.Category);
	}

	[Fact]
	public async Task MalformedProtocolLineFailsStartupWithStableCategory() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = Task.Run(async () => {
			_ = await process.ReadClientMessageAsync();
			await process.SendRawServerLineAsync("{not-json");
		});
		var events = new ConcurrentQueue<CodexEvent>();
		var client = CreateClient(process);

		var exception = await Assert.ThrowsAsync<CodexClientException>(() =>
			client.StartSessionAsync(
				CreateOptions(directory.Path),
				codexEvent => {
					events.Enqueue(codexEvent);
					return ValueTask.CompletedTask;
				},
				CancellationToken.None));
		await server;

		Assert.Equal(CodexErrorCategory.MalformedMessage, exception.Category);
		Assert.Contains(events, static codexEvent => codexEvent.Event == "malformed");
		Assert.Contains(events, static codexEvent => codexEvent.Event == "startup_failed");
	}

	[Fact]
	public async Task ProcessLaunchFailureEmitsStartupFailedWithoutProcessId() {
		using var directory = new TemporaryDirectory();
		var events = new ConcurrentQueue<CodexEvent>();
		var client = new CodexAppServerClient(
			new FailingProcessFactory(),
			TimeProvider.System,
			NullLogger<CodexAppServerClient>.Instance);

		var exception = await Assert.ThrowsAsync<CodexClientException>(() =>
			client.StartSessionAsync(
				CreateOptions(directory.Path),
				codexEvent => {
					events.Enqueue(codexEvent);
					return ValueTask.CompletedTask;
				},
				CancellationToken.None));

		Assert.Equal(CodexErrorCategory.CodexNotFound, exception.Category);
		var startupFailed = Assert.Single(events);
		Assert.Equal("startup_failed", startupFailed.Event);
		Assert.Null(startupFailed.ProcessId);
	}

	[Fact]
	public async Task NonObjectProtocolMessageFailsStartupWithStableCategory() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = Task.Run(async () => {
			_ = await process.ReadClientMessageAsync();
			await process.SendRawServerLineAsync("[]");
		});
		var client = CreateClient(process);

		var exception = await Assert.ThrowsAsync<CodexClientException>(() =>
			client.StartSessionAsync(
				CreateOptions(directory.Path),
				static _ => ValueTask.CompletedTask,
				CancellationToken.None));
		await server;

		Assert.Equal(CodexErrorCategory.MalformedMessage, exception.Category);
	}

	[Fact]
	public async Task ProcessExitDuringStartupUsesStableCategory() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = Task.Run(async () => {
			_ = await process.ReadClientMessageAsync();
			process.Exit(9);
		});
		var client = CreateClient(process);

		var exception = await Assert.ThrowsAsync<CodexClientException>(() =>
			client.StartSessionAsync(
				CreateOptions(directory.Path),
				static _ => ValueTask.CompletedTask,
				CancellationToken.None));
		await server;

		Assert.Equal(CodexErrorCategory.PortExit, exception.Category);
	}

	[Fact]
	public async Task StderrAndFailingEventSinkDoNotCorruptProtocol() {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = RunStartupAsync(process, async turnStart => {
			await process.SendServerErrorLineAsync("{ this is stderr, not protocol }");
			await process.SendServerMessageAsync(Response(turnStart, new JsonObject {
				["turn"] = new JsonObject { ["id"] = "turn-1" }
			}));
			await process.SendServerMessageAsync(TurnCompleted("thread-1", "turn-1", "completed"));
		});
		var client = CreateClient(process);

		await using var session = await client.StartSessionAsync(
			CreateOptions(directory.Path),
			static _ => ValueTask.FromException(new InvalidOperationException("sink failed")),
			CancellationToken.None);
		var result = await session.RunTurnAsync("work", CancellationToken.None);
		await server;

		Assert.Equal("completed", result.Status);
	}

	[Theory]
	[InlineData("failed", CodexErrorCategory.TurnFailed)]
	[InlineData("interrupted", CodexErrorCategory.TurnCancelled)]
	public async Task NonSuccessfulTurnStatusUsesStableCategory(string status, string category) {
		using var directory = new TemporaryDirectory();
		var process = new ScriptedProcess();
		var server = RunStartupAsync(process, async turnStart => {
			await process.SendServerMessageAsync(Response(turnStart, new JsonObject {
				["turn"] = new JsonObject { ["id"] = "turn-1" }
			}));
			await process.SendServerMessageAsync(TurnCompleted("thread-1", "turn-1", status));
		});
		var events = new ConcurrentQueue<CodexEvent>();
		var client = CreateClient(process);

		await using var session = await client.StartSessionAsync(
			CreateOptions(directory.Path),
			codexEvent => {
				events.Enqueue(codexEvent);
				return ValueTask.CompletedTask;
			},
			CancellationToken.None);
		var exception = await Assert.ThrowsAsync<CodexClientException>(() =>
			session.RunTurnAsync("work", CancellationToken.None));
		await server;

		Assert.Equal(category, exception.Category);
		Assert.Contains(events, codexEvent =>
			codexEvent.Event == (status == "failed" ? "turn_failed" : "turn_cancelled")
			&& codexEvent.SessionId == "thread-1-turn-1");
	}

	private static Task RunStartupAsync(
		ScriptedProcess process,
		Func<JsonObject, Task> handleTurn) => Task.Run(async () => {
			var initialize = await process.ReadClientMessageAsync();
			await process.SendServerMessageAsync(Response(initialize, new JsonObject()));
			_ = await process.ReadClientMessageAsync();
			var threadStart = await process.ReadClientMessageAsync();
			await process.SendServerMessageAsync(Response(threadStart, new JsonObject {
				["thread"] = new JsonObject { ["id"] = "thread-1" }
			}));
			var turnStart = await process.ReadClientMessageAsync();
			await handleTurn(turnStart);
		});

	private static CodexAppServerClient CreateClient(ScriptedProcess process) => new(
		new ScriptedProcessFactory(process),
		TimeProvider.System,
		NullLogger<CodexAppServerClient>.Instance);

	private static CodexSessionOptions CreateOptions(
		string workspacePath,
		int readTimeoutMs = 1_000,
		int turnTimeoutMs = 1_000) {
		var codex = new CodexConfig(
			"codex app-server",
			JsonValue.Create("never")!,
			"workspace-write",
			null,
			turnTimeoutMs,
			readTimeoutMs,
			300_000);
		return new CodexSessionOptions(
			new CodexProcessLaunch(
				codex.Command,
				Path.GetDirectoryName(workspacePath)!,
				workspacePath,
				new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LINEAR_API_KEY" }),
			codex);
	}

	private static JsonObject Response(JsonObject request, JsonObject result) => new() {
		["id"] = request["id"]!.DeepClone(),
		["result"] = result
	};

	private static JsonObject Notification(string method, JsonObject parameters) => new() {
		["method"] = method,
		["params"] = parameters
	};

	private static JsonObject ServerRequest(string id, string method, JsonObject parameters) => new() {
		["id"] = id,
		["method"] = method,
		["params"] = parameters
	};

	private static JsonObject TurnCompleted(string threadId, string turnId, string status) => Notification(
		"turn/completed",
		new JsonObject {
			["threadId"] = threadId,
			["turn"] = new JsonObject {
				["id"] = turnId,
				["status"] = status,
				["items"] = new JsonArray()
			}
		});

	private sealed class ScriptedProcessFactory(ScriptedProcess process) : IAppServerProcessFactory {
		public IAppServerProcess Start(CodexProcessLaunch launch) {
			process.Launch = launch;
			return process;
		}
	}

	private sealed class FailingProcessFactory : IAppServerProcessFactory {
		public IAppServerProcess Start(CodexProcessLaunch launch) => throw new CodexClientException(
			CodexErrorCategory.CodexNotFound,
			"Codex app-server was not found.");
	}

	private sealed class ScriptedProcess : IAppServerProcess {
		private readonly Channel<string> _clientToServer = Channel.CreateUnbounded<string>();
		private readonly Channel<string> _serverToClient = Channel.CreateUnbounded<string>();
		private readonly Channel<string> _serverError = Channel.CreateUnbounded<string>();
		private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly ChannelTextWriter _standardInput;
		private readonly ChannelTextReader _standardOutput;
		private readonly ChannelTextReader _standardError;

		public ScriptedProcess() {
			_standardInput = new ChannelTextWriter(_clientToServer.Writer);
			_standardOutput = new ChannelTextReader(_serverToClient.Reader);
			_standardError = new ChannelTextReader(_serverError.Reader);
		}

		public CodexProcessLaunch? Launch { get; set; }
		public int ProcessId => 42;
		public string AgentWorkingDirectory => Launch?.WorkspacePath
			?? throw new InvalidOperationException("The fake process has not started.");
		public TextWriter StandardInput => _standardInput;
		public TextReader StandardOutput => _standardOutput;
		public TextReader StandardError => _standardError;

		public async Task<JsonObject> ReadClientMessageAsync() {
			var line = await _clientToServer.Reader.ReadAsync();
			return JsonNode.Parse(line)!.AsObject();
		}

		public ValueTask SendServerMessageAsync(JsonObject message) =>
			_serverToClient.Writer.WriteAsync(message.ToJsonString());

		public ValueTask SendRawServerLineAsync(string line) =>
			_serverToClient.Writer.WriteAsync(line);

		public ValueTask SendServerErrorLineAsync(string line) =>
			_serverError.Writer.WriteAsync(line);

		public void CompleteProtocolOutput() => _serverToClient.Writer.TryComplete();

		public Task<int> WaitForExitAsync(CancellationToken cancellationToken) =>
			_exit.Task.WaitAsync(cancellationToken);

		public void Kill() {
			Exit(137);
		}

		public void Exit(int exitCode) {
			_exit.TrySetResult(exitCode);
			_clientToServer.Writer.TryComplete();
			_serverToClient.Writer.TryComplete();
			_serverError.Writer.TryComplete();
		}

		public ValueTask DisposeAsync() {
			Kill();
			_standardInput.Dispose();
			_standardOutput.Dispose();
			_standardError.Dispose();
			return ValueTask.CompletedTask;
		}
	}

	private sealed class ChannelTextWriter(ChannelWriter<string> writer) : TextWriter {
		public override Encoding Encoding => Encoding.UTF8;

		public override Task WriteLineAsync(
			ReadOnlyMemory<char> buffer,
			CancellationToken cancellationToken = default) =>
			writer.WriteAsync(buffer.ToString(), cancellationToken).AsTask();

		public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
	}

	private sealed class ChannelTextReader(ChannelReader<string> reader) : TextReader {
		public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default) {
			try {
				return await reader.ReadAsync(cancellationToken);
			}
			catch (ChannelClosedException) {
				return null;
			}
		}
	}
}
