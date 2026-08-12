using System.Text.Json.Nodes;
using Symphony.Codex;

namespace Symphony.Orchestration;

public sealed record RunningSnapshot(
	string IssueId,
	string IssueIdentifier,
	string? IssueUrl,
	string State,
	string? SessionId,
	int? ProcessId,
	int TurnCount,
	AttemptPhase Phase,
	string? LastEvent,
	string? LastMessage,
	DateTimeOffset StartedAt,
	DateTimeOffset? LastEventAt,
	CodexTokenUsage Tokens,
	string? WorkspacePath);

public sealed record RetrySnapshot(
	string IssueId,
	string IssueIdentifier,
	string? IssueUrl,
	int Attempt,
	DateTimeOffset DueAt,
	string? Error);

public sealed record CodexTotalsSnapshot(
	long InputTokens,
	long OutputTokens,
	long TotalTokens,
	double SecondsRunning);

public sealed record IssueRuntimeSnapshot(
	string IssueId,
	string IssueIdentifier,
	string? IssueUrl,
	string State,
	string Status,
	string? WorkspacePath,
	RunningSnapshot? Running,
	RetrySnapshot? Retry);

public sealed record OrchestratorSnapshot(
	DateTimeOffset GeneratedAt,
	int PollIntervalMs,
	int MaxConcurrentAgents,
	string? WorkflowError,
	IReadOnlyList<RunningSnapshot> Running,
	IReadOnlyList<RetrySnapshot> Retrying,
	CodexTotalsSnapshot CodexTotals,
	JsonObject? RateLimits,
	IReadOnlyList<IssueRuntimeSnapshot> Issues);

public interface IRuntimeStateView {
	OrchestratorSnapshot GetSnapshot();
	IssueRuntimeSnapshot? FindIssue(string issueIdentifier);
	bool RequestRefresh();
}

public sealed record SymphonyHostOptions(
	string? WorkflowPath,
	string CurrentDirectory,
	int? PortOverride);
