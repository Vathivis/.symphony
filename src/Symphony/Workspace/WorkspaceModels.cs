namespace Symphony.Workspace;

public sealed record IssueWorkspace(
	string Path,
	string WorkspaceKey,
	bool CreatedNow);

public sealed record HookResult(
	int ExitCode,
	string StandardOutput,
	string StandardError,
	bool TimedOut);

public static class WorkspaceErrorCategory {
	public const string InvalidIdentifier = "invalid_workspace_identifier";
	public const string OutsideRoot = "workspace_outside_root";
	public const string ExistingNonDirectory = "workspace_existing_non_directory";
	public const string CreateFailed = "workspace_create_failed";
	public const string HookFailed = "workspace_hook_failed";
	public const string HookTimedOut = "workspace_hook_timed_out";
	public const string RemoveFailed = "workspace_remove_failed";
	public const string InvalidAgentCwd = "invalid_workspace_cwd";
}

public sealed class WorkspaceException : Exception {
	public WorkspaceException(string category, string message, Exception? innerException = null)
		: base(message, innerException) {
		Category = category;
	}

	public string Category { get; }
}
