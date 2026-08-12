using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Symphony.Codex;
using Symphony.Configuration;
using Symphony.Domain;
using Symphony.Orchestration;
using Symphony.Tracker;
using Symphony.Workspace;

namespace Symphony.Tests.Orchestration;

public sealed class AgentWorkerRunnerTests {
	[Fact]
	public async Task ReusesSessionAndUsesContinuationPromptAfterFirstTurn() {
		using var directory = new TemporaryDirectory();
		var session = new FakeCodexSession();
		var tracker = new FakeTrackerClient(
			[CreateIssue("In Progress")],
			[CreateIssue("In Progress")]);
		var runner = CreateRunner(session, tracker);
		var runtime = CreateRuntime(directory.Path, maxTurns: 2, "Original marker {{ issue.identifier }}");

		var result = await runner.RunAsync(
			new WorkerRequest(CreateIssue("Todo"), null, runtime),
			static _ => ValueTask.CompletedTask,
			CancellationToken.None);

		Assert.Equal(WorkerResultKind.ActiveNormal, result.Kind);
		Assert.Equal(2, result.TurnsCompleted);
		Assert.Equal(2, session.Prompts.Count);
		Assert.Contains("Original marker ABC-1", session.Prompts[0], StringComparison.Ordinal);
		Assert.DoesNotContain("Original marker", session.Prompts[1], StringComparison.Ordinal);
		Assert.Contains("Continue working", session.Prompts[1], StringComparison.Ordinal);
	}

	[Fact]
	public async Task ReturnsTerminalSnapshotAfterTurn() {
		using var directory = new TemporaryDirectory();
		var session = new FakeCodexSession();
		var tracker = new FakeTrackerClient([CreateIssue("Done")]);
		var runner = CreateRunner(session, tracker);

		var result = await runner.RunAsync(
			new WorkerRequest(CreateIssue("Todo"), null, CreateRuntime(directory.Path, 20, "work")),
			static _ => ValueTask.CompletedTask,
			CancellationToken.None);

		Assert.Equal(WorkerResultKind.Terminal, result.Kind);
		Assert.Equal("Done", result.CurrentIssue!.State);
		Assert.Single(session.Prompts);
	}

	[Fact]
	public async Task MissingIdRefreshReleasesWithoutRetryFailure() {
		using var directory = new TemporaryDirectory();
		var runner = CreateRunner(new FakeCodexSession(), new FakeTrackerClient([]));

		var result = await runner.RunAsync(
			new WorkerRequest(CreateIssue("Todo"), 1, CreateRuntime(directory.Path, 20, "work")),
			static _ => ValueTask.CompletedTask,
			CancellationToken.None);

		Assert.Equal(WorkerResultKind.Missing, result.Kind);
		Assert.Null(result.CurrentIssue);
	}

	[Fact]
	public async Task TrackerRefreshFailureBecomesWorkerFailure() {
		using var directory = new TemporaryDirectory();
		var tracker = new FakeTrackerClient(new TrackerException(
			TrackerErrorCategory.TrackerRequest,
			"network failed"));
		var runner = CreateRunner(new FakeCodexSession(), tracker);

		var result = await runner.RunAsync(
			new WorkerRequest(CreateIssue("Todo"), null, CreateRuntime(directory.Path, 20, "work")),
			static _ => ValueTask.CompletedTask,
			CancellationToken.None);

		Assert.Equal(WorkerResultKind.Failed, result.Kind);
		Assert.Equal(TrackerErrorCategory.TrackerRequest, result.ErrorCategory);
	}

	private static AgentWorkerRunner CreateRunner(
		FakeCodexSession session,
		FakeTrackerClient tracker) {
		var workspaceRunner = new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance);
		var workspaceManager = new WorkspaceManager(
			workspaceRunner,
			NullLogger<WorkspaceManager>.Instance);
		return new AgentWorkerRunner(
			workspaceManager,
			new FakeCodexClient(session),
			new IssueTrackerClientRegistry([tracker]),
			NullLogger<AgentWorkerRunner>.Instance);
	}

	private static WorkflowRuntime CreateRuntime(
		string directory,
		int maxTurns,
		string prompt) {
		var tracker = new TrackerConfig(
			"linear",
			new JsonObject(),
			[],
			["Todo", "In Progress"],
			["Done"],
			new HashSet<string>(StringComparer.OrdinalIgnoreCase));
		var config = new ServiceConfig(
			tracker,
			new PollingConfig(30_000),
			new WorkspaceConfig(Path.Combine(directory, "workspaces")),
			new HooksConfig(null, null, null, null, 5_000),
			new AgentConfig(10, maxTurns, 300_000, new Dictionary<string, int>()),
			new CodexConfig(
				"codex app-server",
				JsonValue.Create("never")!,
				"workspace-write",
				null,
				1_000,
				1_000,
				300_000),
			new ServerConfig(null));
		var document = new WorkflowDocument(
			Path.Combine(directory, "WORKFLOW.md"),
			[],
			prompt,
			DateTimeOffset.MinValue,
			prompt.Length);
		return new WorkflowRuntime(document, config);
	}

	private static Issue CreateIssue(string state) => new() {
		Id = "opaque-id",
		Identifier = "ABC-1",
		Title = "Issue title",
		State = state,
		Dispatchable = true
	};

	private sealed class FakeCodexClient(FakeCodexSession session) : ICodexAppServerClient {
		public Task<ICodexSession> StartSessionAsync(
			CodexSessionOptions options,
			Func<CodexEvent, ValueTask> onEvent,
			CancellationToken cancellationToken) {
			_ = options;
			_ = onEvent;
			_ = cancellationToken;
			return Task.FromResult<ICodexSession>(session);
		}
	}

	private sealed class FakeCodexSession : ICodexSession {
		private int _turn;

		public string ThreadId => "thread-1";
		public int ProcessId => 42;
		public List<string> Prompts { get; } = [];

		public Task<CodexTurnResult> RunTurnAsync(string prompt, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			Prompts.Add(prompt);
			_turn++;
			return Task.FromResult(new CodexTurnResult(
				ThreadId,
				$"turn-{_turn}",
				$"{ThreadId}-turn-{_turn}",
				"completed"));
		}

		public Task InterruptAsync(string turnId, CancellationToken cancellationToken) {
			_ = turnId;
			_ = cancellationToken;
			return Task.CompletedTask;
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	private sealed class FakeTrackerClient : IIssueTrackerClient {
		private readonly ConcurrentQueue<IReadOnlyList<Issue>> _responses = [];
		private readonly TrackerException? _exception;

		public FakeTrackerClient(params IReadOnlyList<Issue>[] responses) {
			foreach (var response in responses) {
				_responses.Enqueue(response);
			}
		}

		public FakeTrackerClient(TrackerException exception) {
			_exception = exception;
		}

		public string Kind => "linear";

		public Task<IReadOnlyList<Issue>> FetchIssuesByStatesAsync(
			TrackerConfig config,
			IReadOnlyCollection<string> stateNames,
			CancellationToken cancellationToken) {
			throw new NotSupportedException();
		}

		public Task<IReadOnlyList<Issue>> FetchIssuesByIdsAsync(
			TrackerConfig config,
			IReadOnlyCollection<string> issueIds,
			CancellationToken cancellationToken) {
			_ = config;
			_ = issueIds;
			cancellationToken.ThrowIfCancellationRequested();
			if (_exception is not null) {
				throw _exception;
			}

			return Task.FromResult(_responses.TryDequeue(out var response)
				? response
				: (IReadOnlyList<Issue>)[]);
		}
	}
}
