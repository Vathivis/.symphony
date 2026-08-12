using Symphony.Codex;
using Symphony.Configuration;
using Symphony.Domain;

namespace Symphony.Orchestration;

public enum AttemptPhase {
	PreparingWorkspace,
	BuildingPrompt,
	LaunchingAgentProcess,
	InitializingSession,
	StreamingTurn,
	Finishing,
	Succeeded,
	Failed,
	TimedOut,
	Stalled,
	CanceledByReconciliation
}

public enum WorkerResultKind {
	ActiveNormal,
	Terminal,
	Released,
	Missing,
	Failed,
	Canceled
}

public sealed record WorkerRequest(
	Issue Issue,
	int? Attempt,
	WorkflowRuntime Runtime);

public sealed record WorkerProgress(
	AttemptPhase Phase,
	string? WorkspacePath = null,
	CodexEvent? CodexEvent = null,
	Issue? UpdatedIssue = null);

public sealed record WorkerResult(
	WorkerResultKind Kind,
	Issue? CurrentIssue,
	int TurnsCompleted,
	string? WorkspacePath = null,
	string? ErrorCategory = null,
	string? Error = null);

public interface IAgentWorkerRunner {
	Task<WorkerResult> RunAsync(
		WorkerRequest request,
		Func<WorkerProgress, ValueTask> onProgress,
		CancellationToken cancellationToken);
}
