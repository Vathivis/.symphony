using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Symphony.Codex;
using Symphony.Configuration;
using Symphony.Domain;
using Symphony.Orchestration;
using Symphony.Tracker;
using Symphony.Workspace;

namespace Symphony.Tests.Orchestration;

public sealed class SymphonyOrchestratorTests {
	[Fact]
	public async Task MissingIdDuringReconciliationStopsWorkerWithoutCleanup() {
		var issue = CreateIssue("ABC-1");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner();
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);
		await WaitUntilAsync(() => worker.RequestCount == 1, "The issue was not dispatched.");
		var workspace = harness.CreateWorkspace(issue.Identifier);

		tracker.SetActiveIssues([]);
		tracker.SetIdIssues([]);
		Assert.True(harness.Orchestrator.RequestRefresh());

		await WaitUntilAsync(
			() => worker.CancellationCount == 1 && harness.Orchestrator.GetSnapshot().Running.Count == 0,
			"The missing issue did not stop.");
		Assert.True(Directory.Exists(workspace));
		Assert.Empty(harness.Orchestrator.GetSnapshot().Retrying);
	}

	[Fact]
	public async Task UnroutableIssueStopsWorkerWithoutCleanup() {
		var issue = CreateIssue("ABC-2");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner();
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);
		await WaitUntilAsync(() => worker.RequestCount == 1, "The issue was not dispatched.");
		var workspace = harness.CreateWorkspace(issue.Identifier);

		tracker.SetActiveIssues([]);
		tracker.SetIdIssues([issue with { Dispatchable = false }]);
		Assert.True(harness.Orchestrator.RequestRefresh());

		await WaitUntilAsync(
			() => worker.CancellationCount == 1 && harness.Orchestrator.GetSnapshot().Running.Count == 0,
			"The unroutable issue did not stop.");
		Assert.True(Directory.Exists(workspace));
		Assert.Empty(harness.Orchestrator.GetSnapshot().Retrying);
	}

	[Fact]
	public async Task TerminalIssueStopsWorkerAndCleansWorkspace() {
		var issue = CreateIssue("ABC-3");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner();
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);
		await WaitUntilAsync(() => worker.RequestCount == 1, "The issue was not dispatched.");
		var workspace = harness.CreateWorkspace(issue.Identifier);

		tracker.SetActiveIssues([]);
		tracker.SetIdIssues([issue with { State = "Done", Dispatchable = false }]);
		Assert.True(harness.Orchestrator.RequestRefresh());

		await WaitUntilAsync(
			() => worker.CancellationCount == 1 && !Directory.Exists(workspace),
			"The terminal workspace was not removed.");
		Assert.Empty(harness.Orchestrator.GetSnapshot().Running);
		Assert.Empty(harness.Orchestrator.GetSnapshot().Retrying);
		Assert.Equal(
			"Done",
			harness.Orchestrator.GetSnapshot().Issues.Single(row => row.IssueId == issue.Id).State);
	}

	[Fact]
	public async Task TerminalIssueAfterWorkspaceReloadCleansExactActiveWorkspace() {
		var issue = CreateIssue("ABC-ROOT-1");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner {
			Handler = async (request, onProgress, cancellationToken) => {
				var workspacePath = Path.Combine(
					request.Runtime.Config.Workspace.Root,
					WorkspaceKey.FromIdentifier(request.Issue.Identifier));
				Directory.CreateDirectory(workspacePath);
				await onProgress(new WorkerProgress(
					AttemptPhase.PreparingWorkspace,
					workspacePath));
				return await FakeWorkerRunner.WaitForCancellationAsync(request, cancellationToken);
			}
		};
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);
		var activeWorkspace = Path.Combine(
			harness.WorkspaceRoot,
			WorkspaceKey.FromIdentifier(issue.Identifier));
		await WaitUntilAsync(
			() => harness.Orchestrator.GetSnapshot().Running.SingleOrDefault()?.WorkspacePath
				== activeWorkspace,
			"The active workspace was not reported.");

		var harnessRoot = Path.GetDirectoryName(harness.WorkspaceRoot)
			?? throw new InvalidOperationException("The harness workspace root has no parent.");
		var reloadedRoot = Path.Combine(harnessRoot, "reloaded-workspaces");
		var workflow = await File.ReadAllTextAsync(harness.WorkflowPath);
		await File.WriteAllTextAsync(
			harness.WorkflowPath,
			workflow.Replace(harness.WorkspaceRoot, reloadedRoot, StringComparison.Ordinal));
		tracker.SetActiveIssues([]);
		tracker.SetIdIssues(
			[issue with { Identifier = "ABC-ROOT-RENAMED", State = "Done", Dispatchable = false }]);
		Assert.True(harness.Orchestrator.RequestRefresh());

		await WaitUntilAsync(
			() => worker.CancellationCount == 1 && !Directory.Exists(activeWorkspace),
			"The exact active workspace was not removed after the reload.");
		Assert.False(Directory.Exists(reloadedRoot));
		Assert.Empty(harness.Orchestrator.GetSnapshot().Running);
		Assert.Empty(harness.Orchestrator.GetSnapshot().Retrying);
	}

	[Fact]
	public async Task TerminalRetryAfterWorkspaceReloadCleansOriginalWorkspace() {
		var issue = CreateIssue("ABC-ROOT-2");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner {
			Handler = (request, _, _) => {
				var workspacePath = Path.Combine(
					request.Runtime.Config.Workspace.Root,
					WorkspaceKey.FromIdentifier(request.Issue.Identifier));
				Directory.CreateDirectory(workspacePath);
				return Task.FromResult(new WorkerResult(
					WorkerResultKind.ActiveNormal,
					request.Issue,
					1,
					workspacePath));
			}
		};
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);
		await WaitUntilAsync(
			() => harness.Orchestrator.GetSnapshot().Retrying.Any(row => row.IssueId == issue.Id),
			"The continuation retry was not queued.");
		var originalWorkspace = Path.Combine(
			harness.WorkspaceRoot,
			WorkspaceKey.FromIdentifier(issue.Identifier));

		var harnessRoot = Path.GetDirectoryName(harness.WorkspaceRoot)
			?? throw new InvalidOperationException("The harness workspace root has no parent.");
		var reloadedRoot = Path.Combine(harnessRoot, "retry-reloaded-workspaces");
		var workflow = await File.ReadAllTextAsync(harness.WorkflowPath);
		await File.WriteAllTextAsync(
			harness.WorkflowPath,
			workflow.Replace(harness.WorkspaceRoot, reloadedRoot, StringComparison.Ordinal));
		tracker.SetActiveIssues([]);
		tracker.SetIdIssues(
			[issue with { Identifier = "ABC-ROOT-RETRY-RENAMED", State = "Done", Dispatchable = false }]);

		await WaitUntilAsync(
			() => !Directory.Exists(originalWorkspace)
				&& harness.Orchestrator.GetSnapshot().Retrying.Count == 0,
			"The queued retry did not clean its original workspace.",
			TimeSpan.FromSeconds(3));
		Assert.False(Directory.Exists(reloadedRoot));
		Assert.Equal(1, worker.RequestCount);
	}

	[Fact]
	public async Task EmptyRunningSetDoesNotRequestIdRefresh() {
		var tracker = new FakeTrackerClient([], []);
		var worker = new FakeWorkerRunner();
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);
		await WaitUntilAsync(() => tracker.StateRequestCount >= 2, "The initial poll did not finish.");

		Assert.True(harness.Orchestrator.RequestRefresh());
		await WaitUntilAsync(() => tracker.StateRequestCount >= 3, "The requested poll did not finish.");

		Assert.Equal(0, tracker.IdRequestCount);
		Assert.Equal(0, worker.RequestCount);
	}

	[Fact]
	public async Task ReconciliationFailureKeepsWorkerRunning() {
		var issue = CreateIssue("ABC-10");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner();
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);
		await WaitUntilAsync(() => worker.RequestCount == 1, "The issue was not dispatched.");
		var previousIdRequests = tracker.IdRequestCount;
		tracker.IdFailure = new TrackerException(TrackerErrorCategory.TrackerRequest, "temporary failure");

		Assert.True(harness.Orchestrator.RequestRefresh());
		await WaitUntilAsync(
			() => tracker.IdRequestCount > previousIdRequests,
			"The reconciliation request was not made.");

		Assert.Single(harness.Orchestrator.GetSnapshot().Running);
		Assert.Equal(0, worker.CancellationCount);
	}

	[Fact]
	public async Task ActiveRefreshReplacesRunningIssueSnapshot() {
		var issue = CreateIssue("ABC-11");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner();
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);
		await WaitUntilAsync(() => worker.RequestCount == 1, "The issue was not dispatched.");
		tracker.SetIdIssues([issue with { State = "In Progress", Title = "Updated title" }]);

		Assert.True(harness.Orchestrator.RequestRefresh());
		await WaitUntilAsync(
			() => harness.Orchestrator.GetSnapshot().Running.SingleOrDefault()?.State == "In Progress",
			"The refreshed issue snapshot was not published.");
		Assert.Equal(0, worker.CancellationCount);
	}

	[Fact]
	public async Task StartupTerminalSweepCleansKnownWorkspace() {
		var terminal = CreateIssue("ABC-12") with { State = "Done", Dispatchable = false };
		var tracker = new FakeTrackerClient([], [], [terminal]);
		var worker = new FakeWorkerRunner();
		string? workspace = null;

		await using var harness = await OrchestratorHarness.StartAsync(
			tracker,
			worker,
			beforeStart: candidate => workspace = candidate.CreateWorkspace(terminal.Identifier));

		Assert.NotNull(workspace);
		Assert.False(Directory.Exists(workspace));
		Assert.Equal(0, worker.RequestCount);
	}

	[Fact]
	public async Task InvalidReloadStillReconcilesAndSkipsNewDispatch() {
		var running = CreateIssue("ABC-13");
		var candidate = CreateIssue("ABC-14");
		var tracker = new FakeTrackerClient([running], [running]);
		var worker = new FakeWorkerRunner();
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);
		await WaitUntilAsync(() => worker.RequestCount == 1, "The first issue was not dispatched.");
		tracker.SetActiveIssues([candidate]);
		tracker.SetIdIssues([running with { State = "Done", Dispatchable = false }]);
		await File.WriteAllTextAsync(harness.WorkflowPath, """
			---
			tracker: []
			---
			invalid
			""");

		Assert.True(harness.Orchestrator.RequestRefresh());
		await WaitUntilAsync(
			() => worker.CancellationCount == 1
				&& harness.Orchestrator.GetSnapshot().WorkflowError is not null,
			"The invalid reload did not preserve reconciliation.");

		Assert.Equal(1, worker.RequestCount);
	}

	[Fact]
	public async Task CleanWorkerExitQueuesFirstContinuationAttempt() {
		var issue = CreateIssue("ABC-4");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner {
			Handler = static (request, _, _) => Task.FromResult(new WorkerResult(
				WorkerResultKind.ActiveNormal,
				request.Issue,
				1))
		};
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);

		await WaitUntilAsync(
			() => harness.Orchestrator.GetSnapshot().Retrying.Count == 1,
			"The continuation retry was not queued.");

		var retry = Assert.Single(harness.Orchestrator.GetSnapshot().Retrying);
		Assert.Equal(1, retry.Attempt);
		Assert.Null(retry.Error);
		Assert.Equal(issue.Id, retry.IssueId);
	}

	[Fact]
	public async Task FailedWorkerExitQueuesFirstFailureAttempt() {
		var issue = CreateIssue("ABC-5");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner {
			Handler = static (request, _, _) => Task.FromResult(new WorkerResult(
				WorkerResultKind.Failed,
				request.Issue,
				0,
				ErrorCategory: "test_failure",
				Error: "test worker failed"))
		};
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);

		await WaitUntilAsync(
			() => harness.Orchestrator.GetSnapshot().Retrying.Count == 1,
			"The failure retry was not queued.");

		var retry = Assert.Single(harness.Orchestrator.GetSnapshot().Retrying);
		Assert.Equal(1, retry.Attempt);
		Assert.Equal("test worker failed", retry.Error);
		Assert.True(retry.DueAt > DateTimeOffset.UtcNow.AddSeconds(8));
	}

	[Fact]
	public async Task RetryWithoutAvailableSlotIsRequeuedWithExplicitError() {
		var first = CreateIssue("ABC-6");
		var occupying = CreateIssue("ABC-7");
		var tracker = new FakeTrackerClient([first], [first]);
		var worker = new FakeWorkerRunner {
			Handler = async (request, _, cancellationToken) => {
				if (request.Issue.Id == first.Id) {
					return new WorkerResult(WorkerResultKind.ActiveNormal, request.Issue, 1);
				}

				return await FakeWorkerRunner.WaitForCancellationAsync(request, cancellationToken);
			}
		};
		await using var harness = await OrchestratorHarness.StartAsync(
			tracker,
			worker,
			maxConcurrentAgents: 1);
		await WaitUntilAsync(
			() => harness.Orchestrator.GetSnapshot().Retrying.Any(row => row.IssueId == first.Id),
			"The first issue did not enter continuation retry.");

		tracker.SetActiveIssues([occupying]);
		tracker.SetIdIssues([first]);
		Assert.True(harness.Orchestrator.RequestRefresh());
		await WaitUntilAsync(
			() => worker.Requests.Any(request => request.Issue.Id == occupying.Id),
			"The occupying issue was not dispatched.");
		await WaitUntilAsync(
			() => harness.Orchestrator.GetSnapshot().Retrying.Any(row =>
				row.IssueId == first.Id
				&& row.Attempt == 2
				&& row.Error == "no available orchestrator slots"),
			"The slot-limited retry was not requeued.",
			TimeSpan.FromSeconds(4));
	}

	[Fact]
	public async Task StalledWorkerIsCanceledAndRetried() {
		var issue = CreateIssue("ABC-8");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner();
		await using var harness = await OrchestratorHarness.StartAsync(
			tracker,
			worker,
			pollingIntervalMs: 20,
			stallTimeoutMs: 40);

		await WaitUntilAsync(
			() => harness.Orchestrator.GetSnapshot().Retrying.Any(row =>
				row.IssueId == issue.Id && row.Error == "worker stalled"),
			"The stalled worker was not retried.");
		Assert.Equal(1, worker.CancellationCount);
	}

	[Fact]
	public async Task SnapshotCountsTurnsAndAbsoluteTokenTotalsWithoutDoubleCounting() {
		var issue = CreateIssue("ABC-9");
		var tracker = new FakeTrackerClient([issue], [issue]);
		var worker = new FakeWorkerRunner {
			Handler = async (request, onProgress, cancellationToken) => {
				var now = DateTimeOffset.UtcNow;
				await onProgress(new WorkerProgress(
					AttemptPhase.StreamingTurn,
					CodexEvent: new CodexEvent(
						"turn_started",
						now,
						123,
						"thread-1",
						"turn-1",
						"thread-1-turn-1")));
				await onProgress(new WorkerProgress(
					AttemptPhase.StreamingTurn,
					CodexEvent: new CodexEvent(
						"session_started",
						now,
						123,
						"thread-1",
						"turn-1",
						"thread-1-turn-1")));
				await onProgress(new WorkerProgress(
					AttemptPhase.StreamingTurn,
					CodexEvent: new CodexEvent(
						"token_usage",
						now,
						123,
						AbsoluteUsage: new CodexTokenUsage(10, 5, 15))));
				var finalUsage = new CodexTokenUsage(15, 8, 23);
				await onProgress(new WorkerProgress(
					AttemptPhase.StreamingTurn,
					CodexEvent: new CodexEvent(
						"token_usage",
						now,
						123,
						AbsoluteUsage: finalUsage,
						RateLimits: new JsonObject { ["remaining"] = 42 })));
				await onProgress(new WorkerProgress(
					AttemptPhase.StreamingTurn,
					CodexEvent: new CodexEvent(
						"token_usage",
						now,
						123,
						AbsoluteUsage: new CodexTokenUsage(12, 6, 18))));
				await onProgress(new WorkerProgress(
					AttemptPhase.StreamingTurn,
					CodexEvent: new CodexEvent(
						"token_usage",
						now,
						123,
						AbsoluteUsage: finalUsage)));
				return await FakeWorkerRunner.WaitForCancellationAsync(request, cancellationToken);
			}
		};
		await using var harness = await OrchestratorHarness.StartAsync(tracker, worker);

		await WaitUntilAsync(
			() => harness.Orchestrator.GetSnapshot().CodexTotals.TotalTokens == 23,
			"The Codex totals were not published.");

		var snapshot = harness.Orchestrator.GetSnapshot();
		var running = Assert.Single(snapshot.Running);
		Assert.Equal(1, running.TurnCount);
		Assert.Equal(new CodexTokenUsage(15, 8, 23), running.Tokens);
		Assert.Equal(15, snapshot.CodexTotals.InputTokens);
		Assert.Equal(8, snapshot.CodexTotals.OutputTokens);
		Assert.Equal(23, snapshot.CodexTotals.TotalTokens);
		Assert.Equal(42, snapshot.RateLimits!["remaining"]!.GetValue<int>());
	}

	private static Issue CreateIssue(string identifier) => new() {
		Id = $"id-{identifier}",
		Identifier = identifier,
		Title = $"Issue {identifier}",
		Priority = 1,
		State = "Todo",
		Dispatchable = true,
		CreatedAt = DateTimeOffset.UtcNow
	};

	private static async Task WaitUntilAsync(
		Func<bool> condition,
		string failureMessage,
		TimeSpan? timeout = null) {
		var maximum = timeout ?? TimeSpan.FromSeconds(3);
		var stopwatch = Stopwatch.StartNew();
		while (!condition()) {
			if (stopwatch.Elapsed >= maximum) {
				Assert.Fail(failureMessage);
			}

			await Task.Delay(10);
		}
	}

	private sealed class OrchestratorHarness : IAsyncDisposable {
		private readonly TemporaryDirectory _directory;
		private readonly WorkflowRuntimeProvider _workflowProvider;

		private OrchestratorHarness(
			TemporaryDirectory directory,
			WorkflowRuntimeProvider workflowProvider,
			SymphonyOrchestrator orchestrator,
			string workflowPath,
			string workspaceRoot) {
			_directory = directory;
			_workflowProvider = workflowProvider;
			Orchestrator = orchestrator;
			WorkflowPath = workflowPath;
			WorkspaceRoot = workspaceRoot;
		}

		public SymphonyOrchestrator Orchestrator { get; }
		public string WorkflowPath { get; }
		public string WorkspaceRoot { get; }

		public static async Task<OrchestratorHarness> StartAsync(
			FakeTrackerClient tracker,
			FakeWorkerRunner worker,
			int pollingIntervalMs = 60_000,
			int stallTimeoutMs = 300_000,
			int maxConcurrentAgents = 10,
			Action<OrchestratorHarness>? beforeStart = null) {
			var directory = new TemporaryDirectory();
			var workspaceRoot = Path.Combine(directory.Path, "workspaces");
			var workflowPath = Path.Combine(directory.Path, "WORKFLOW.md");
			await File.WriteAllTextAsync(
				workflowPath,
				CreateWorkflow(
					workspaceRoot,
					pollingIntervalMs,
					stallTimeoutMs,
					maxConcurrentAgents));
			var parser = new ServiceConfigParser(
				new TrackerAdapterRegistry([new LinearTrackerProfile()]),
				new TestEnvironment(new Dictionary<string, string> {
					["LINEAR_API_KEY"] = "test-secret"
				}));
			var workflowProvider = new WorkflowRuntimeProvider(
				parser,
				NullLogger<WorkflowRuntimeProvider>.Instance);
			var hookRunner = new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance);
			var workspaceManager = new WorkspaceManager(
				hookRunner,
				NullLogger<WorkspaceManager>.Instance);
			var orchestrator = new SymphonyOrchestrator(
				workflowProvider,
				new IssueTrackerClientRegistry([tracker]),
				worker,
				workspaceManager,
				new SymphonyHostOptions(workflowPath, directory.Path, null),
				TimeProvider.System,
				NullLogger<SymphonyOrchestrator>.Instance);
			var harness = new OrchestratorHarness(
				directory,
				workflowProvider,
				orchestrator,
				workflowPath,
				workspaceRoot);
			try {
				beforeStart?.Invoke(harness);
				await orchestrator.StartAsync(CancellationToken.None);
				return harness;
			}
			catch {
				await harness.DisposeAsync();
				throw;
			}
		}

		public string CreateWorkspace(string issueIdentifier) {
			var path = Path.Combine(WorkspaceRoot, WorkspaceKey.FromIdentifier(issueIdentifier));
			Directory.CreateDirectory(path);
			return path;
		}

		public async ValueTask DisposeAsync() {
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
			try {
				await Orchestrator.StopAsync(timeout.Token);
			}
			finally {
				Orchestrator.Dispose();
				_workflowProvider.Dispose();
				_directory.Dispose();
			}
		}

		private static string CreateWorkflow(
			string workspaceRoot,
			int pollingIntervalMs,
			int stallTimeoutMs,
			int maxConcurrentAgents) => $$"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			  active_states:
			    - Todo
			    - In Progress
			  terminal_states:
			    - Done
			polling:
			  interval_ms: {{pollingIntervalMs}}
			workspace:
			  root: '{{workspaceRoot.Replace("'", "''", StringComparison.Ordinal)}}'
			agent:
			  max_concurrent_agents: {{maxConcurrentAgents}}
			codex:
			  stall_timeout_ms: {{stallTimeoutMs}}
			---
			Work on {{"{{ issue.identifier }}"}}.
			""";
	}

	private sealed class FakeTrackerClient(
		IReadOnlyList<Issue> activeIssues,
		IReadOnlyList<Issue> idIssues,
		IReadOnlyList<Issue>? terminalIssues = null) : IIssueTrackerClient {
		private readonly object _sync = new();
		private IReadOnlyList<Issue> _activeIssues = Snapshot(activeIssues);
		private IReadOnlyList<Issue> _idIssues = Snapshot(idIssues);
		private IReadOnlyList<Issue> _terminalIssues = Snapshot(terminalIssues ?? []);
		private TrackerException? _idFailure;
		private int _stateRequestCount;
		private int _idRequestCount;

		public string Kind => "linear";
		public int StateRequestCount => Volatile.Read(ref _stateRequestCount);
		public int IdRequestCount => Volatile.Read(ref _idRequestCount);
		public TrackerException? IdFailure {
			get {
				lock (_sync) {
					return _idFailure;
				}
			}
			set {
				lock (_sync) {
					_idFailure = value;
				}
			}
		}

		public void SetActiveIssues(IReadOnlyList<Issue> issues) {
			lock (_sync) {
				_activeIssues = Snapshot(issues);
			}
		}

		public void SetIdIssues(IReadOnlyList<Issue> issues) {
			lock (_sync) {
				_idIssues = Snapshot(issues);
			}
		}

		public Task<IReadOnlyList<Issue>> FetchIssuesByStatesAsync(
			TrackerConfig config,
			IReadOnlyCollection<string> stateNames,
			CancellationToken cancellationToken) {
			_ = config;
			cancellationToken.ThrowIfCancellationRequested();
			Interlocked.Increment(ref _stateRequestCount);
			lock (_sync) {
				var terminalRequest = stateNames.Any(state =>
					string.Equals(state.Trim(), "Done", StringComparison.OrdinalIgnoreCase));
				return Task.FromResult<IReadOnlyList<Issue>>(
					terminalRequest ? Snapshot(_terminalIssues) : Snapshot(_activeIssues));
			}
		}

		public Task<IReadOnlyList<Issue>> FetchIssuesByIdsAsync(
			TrackerConfig config,
			IReadOnlyCollection<string> issueIds,
			CancellationToken cancellationToken) {
			_ = config;
			cancellationToken.ThrowIfCancellationRequested();
			Interlocked.Increment(ref _idRequestCount);
			lock (_sync) {
				if (_idFailure is not null) {
					throw _idFailure;
				}

				return Task.FromResult<IReadOnlyList<Issue>>(_idIssues
					.Where(issue => issueIds.Contains(issue.Id, StringComparer.Ordinal))
					.Select(static issue => issue.Snapshot())
					.ToArray());
			}
		}

		private static Issue[] Snapshot(IEnumerable<Issue> issues) =>
			issues.Select(static issue => issue.Snapshot()).ToArray();
	}

	private sealed class FakeWorkerRunner : IAgentWorkerRunner {
		private int _cancellationCount;

		public Func<
			WorkerRequest,
			Func<WorkerProgress, ValueTask>,
			CancellationToken,
			Task<WorkerResult>> Handler { get; init; } = static (request, _, cancellationToken) =>
			WaitForCancellationAsync(request, cancellationToken);

		public ConcurrentQueue<WorkerRequest> Requests { get; } = new();
		public int RequestCount => Requests.Count;
		public int CancellationCount => Volatile.Read(ref _cancellationCount);

		public async Task<WorkerResult> RunAsync(
			WorkerRequest request,
			Func<WorkerProgress, ValueTask> onProgress,
			CancellationToken cancellationToken) {
			Requests.Enqueue(request);
			var result = await Handler(request, onProgress, cancellationToken);
			if (result.Kind == WorkerResultKind.Canceled) {
				Interlocked.Increment(ref _cancellationCount);
			}

			return result;
		}

		public static async Task<WorkerResult> WaitForCancellationAsync(
			WorkerRequest request,
			CancellationToken cancellationToken) {
			try {
				await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				return new WorkerResult(WorkerResultKind.Canceled, request.Issue, 0);
			}

			throw new InvalidOperationException("The infinite worker delay ended without cancellation.");
		}
	}
}
