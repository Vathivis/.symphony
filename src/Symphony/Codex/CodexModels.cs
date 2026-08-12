using System.Text.Json.Nodes;
using Symphony.Configuration;

namespace Symphony.Codex;

public static class CodexErrorCategory {
	public const string CodexNotFound = "codex_not_found";
	public const string InvalidWorkspaceCwd = "invalid_workspace_cwd";
	public const string ResponseTimeout = "response_timeout";
	public const string TurnTimeout = "turn_timeout";
	public const string PortExit = "port_exit";
	public const string ResponseError = "response_error";
	public const string TurnFailed = "turn_failed";
	public const string TurnCancelled = "turn_cancelled";
	public const string TurnInputRequired = "turn_input_required";
	public const string MalformedMessage = "malformed_message";
}

public sealed class CodexClientException : Exception {
	public CodexClientException(string category, string message, Exception? innerException = null)
		: base(message, innerException) {
		Category = category;
	}

	public string Category { get; }
}

public sealed record CodexProcessLaunch(
	string Command,
	string WorkspaceRoot,
	string WorkspacePath,
	IReadOnlySet<string> SecretEnvironmentNames);

public sealed record CodexSessionOptions(
	CodexProcessLaunch Process,
	CodexConfig Config);

public sealed record CodexTokenUsage(
	long InputTokens,
	long OutputTokens,
	long TotalTokens);

public sealed record CodexEvent(
	string Event,
	DateTimeOffset At,
	int? ProcessId,
	string? ThreadId = null,
	string? TurnId = null,
	string? SessionId = null,
	string? Message = null,
	CodexTokenUsage? AbsoluteUsage = null,
	JsonObject? RateLimits = null);

public sealed record CodexTurnResult(
	string ThreadId,
	string TurnId,
	string SessionId,
	string Status);

public interface ICodexSession : IAsyncDisposable {
	string ThreadId { get; }
	int ProcessId { get; }

	Task<CodexTurnResult> RunTurnAsync(string prompt, CancellationToken cancellationToken);
	Task InterruptAsync(string turnId, CancellationToken cancellationToken);
}

public interface ICodexAppServerClient {
	Task<ICodexSession> StartSessionAsync(
		CodexSessionOptions options,
		Func<CodexEvent, ValueTask> onEvent,
		CancellationToken cancellationToken);
}
