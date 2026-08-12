using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Symphony.Codex;
using Symphony.Configuration;
using Symphony.Domain;
using Symphony.Tracker;
using Symphony.Workspace;

namespace Symphony.Orchestration;

public sealed partial class SymphonyOrchestrator(
	WorkflowRuntimeProvider workflowProvider,
	IIssueTrackerClientRegistry trackerClients,
	IAgentWorkerRunner workerRunner,
	WorkspaceManager workspaceManager,
	SymphonyHostOptions hostOptions,
	TimeProvider timeProvider,
	ILogger<SymphonyOrchestrator> logger) : BackgroundService, IRuntimeStateView {
	private static readonly Func<ILogger, string, string, IDisposable?> IssueScope =
		LoggerMessage.DefineScope<string, string>(
			"issue_id={IssueId} issue_identifier={IssueIdentifier}");

	private readonly Channel<OrchestratorCommand> _commands = Channel.CreateUnbounded<OrchestratorCommand>(
		new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
	private readonly Dictionary<string, RunningEntry> _running = new(StringComparer.Ordinal);
	private readonly Dictionary<string, RetryEntry> _retries = new(StringComparer.Ordinal);
	private readonly Dictionary<string, Issue> _knownIssues = new(StringComparer.Ordinal);
	private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);
	private readonly HashSet<string> _completed = new(StringComparer.Ordinal);
	private OrchestratorSnapshot _snapshot = EmptySnapshot();
	private CancellationToken _hostStoppingToken;
	private long _nextPollTimestamp;
	private bool _pollRequested;
	private long _totalInputTokens;
	private long _totalOutputTokens;
	private long _totalTokens;
	private double _endedRuntimeSeconds;
	private JsonObject? _rateLimits;
	private Exception? _fatalException;
	private bool _startupCompleted;

	public OrchestratorSnapshot GetSnapshot() => Volatile.Read(ref _snapshot);
	public Exception? FatalException => Volatile.Read(ref _fatalException);

	public IssueRuntimeSnapshot? FindIssue(string issueIdentifier) => GetSnapshot().Issues.FirstOrDefault(issue =>
		string.Equals(issue.IssueIdentifier, issueIdentifier, StringComparison.OrdinalIgnoreCase));

	public bool RequestRefresh() => _commands.Writer.TryWrite(new RefreshRequestedCommand());

	public override async Task StartAsync(CancellationToken cancellationToken) {
		if (_startupCompleted) {
			throw new InvalidOperationException("The orchestrator has already started.");
		}

		var runtime = await workflowProvider.InitializeAsync(
			hostOptions.WorkflowPath,
			hostOptions.CurrentDirectory,
			cancellationToken).ConfigureAwait(false);
		EnsureRuntimeClient(runtime.Config.Tracker.Kind);
		await RunStartupCleanupAsync(runtime, cancellationToken).ConfigureAwait(false);
		_nextPollTimestamp = timeProvider.GetTimestamp();
		PublishSnapshot(runtime);
		_startupCompleted = true;
		await base.StartAsync(cancellationToken).ConfigureAwait(false);
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
		_hostStoppingToken = stoppingToken;
		var runtime = workflowProvider.Current;

		try {
			while (!stoppingToken.IsCancellationRequested) {
				await DrainCommandsAsync(runtime, stoppingToken).ConfigureAwait(false);
				runtime = workflowProvider.Current;

				var now = timeProvider.GetTimestamp();
				if (HasDueRetry(now)) {
					await ProcessDueRetriesAsync(stoppingToken).ConfigureAwait(false);
					runtime = workflowProvider.Current;
				}

				if (_pollRequested || IsDue(_nextPollTimestamp, timeProvider.GetTimestamp())) {
					_pollRequested = false;
					await RunPollCycleAsync(stoppingToken).ConfigureAwait(false);
					runtime = workflowProvider.Current;
					_nextPollTimestamp = AddDelay(
						timeProvider.GetTimestamp(),
						TimeSpan.FromMilliseconds(runtime.Config.Polling.IntervalMs));
				}

				PublishSnapshot(runtime);
				await WaitForNextWorkAsync(stoppingToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
		}
		catch (Exception exception) {
			Volatile.Write(ref _fatalException, exception);
			throw;
		}
		finally {
			await StopAllWorkersAsync().ConfigureAwait(false);
			PublishSnapshot(workflowProvider.Current);
		}
	}

	private async Task RunPollCycleAsync(CancellationToken cancellationToken) {
		var runtime = workflowProvider.Current;
		await ReconcileRunningIssuesAsync(runtime, cancellationToken).ConfigureAwait(false);
		var refresh = await workflowProvider.RefreshAsync(cancellationToken).ConfigureAwait(false);
		runtime = refresh.Runtime;

		if (refresh.ReloadError is not null) {
			LogDispatchValidationFailed(logger, refresh.ReloadError.Message);
			return;
		}

		if (!trackerClients.TryGet(runtime.Config.Tracker.Kind, out var trackerClient)) {
			LogDispatchValidationFailed(
				logger,
				$"No runtime client exists for tracker kind '{runtime.Config.Tracker.Kind}'.");
			return;
		}

		IReadOnlyList<Issue> candidates;
		try {
			candidates = await trackerClient.FetchIssuesByStatesAsync(
				runtime.Config.Tracker,
				runtime.Config.Tracker.ActiveStates,
				cancellationToken).ConfigureAwait(false);
		}
		catch (TrackerException exception) {
			LogCandidateFetchFailed(logger, exception.Category, exception.Message);
			return;
		}

		foreach (var candidate in candidates) {
			_knownIssues[candidate.Id] = candidate.Snapshot();
		}

		foreach (var candidate in SchedulerPolicy.OrderCandidates(candidates)) {
			if (!SchedulerPolicy.IsDispatchEligible(candidate, runtime.Config.Tracker)
				|| _claimed.Contains(candidate.Id)
				|| _running.ContainsKey(candidate.Id)
				|| !SchedulerPolicy.HasAvailableSlot(
					candidate,
					runtime.Config.Agent,
					_running.Values.Select(static entry => entry.Issue))) {
				continue;
			}

			Dispatch(candidate, attempt: null, runtime);
		}
	}

	private async Task ReconcileRunningIssuesAsync(
		WorkflowRuntime runtime,
		CancellationToken cancellationToken) {
		var now = timeProvider.GetTimestamp();
		if (runtime.Config.Codex.StallTimeoutMs > 0) {
			var stallTimeout = TimeSpan.FromMilliseconds(runtime.Config.Codex.StallTimeoutMs);
			foreach (var entry in _running.Values.Where(static entry => entry.StopReason == StopReason.None)) {
				var reference = entry.LastCodexEventTimestamp ?? entry.StartedTimestamp;
				if (timeProvider.GetElapsedTime(reference, now) > stallTimeout) {
					entry.Phase = AttemptPhase.Stalled;
					RequestWorkerStop(entry, StopReason.Stall);
					LogWorkerStalled(logger, entry.Issue.Id, entry.Issue.Identifier);
				}
			}
		}

		var activeEntries = _running.Values
			.Where(static entry => entry.StopReason == StopReason.None)
			.ToArray();
		if (activeEntries.Length == 0) {
			return;
		}

		if (!trackerClients.TryGet(runtime.Config.Tracker.Kind, out var trackerClient)) {
			return;
		}

		IReadOnlyList<Issue> refreshed;
		try {
			refreshed = await trackerClient.FetchIssuesByIdsAsync(
				runtime.Config.Tracker,
				activeEntries.Select(static entry => entry.Issue.Id).ToArray(),
				cancellationToken).ConfigureAwait(false);
		}
		catch (TrackerException exception) {
			LogReconcileFetchFailed(logger, exception.Category, exception.Message);
			return;
		}

		var byId = refreshed.ToDictionary(static issue => issue.Id, StringComparer.Ordinal);
		foreach (var entry in activeEntries) {
			if (!byId.TryGetValue(entry.Issue.Id, out var issue)) {
				RequestWorkerStop(entry, StopReason.Release);
				continue;
			}

			_knownIssues[issue.Id] = issue.Snapshot();
			if (SchedulerPolicy.IsTerminal(issue, runtime.Config.Tracker)) {
				entry.Issue = issue.Snapshot();
				RequestWorkerStop(entry, StopReason.Terminal);
			}
			else if (SchedulerPolicy.IsActive(issue, runtime.Config.Tracker)
				&& SchedulerPolicy.IsRoutable(issue, runtime.Config.Tracker)) {
				entry.Issue = issue.Snapshot();
			}
			else {
				entry.Issue = issue.Snapshot();
				RequestWorkerStop(entry, StopReason.Release);
			}
		}
	}

	private async Task ProcessDueRetriesAsync(CancellationToken cancellationToken) {
		var refresh = await workflowProvider.RefreshAsync(cancellationToken).ConfigureAwait(false);
		var runtime = refresh.Runtime;
		var now = timeProvider.GetTimestamp();
		var due = _retries.Values
			.Where(entry => IsDue(entry.DueTimestamp, now))
			.OrderBy(static entry => entry.DueTimestamp)
			.ThenBy(static entry => entry.IssueIdentifier, StringComparer.Ordinal)
			.ToArray();

		foreach (var retry in due) {
			_retries.Remove(retry.IssueId);
			if (refresh.ReloadError is not null) {
				ScheduleFailureRetry(
					retry.Issue,
					retry.Attempt + 1,
					$"workflow reload invalid: {refresh.ReloadError.Message}",
					runtime,
					retry.Workspace);
				continue;
			}

			if (!trackerClients.TryGet(runtime.Config.Tracker.Kind, out var trackerClient)) {
				ScheduleFailureRetry(
					retry.Issue,
					retry.Attempt + 1,
					"retry refresh failed: unsupported tracker kind",
					runtime,
					retry.Workspace);
				continue;
			}

			IReadOnlyList<Issue> refreshed;
			try {
				refreshed = await trackerClient.FetchIssuesByIdsAsync(
					runtime.Config.Tracker,
					[retry.IssueId],
					cancellationToken).ConfigureAwait(false);
			}
			catch (TrackerException exception) {
				ScheduleFailureRetry(
					retry.Issue,
					retry.Attempt + 1,
					$"retry refresh failed: {exception.Category}",
					runtime,
					retry.Workspace);
				continue;
			}

			var issue = refreshed.SingleOrDefault(candidate => candidate.Id == retry.IssueId);
			if (issue is null) {
				Release(retry.IssueId);
				continue;
			}

			_knownIssues[issue.Id] = issue.Snapshot();
			if (SchedulerPolicy.IsTerminal(issue, runtime.Config.Tracker)) {
				await CleanupAndReleaseAsync(
					issue,
					runtime,
					cancellationToken,
					retry.Workspace).ConfigureAwait(false);
				continue;
			}

			if (!SchedulerPolicy.IsActive(issue, runtime.Config.Tracker)
				|| !SchedulerPolicy.IsRoutable(issue, runtime.Config.Tracker)) {
				Release(issue.Id);
				continue;
			}

			if (!SchedulerPolicy.HasAvailableSlot(
				issue,
				runtime.Config.Agent,
				_running.Values.Select(static entry => entry.Issue))) {
				ScheduleFailureRetry(
					issue,
					retry.Attempt + 1,
					"no available orchestrator slots",
					runtime,
					retry.Workspace);
				continue;
			}

			Dispatch(issue, retry.Attempt, runtime);
		}
	}

	private void Dispatch(Issue issue, int? attempt, WorkflowRuntime runtime) {
		_retries.Remove(issue.Id);
		_claimed.Add(issue.Id);
		_knownIssues[issue.Id] = issue.Snapshot();
		var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_hostStoppingToken);
		var now = timeProvider.GetTimestamp();
		var entry = new RunningEntry(
			issue.Snapshot(),
			attempt,
			runtime,
			timeProvider.GetUtcNow(),
			now,
			cancellation);
		_running.Add(issue.Id, entry);
		LogIssueDispatched(logger, issue.Id, issue.Identifier, attempt);
		entry.WorkerTask = RunWorkerAsync(entry);
	}

	private async Task RunWorkerAsync(RunningEntry entry) {
		WorkerResult result;
		try {
			result = await workerRunner.RunAsync(
				new WorkerRequest(entry.Issue.Snapshot(), entry.Attempt, entry.Runtime),
				progress => {
					_commands.Writer.TryWrite(new WorkerProgressCommand(entry.Issue.Id, progress));
					return ValueTask.CompletedTask;
				},
				entry.Cancellation.Token).ConfigureAwait(false);
		}
		catch (Exception exception) {
			result = new WorkerResult(
				WorkerResultKind.Failed,
				entry.Issue,
				entry.TurnCount,
				entry.Workspace.Path,
				"worker_crash",
				exception.Message);
		}

		_commands.Writer.TryWrite(new WorkerCompletedCommand(entry.Issue.Id, result));
	}

	private async Task DrainCommandsAsync(
		WorkflowRuntime runtime,
		CancellationToken cancellationToken) {
		while (_commands.Reader.TryRead(out var command)) {
			switch (command) {
				case RefreshRequestedCommand:
					_pollRequested = true;
					break;
				case WorkerProgressCommand progress:
					HandleWorkerProgress(progress);
					break;
				case WorkerCompletedCommand completed:
					await HandleWorkerCompletedAsync(
						completed,
						workflowProvider.Current,
						cancellationToken).ConfigureAwait(false);
					break;
			}
		}

		PublishSnapshot(runtime);
	}

	private void HandleWorkerProgress(WorkerProgressCommand command) {
		if (!_running.TryGetValue(command.IssueId, out var entry)) {
			return;
		}

		entry.Phase = command.Progress.Phase;
		if (command.Progress.WorkspacePath is not null) {
			entry.Workspace = entry.Workspace with { Path = command.Progress.WorkspacePath };
		}
		if (command.Progress.UpdatedIssue is not null && entry.StopReason == StopReason.None) {
			entry.Issue = command.Progress.UpdatedIssue.Snapshot();
			_knownIssues[entry.Issue.Id] = entry.Issue.Snapshot();
		}

		if (command.Progress.CodexEvent is not { } codexEvent) {
			return;
		}

		entry.LastCodexEventAt = codexEvent.At;
		entry.LastCodexEventTimestamp = timeProvider.GetTimestamp();
		entry.LastEvent = codexEvent.Event;
		entry.SessionId = codexEvent.SessionId ?? entry.SessionId;
		entry.ProcessId = codexEvent.ProcessId;
		if (codexEvent.Event is "turn_started" or "session_started"
			&& !string.IsNullOrWhiteSpace(codexEvent.TurnId)
			&& entry.CountedTurnIds.Add(codexEvent.TurnId)) {
			entry.TurnCount++;
		}

		if (!string.IsNullOrEmpty(codexEvent.Message)) {
			entry.LastMessage = AppendMessage(entry.LastMessage, codexEvent.Message);
		}

		if (codexEvent.AbsoluteUsage is { } usage) {
			var previous = entry.LastReportedUsage;
			_totalInputTokens += Math.Max(usage.InputTokens - previous.InputTokens, 0);
			_totalOutputTokens += Math.Max(usage.OutputTokens - previous.OutputTokens, 0);
			_totalTokens += Math.Max(usage.TotalTokens - previous.TotalTokens, 0);
			entry.LastReportedUsage = new CodexTokenUsage(
				Math.Max(previous.InputTokens, usage.InputTokens),
				Math.Max(previous.OutputTokens, usage.OutputTokens),
				Math.Max(previous.TotalTokens, usage.TotalTokens));
		}

		if (codexEvent.RateLimits is not null) {
			_rateLimits = codexEvent.RateLimits.DeepClone().AsObject();
		}

		if (logger.IsEnabled(LogLevel.Information)) {
			var timestamp = codexEvent.At.ToUniversalTime();
			LogCodexLifecycle(
				logger,
				entry.Issue.Id,
				entry.Issue.Identifier,
				entry.SessionId,
				codexEvent.ProcessId,
				timestamp,
				codexEvent.Event);
		}
	}

	private async Task HandleWorkerCompletedAsync(
		WorkerCompletedCommand command,
		WorkflowRuntime runtime,
		CancellationToken cancellationToken) {
		if (!_running.Remove(command.IssueId, out var entry)) {
			return;
		}

		_endedRuntimeSeconds += timeProvider.GetElapsedTime(entry.StartedTimestamp).TotalSeconds;
		entry.Cancellation.Dispose();
		if (command.Result.WorkspacePath is not null) {
			entry.Workspace = entry.Workspace with { Path = command.Result.WorkspacePath };
		}

		if (entry.StopReason == StopReason.None && command.Result.CurrentIssue is not null) {
			entry.Issue = command.Result.CurrentIssue.Snapshot();
			_knownIssues[entry.Issue.Id] = entry.Issue.Snapshot();
		}

		if (entry.StopReason != StopReason.None) {
			switch (entry.StopReason) {
				case StopReason.Terminal:
					await CleanupAndReleaseAsync(
						entry.Issue,
						runtime,
						cancellationToken,
						entry.Workspace).ConfigureAwait(false);
					break;
				case StopReason.Stall:
					ScheduleFailureRetry(
						entry.Issue,
						NextFailureAttempt(entry.Attempt),
						"worker stalled",
						runtime,
						entry.Workspace);
					break;
				default:
					Release(entry.Issue.Id);
					break;
			}

			return;
		}

		switch (command.Result.Kind) {
			case WorkerResultKind.ActiveNormal:
				_completed.Add(entry.Issue.Id);
				ScheduleContinuationRetry(entry.Issue, runtime, entry.Workspace);
				break;
			case WorkerResultKind.Terminal:
				await CleanupAndReleaseAsync(
					entry.Issue,
					runtime,
					cancellationToken,
					entry.Workspace).ConfigureAwait(false);
				break;
			case WorkerResultKind.Released:
			case WorkerResultKind.Missing:
				Release(entry.Issue.Id);
				break;
			case WorkerResultKind.Failed:
				ScheduleFailureRetry(
					entry.Issue,
					NextFailureAttempt(entry.Attempt),
					command.Result.Error ?? command.Result.ErrorCategory ?? "worker failed",
					runtime,
					entry.Workspace);
				break;
			case WorkerResultKind.Canceled:
				Release(entry.Issue.Id);
				break;
		}
	}

	private void ScheduleContinuationRetry(
		Issue issue,
		WorkflowRuntime runtime,
		WorkspaceReference workspace) =>
		ScheduleRetry(issue, 1, SchedulerPolicy.ContinuationRetryDelay, null, runtime, workspace);

	private void ScheduleFailureRetry(
		Issue issue,
		int attempt,
		string error,
		WorkflowRuntime runtime,
		WorkspaceReference? workspace = null) => ScheduleRetry(
		issue,
		attempt,
		SchedulerPolicy.FailureRetryDelay(attempt, runtime.Config.Agent.MaxRetryBackoffMs),
		error,
		runtime,
		workspace);

	private void ScheduleRetry(
		Issue issue,
		int attempt,
		TimeSpan delay,
		string? error,
		WorkflowRuntime runtime,
		WorkspaceReference? workspace) {
		_claimed.Add(issue.Id);
		var now = timeProvider.GetTimestamp();
		var retry = new RetryEntry(
			issue.Snapshot(),
			attempt,
			AddDelay(now, delay),
			timeProvider.GetUtcNow() + delay,
			error,
			workspace ?? new WorkspaceReference(runtime.Config.Workspace, issue.Identifier, null));
		_retries[issue.Id] = retry;
		LogRetryScheduled(
			logger,
			issue.Id,
			issue.Identifier,
			attempt,
			delay.TotalMilliseconds,
			error);
	}

	private async Task CleanupAndReleaseAsync(
		Issue issue,
		WorkflowRuntime runtime,
		CancellationToken cancellationToken,
		WorkspaceReference? workspace = null) {
		using var issueScope = IssueScope(logger, issue.Id, issue.Identifier);
		try {
			var cleanupWorkspace = workspace
				?? new WorkspaceReference(runtime.Config.Workspace, issue.Identifier, null);
			if (cleanupWorkspace.Path is null) {
				await workspaceManager.RemoveAsync(
					cleanupWorkspace.IssueIdentifier,
					cleanupWorkspace.Config,
					runtime.Config.Hooks,
					cancellationToken).ConfigureAwait(false);
			}
			else {
				await workspaceManager.RemovePathAsync(
					issue.Identifier,
					cleanupWorkspace.Path,
					cleanupWorkspace.Config,
					runtime.Config.Hooks,
					cancellationToken).ConfigureAwait(false);
			}
		}
		catch (WorkspaceException exception) {
			LogWorkspaceCleanupFailed(
				logger,
				issue.Id,
				issue.Identifier,
				exception.Category,
				exception.Message);
		}

		Release(issue.Id);
	}

	private async Task RunStartupCleanupAsync(
		WorkflowRuntime runtime,
		CancellationToken cancellationToken) {
		if (!trackerClients.TryGet(runtime.Config.Tracker.Kind, out var trackerClient)) {
			return;
		}

		IReadOnlyList<Issue> terminalIssues;
		try {
			terminalIssues = await trackerClient.FetchIssuesByStatesAsync(
				runtime.Config.Tracker,
				runtime.Config.Tracker.TerminalStates,
				cancellationToken).ConfigureAwait(false);
		}
		catch (TrackerException exception) {
			LogStartupCleanupFetchFailed(logger, exception.Category, exception.Message);
			return;
		}

		foreach (var issue in terminalIssues) {
			_knownIssues[issue.Id] = issue.Snapshot();
			await CleanupAndReleaseAsync(issue, runtime, cancellationToken).ConfigureAwait(false);
		}
	}

	private async Task WaitForNextWorkAsync(CancellationToken cancellationToken) {
		if (_commands.Reader.TryPeek(out _)) {
			return;
		}

		var nextTimestamp = _nextPollTimestamp;
		foreach (var retry in _retries.Values) {
			if (retry.DueTimestamp < nextTimestamp) {
				nextTimestamp = retry.DueTimestamp;
			}
		}

		var delay = DelayUntil(nextTimestamp);
		using var waitSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var commandReady = _commands.Reader.WaitToReadAsync(waitSource.Token).AsTask();
		var timer = Task.Delay(delay, timeProvider, waitSource.Token);
		_ = await Task.WhenAny(commandReady, timer).ConfigureAwait(false);
		await waitSource.CancelAsync().ConfigureAwait(false);
	}

	private async Task StopAllWorkersAsync() {
		var entries = _running.Values.ToArray();
		foreach (var entry in entries) {
			RequestWorkerStop(entry, StopReason.Shutdown);
		}

		var tasks = entries.Select(static entry => entry.WorkerTask).Where(static task => task is not null).ToArray();
		if (tasks.Length > 0) {
			try {
				await Task.WhenAll(tasks!).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is TimeoutException or OperationCanceledException) {
				LogWorkerShutdownTimedOut(logger);
			}
		}

		foreach (var entry in entries) {
			entry.Cancellation.Dispose();
		}

		_running.Clear();
		_claimed.Clear();
		_retries.Clear();
	}

	private void PublishSnapshot(WorkflowRuntime runtime) {
		var now = timeProvider.GetUtcNow();
		var running = _running.Values
			.OrderBy(static entry => entry.Issue.Identifier, StringComparer.Ordinal)
			.Select(entry => new RunningSnapshot(
				entry.Issue.Id,
				entry.Issue.Identifier,
				entry.Issue.Url,
				entry.Issue.State,
				entry.SessionId,
				entry.ProcessId,
				entry.TurnCount,
				entry.Phase,
				entry.LastEvent,
				entry.LastMessage,
				entry.StartedAt,
				entry.LastCodexEventAt,
				entry.LastReportedUsage,
				entry.Workspace.Path))
			.ToArray();
		var retrying = _retries.Values
			.OrderBy(static entry => entry.DueTimestamp)
			.ThenBy(static entry => entry.IssueIdentifier, StringComparer.Ordinal)
			.Select(static entry => new RetrySnapshot(
				entry.IssueId,
				entry.IssueIdentifier,
				entry.Issue.Url,
				entry.Attempt,
				entry.DueAt,
				entry.Error))
			.ToArray();
		var liveSeconds = _running.Values.Sum(entry =>
			timeProvider.GetElapsedTime(entry.StartedTimestamp).TotalSeconds);
		var issues = _knownIssues.Values
			.OrderBy(static issue => issue.Identifier, StringComparer.Ordinal)
			.Select(issue => {
				var runningEntry = running.FirstOrDefault(row => row.IssueId == issue.Id);
				var retryEntry = retrying.FirstOrDefault(row => row.IssueId == issue.Id);
				return new IssueRuntimeSnapshot(
					issue.Id,
					issue.Identifier,
					issue.Url,
					issue.State,
					runningEntry is not null ? "running" : retryEntry is not null ? "retrying" : "known",
					runningEntry?.WorkspacePath,
					runningEntry,
					retryEntry);
			})
			.ToArray();

		Volatile.Write(ref _snapshot, new OrchestratorSnapshot(
			now,
			runtime.Config.Polling.IntervalMs,
			runtime.Config.Agent.MaxConcurrentAgents,
			workflowProvider.LastReloadError?.Message,
			running,
			retrying,
			new CodexTotalsSnapshot(
				_totalInputTokens,
				_totalOutputTokens,
				_totalTokens,
				_endedRuntimeSeconds + liveSeconds),
			_rateLimits?.DeepClone().AsObject(),
			issues));
	}

	private static void RequestWorkerStop(RunningEntry entry, StopReason reason) {
		if (entry.StopReason != StopReason.None) {
			return;
		}

		entry.StopReason = reason;
		entry.Cancellation.Cancel();
	}

	private void Release(string issueId) {
		_retries.Remove(issueId);
		_claimed.Remove(issueId);
	}

	private bool HasDueRetry(long now) => _retries.Values.Any(entry => IsDue(entry.DueTimestamp, now));

	private void EnsureRuntimeClient(string kind) {
		if (!trackerClients.TryGet(kind, out _)) {
			throw new TrackerException(
				TrackerErrorCategory.UnsupportedTrackerKind,
				$"No runtime client exists for tracker kind '{kind}'.");
		}
	}

	private static int NextFailureAttempt(int? currentAttempt) => (currentAttempt ?? 0) + 1;

	private static bool IsDue(long dueTimestamp, long nowTimestamp) => nowTimestamp >= dueTimestamp;

	private long AddDelay(long timestamp, TimeSpan delay) {
		var ticks = delay.TotalSeconds * timeProvider.TimestampFrequency;
		if (ticks >= long.MaxValue - timestamp) {
			return long.MaxValue;
		}

		return timestamp + Math.Max((long)ticks, 0);
	}

	private TimeSpan DelayUntil(long dueTimestamp) {
		var now = timeProvider.GetTimestamp();
		if (IsDue(dueTimestamp, now)) {
			return TimeSpan.Zero;
		}

		return TimeSpan.FromSeconds((dueTimestamp - now) / (double)timeProvider.TimestampFrequency);
	}

	private static string AppendMessage(string? current, string addition) {
		const int maximumLength = 2_000;
		var combined = string.Concat(current, addition);
		return combined.Length <= maximumLength ? combined : combined[^maximumLength..];
	}

	private static OrchestratorSnapshot EmptySnapshot() => new(
		DateTimeOffset.MinValue,
		0,
		0,
		null,
		[],
		[],
		new CodexTotalsSnapshot(0, 0, 0, 0),
		null,
		[]);

	private abstract record OrchestratorCommand;
	private sealed record RefreshRequestedCommand : OrchestratorCommand;
	private sealed record WorkerProgressCommand(string IssueId, WorkerProgress Progress) : OrchestratorCommand;
	private sealed record WorkerCompletedCommand(string IssueId, WorkerResult Result) : OrchestratorCommand;

	private enum StopReason {
		None,
		Terminal,
		Release,
		Stall,
		Shutdown
	}

	private sealed class RunningEntry(
		Issue issue,
		int? attempt,
		WorkflowRuntime runtime,
		DateTimeOffset startedAt,
		long startedTimestamp,
		CancellationTokenSource cancellation) {
		public Issue Issue { get; set; } = issue;
		public int? Attempt { get; } = attempt;
		public WorkflowRuntime Runtime { get; } = runtime;
		public DateTimeOffset StartedAt { get; } = startedAt;
		public long StartedTimestamp { get; } = startedTimestamp;
		public CancellationTokenSource Cancellation { get; } = cancellation;
		public Task? WorkerTask { get; set; }
		public AttemptPhase Phase { get; set; } = AttemptPhase.PreparingWorkspace;
		public StopReason StopReason { get; set; }
		public WorkspaceReference Workspace { get; set; } =
			new(runtime.Config.Workspace, issue.Identifier, null);
		public string? SessionId { get; set; }
		public int? ProcessId { get; set; }
		public int TurnCount { get; set; }
		public string? LastEvent { get; set; }
		public string? LastMessage { get; set; }
		public DateTimeOffset? LastCodexEventAt { get; set; }
		public long? LastCodexEventTimestamp { get; set; }
		public CodexTokenUsage LastReportedUsage { get; set; } = new(0, 0, 0);
		public HashSet<string> CountedTurnIds { get; } = new(StringComparer.Ordinal);
	}

	private sealed class RetryEntry(
		Issue issue,
		int attempt,
		long dueTimestamp,
		DateTimeOffset dueAt,
		string? error,
		WorkspaceReference workspace) {
		public Issue Issue { get; } = issue;
		public string IssueId => Issue.Id;
		public string IssueIdentifier => Issue.Identifier;
		public int Attempt { get; } = attempt;
		public long DueTimestamp { get; } = dueTimestamp;
		public DateTimeOffset DueAt { get; } = dueAt;
		public string? Error { get; } = error;
		public WorkspaceReference Workspace { get; } = workspace;
	}

	private sealed record WorkspaceReference(
		WorkspaceConfig Config,
		string IssueIdentifier,
		string? Path);

	[LoggerMessage(EventId = 5001, Level = LogLevel.Error, Message = "event=dispatch_validation_failed error={Error}")]
	private static partial void LogDispatchValidationFailed(ILogger logger, string error);

	[LoggerMessage(EventId = 5002, Level = LogLevel.Warning, Message = "event=candidate_fetch_failed category={Category} error={Error}")]
	private static partial void LogCandidateFetchFailed(ILogger logger, string category, string error);

	[LoggerMessage(EventId = 5003, Level = LogLevel.Debug, Message = "event=reconcile_fetch_failed category={Category} error={Error}")]
	private static partial void LogReconcileFetchFailed(ILogger logger, string category, string error);

	[LoggerMessage(EventId = 5004, Level = LogLevel.Information, Message = "event=issue_dispatched issue_id={IssueId} issue_identifier={IssueIdentifier} attempt={Attempt}")]
	private static partial void LogIssueDispatched(ILogger logger, string issueId, string issueIdentifier, int? attempt);

	[LoggerMessage(EventId = 5005, Level = LogLevel.Warning, Message = "event=worker_stalled issue_id={IssueId} issue_identifier={IssueIdentifier}")]
	private static partial void LogWorkerStalled(ILogger logger, string issueId, string issueIdentifier);

	[LoggerMessage(EventId = 5006, Level = LogLevel.Information, Message = "event=codex_lifecycle timestamp={Timestamp:O} issue_id={IssueId} issue_identifier={IssueIdentifier} session_id={SessionId} process_id={ProcessId} codex_event={CodexEvent}")]
	private static partial void LogCodexLifecycle(
		ILogger logger,
		string issueId,
		string issueIdentifier,
		string? sessionId,
		int? processId,
		DateTimeOffset timestamp,
		string codexEvent);

	[LoggerMessage(EventId = 5007, Level = LogLevel.Information, Message = "event=retry_scheduled issue_id={IssueId} issue_identifier={IssueIdentifier} attempt={Attempt} delay_ms={DelayMs} error={Error}")]
	private static partial void LogRetryScheduled(ILogger logger, string issueId, string issueIdentifier, int attempt, double delayMs, string? error);

	[LoggerMessage(EventId = 5008, Level = LogLevel.Warning, Message = "event=workspace_cleanup_failed issue_id={IssueId} issue_identifier={IssueIdentifier} category={Category} error={Error}")]
	private static partial void LogWorkspaceCleanupFailed(ILogger logger, string issueId, string issueIdentifier, string category, string error);

	[LoggerMessage(EventId = 5009, Level = LogLevel.Warning, Message = "event=startup_cleanup_fetch_failed category={Category} error={Error}")]
	private static partial void LogStartupCleanupFetchFailed(ILogger logger, string category, string error);

	[LoggerMessage(EventId = 5010, Level = LogLevel.Warning, Message = "event=worker_shutdown_timed_out")]
	private static partial void LogWorkerShutdownTimedOut(ILogger logger);
}
