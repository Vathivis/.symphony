using Microsoft.Extensions.Logging;
using Symphony.Codex;
using Symphony.Configuration;
using Symphony.Domain;
using Symphony.Templating;
using Symphony.Tracker;
using Symphony.Workspace;

namespace Symphony.Orchestration;

public sealed partial class AgentWorkerRunner(
	WorkspaceManager workspaceManager,
	ICodexAppServerClient codexClient,
	IIssueTrackerClientRegistry trackerClients,
	ILogger<AgentWorkerRunner> logger) : IAgentWorkerRunner {
	private static readonly Func<ILogger, string, string, IDisposable?> IssueScope =
		LoggerMessage.DefineScope<string, string>(
			"issue_id={IssueId} issue_identifier={IssueIdentifier}");

	public async Task<WorkerResult> RunAsync(
		WorkerRequest request,
		Func<WorkerProgress, ValueTask> onProgress,
		CancellationToken cancellationToken) {
		using var issueScope = IssueScope(logger, request.Issue.Id, request.Issue.Identifier);
		IssueWorkspace? workspace = null;
		var turnsCompleted = 0;
		var currentIssue = request.Issue.Snapshot();
		try {
			await ReportAsync(onProgress, new WorkerProgress(AttemptPhase.PreparingWorkspace)).ConfigureAwait(false);
			workspace = await workspaceManager.PrepareAsync(
				currentIssue.Identifier,
				request.Runtime.Config.Workspace,
				request.Runtime.Config.Hooks,
				cancellationToken).ConfigureAwait(false);
			await workspaceManager.RunBeforeRunAsync(
				workspace,
				request.Runtime.Config.Hooks,
				cancellationToken).ConfigureAwait(false);

			await ReportAsync(onProgress, new WorkerProgress(
				AttemptPhase.BuildingPrompt,
				workspace.Path)).ConfigureAwait(false);
			var prompt = await PromptTemplateRenderer.RenderAsync(
				request.Runtime.Document.PromptTemplate,
				currentIssue,
				request.Attempt,
				cancellationToken).ConfigureAwait(false);

			if (!trackerClients.TryGet(request.Runtime.Config.Tracker.Kind, out var trackerClient)) {
				throw new TrackerException(
					TrackerErrorCategory.UnsupportedTrackerKind,
					$"No runtime client exists for tracker kind '{request.Runtime.Config.Tracker.Kind}'.");
			}

			await ReportAsync(onProgress, new WorkerProgress(
				AttemptPhase.LaunchingAgentProcess,
				workspace.Path)).ConfigureAwait(false);
			var sessionOptions = new CodexSessionOptions(
				new CodexProcessLaunch(
					request.Runtime.Config.Codex.Command,
					request.Runtime.Config.Workspace.Root,
					workspace.Path,
					request.Runtime.Config.Tracker.SecretEnvironmentNames),
				request.Runtime.Config.Codex);
			await ReportAsync(onProgress, new WorkerProgress(
				AttemptPhase.InitializingSession,
				workspace.Path)).ConfigureAwait(false);

			await using var session = await codexClient.StartSessionAsync(
				sessionOptions,
				codexEvent => ReportAsync(onProgress, new WorkerProgress(
					AttemptPhase.StreamingTurn,
					workspace.Path,
					codexEvent)),
				cancellationToken).ConfigureAwait(false);

			for (var turnNumber = 1; turnNumber <= request.Runtime.Config.Agent.MaxTurns; turnNumber++) {
				await ReportAsync(onProgress, new WorkerProgress(
					AttemptPhase.StreamingTurn,
					workspace.Path)).ConfigureAwait(false);
				_ = await session.RunTurnAsync(prompt, cancellationToken).ConfigureAwait(false);
				turnsCompleted++;

				var refreshed = await trackerClient.FetchIssuesByIdsAsync(
					request.Runtime.Config.Tracker,
					[currentIssue.Id],
					cancellationToken).ConfigureAwait(false);
				currentIssue = refreshed.SingleOrDefault(issue => issue.Id == currentIssue.Id)?.Snapshot();
				if (currentIssue is null) {
					return new WorkerResult(
						WorkerResultKind.Missing,
						null,
						turnsCompleted,
						workspace.Path);
				}

				await ReportAsync(onProgress, new WorkerProgress(
					AttemptPhase.StreamingTurn,
					workspace.Path,
					UpdatedIssue: currentIssue)).ConfigureAwait(false);
				if (SchedulerPolicy.IsTerminal(currentIssue, request.Runtime.Config.Tracker)) {
					return new WorkerResult(
						WorkerResultKind.Terminal,
						currentIssue,
						turnsCompleted,
						workspace.Path);
				}

				if (!SchedulerPolicy.IsActive(currentIssue, request.Runtime.Config.Tracker)
					|| !SchedulerPolicy.IsRoutable(currentIssue, request.Runtime.Config.Tracker)) {
					return new WorkerResult(
						WorkerResultKind.Released,
						currentIssue,
						turnsCompleted,
						workspace.Path);
				}

				if (turnNumber < request.Runtime.Config.Agent.MaxTurns) {
					prompt = CreateContinuationPrompt(currentIssue);
				}
			}

			await ReportAsync(onProgress, new WorkerProgress(
				AttemptPhase.Succeeded,
				workspace.Path,
				UpdatedIssue: currentIssue)).ConfigureAwait(false);
			return new WorkerResult(
				WorkerResultKind.ActiveNormal,
				currentIssue,
				turnsCompleted,
				workspace.Path);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			await ReportAsync(onProgress, new WorkerProgress(
				AttemptPhase.CanceledByReconciliation,
				workspace?.Path)).ConfigureAwait(false);
			return new WorkerResult(
				WorkerResultKind.Canceled,
				currentIssue,
				turnsCompleted,
				workspace?.Path);
		}
		catch (Exception exception) when (exception is WorkspaceException
			or WorkflowException
			or TrackerException
			or CodexClientException
			or IOException) {
			var (category, message, phase) = MapFailure(exception);
			await ReportAsync(onProgress, new WorkerProgress(phase, workspace?.Path)).ConfigureAwait(false);
			return new WorkerResult(
				WorkerResultKind.Failed,
				currentIssue,
				turnsCompleted,
				workspace?.Path,
				category,
				message);
		}
		finally {
			if (workspace is not null) {
				await ReportAsync(onProgress, new WorkerProgress(
					AttemptPhase.Finishing,
					workspace.Path)).ConfigureAwait(false);
				await workspaceManager.RunAfterRunAsync(
					workspace,
					request.Runtime.Config.Hooks,
					CancellationToken.None).ConfigureAwait(false);
			}
		}
	}

	private async ValueTask ReportAsync(
		Func<WorkerProgress, ValueTask> callback,
		WorkerProgress progress) {
		try {
			await callback(progress).ConfigureAwait(false);
		}
		catch (Exception exception) {
			LogProgressSinkFailed(logger, progress.Phase, exception);
		}
	}

	private static string CreateContinuationPrompt(Issue issue) =>
		$"Continue working on issue {issue.Identifier} from the current workspace state. "
		+ "Do not repeat completed work. Re-check the issue state and finish the remaining work.";

	private static (string Category, string Message, AttemptPhase Phase) MapFailure(Exception exception) => exception switch {
		CodexClientException { Category: CodexErrorCategory.TurnTimeout } codex =>
			(codex.Category, codex.Message, AttemptPhase.TimedOut),
		CodexClientException codex => (codex.Category, codex.Message, AttemptPhase.Failed),
		TrackerException tracker => (tracker.Category, tracker.Message, AttemptPhase.Failed),
		WorkspaceException workspace => (workspace.Category, workspace.Message, AttemptPhase.Failed),
		WorkflowException workflow => (workflow.Code, workflow.Message, AttemptPhase.Failed),
		_ => ("worker_failure", exception.Message, AttemptPhase.Failed)
	};

	[LoggerMessage(
		EventId = 4001,
		Level = LogLevel.Warning,
		Message = "event=worker_progress_sink_failed phase={Phase}")]
	private static partial void LogProgressSinkFailed(
		ILogger logger,
		AttemptPhase phase,
		Exception exception);
}
