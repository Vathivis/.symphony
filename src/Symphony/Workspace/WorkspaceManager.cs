using Microsoft.Extensions.Logging;
using Symphony.Configuration;

namespace Symphony.Workspace;

public sealed partial class WorkspaceManager(
	WorkspaceHookRunner hookRunner,
	ILogger<WorkspaceManager> logger) {
	public async Task<IssueWorkspace> PrepareAsync(
		string issueIdentifier,
		WorkspaceConfig workspaceConfig,
		HooksConfig hooks,
		CancellationToken cancellationToken) {
		var (root, path, key) = Resolve(
			issueIdentifier,
			workspaceConfig.Root,
			WorkspaceErrorCategory.CreateFailed);

		try {
			if (File.Exists(root)) {
				throw new WorkspaceException(
					WorkspaceErrorCategory.ExistingNonDirectory,
					$"Workspace root '{root}' is not a directory.");
			}

			Directory.CreateDirectory(root);
			if (File.Exists(path)) {
				throw new WorkspaceException(
					WorkspaceErrorCategory.ExistingNonDirectory,
					$"Workspace path '{path}' is not a directory.");
			}

			var createdNow = !Directory.Exists(path);
			Directory.CreateDirectory(path);

			if (createdNow && !string.IsNullOrWhiteSpace(hooks.AfterCreate)) {
				await RunFatalHookAsync(
					"after_create",
					hooks.AfterCreate,
					path,
					hooks.TimeoutMs,
					cancellationToken).ConfigureAwait(false);
			}

			return new IssueWorkspace(path, key, createdNow);
		}
		catch (WorkspaceException) {
			throw;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.CreateFailed,
				$"Could not prepare workspace '{path}'.",
				exception);
		}
	}

	public async Task RunBeforeRunAsync(
		IssueWorkspace workspace,
		HooksConfig hooks,
		CancellationToken cancellationToken) {
		if (!string.IsNullOrWhiteSpace(hooks.BeforeRun)) {
			await RunFatalHookAsync(
				"before_run",
				hooks.BeforeRun,
				workspace.Path,
				hooks.TimeoutMs,
				cancellationToken).ConfigureAwait(false);
		}
	}

	public async Task RunAfterRunAsync(
		IssueWorkspace workspace,
		HooksConfig hooks,
		CancellationToken cancellationToken) {
		if (string.IsNullOrWhiteSpace(hooks.AfterRun)) {
			return;
		}

		await RunIgnoredHookAsync(
			"after_run",
			hooks.AfterRun,
			workspace.Path,
			hooks.TimeoutMs,
			cancellationToken).ConfigureAwait(false);
	}

	public async Task RemoveAsync(
		string issueIdentifier,
		WorkspaceConfig workspaceConfig,
		HooksConfig hooks,
		CancellationToken cancellationToken) {
		var (_, path, _) = Resolve(
			issueIdentifier,
			workspaceConfig.Root,
			WorkspaceErrorCategory.RemoveFailed);
		await RemoveResolvedAsync(
			issueIdentifier,
			path,
			hooks,
			cancellationToken).ConfigureAwait(false);
	}

	public async Task RemovePathAsync(
		string issueIdentifier,
		string workspacePath,
		WorkspaceConfig workspaceConfig,
		HooksConfig hooks,
		CancellationToken cancellationToken) {
		string root;
		string path;
		try {
			root = System.IO.Path.GetFullPath(workspaceConfig.Root);
			path = System.IO.Path.GetFullPath(workspacePath);
			EnsureContained(root, path);
		}
		catch (WorkspaceException) {
			throw;
		}
		catch (Exception exception) when (IsPathException(exception)) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.RemoveFailed,
				"Could not resolve the workspace path for removal.",
				exception);
		}
		await RemoveResolvedAsync(
			issueIdentifier,
			path,
			hooks,
			cancellationToken).ConfigureAwait(false);
	}

	private async Task RemoveResolvedAsync(
		string issueIdentifier,
		string path,
		HooksConfig hooks,
		CancellationToken cancellationToken) {
		if (!Directory.Exists(path)) {
			return;
		}

		if (!string.IsNullOrWhiteSpace(hooks.BeforeRemove)) {
			await RunIgnoredHookAsync(
				"before_remove",
				hooks.BeforeRemove,
				path,
				hooks.TimeoutMs,
				cancellationToken).ConfigureAwait(false);
		}

		try {
			Directory.Delete(path, recursive: true);
			LogWorkspaceRemoved(logger, issueIdentifier, path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.RemoveFailed,
				$"Could not remove workspace '{path}'.",
				exception);
		}
	}

	public static void ValidateAgentWorkingDirectory(
		string workspaceRoot,
		string workspacePath,
		string agentWorkingDirectory) {
		string normalizedWorkspace;
		string normalizedWorkingDirectory;
		try {
			normalizedWorkspace = System.IO.Path.GetFullPath(workspacePath);
			normalizedWorkingDirectory = System.IO.Path.GetFullPath(agentWorkingDirectory);
			EnsureContained(workspaceRoot, normalizedWorkspace);
		}
		catch (WorkspaceException) {
			throw;
		}
		catch (Exception exception) when (IsPathException(exception)) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.InvalidAgentCwd,
				"The agent working directory is invalid.",
				exception);
		}

		var comparison = OperatingSystem.IsWindows()
			? StringComparison.OrdinalIgnoreCase
			: StringComparison.Ordinal;
		if (!string.Equals(normalizedWorkspace, normalizedWorkingDirectory, comparison)) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.InvalidAgentCwd,
				"The agent working directory must equal the issue workspace path.");
		}
	}

	public static void EnsureContained(string workspaceRoot, string workspacePath) {
		string root;
		string path;
		string relative;
		try {
			root = System.IO.Path.GetFullPath(workspaceRoot);
			path = System.IO.Path.GetFullPath(workspacePath);
			relative = System.IO.Path.GetRelativePath(root, path);
		}
		catch (Exception exception) when (IsPathException(exception)) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.OutsideRoot,
				"The workspace root or path is invalid.",
				exception);
		}
		if (relative == "."
			|| System.IO.Path.IsPathRooted(relative)
			|| relative == ".."
			|| relative.StartsWith($"..{System.IO.Path.DirectorySeparatorChar}", StringComparison.Ordinal)
			|| relative.StartsWith($"..{System.IO.Path.AltDirectorySeparatorChar}", StringComparison.Ordinal)) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.OutsideRoot,
				$"Workspace path '{path}' is outside root '{root}'.");
		}
	}

	private static (string Root, string Path, string Key) Resolve(
		string issueIdentifier,
		string configuredRoot,
		string failureCategory) {
		try {
			var root = System.IO.Path.GetFullPath(configuredRoot);
			var key = WorkspaceKey.FromIdentifier(issueIdentifier);
			var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, key));
			EnsureContained(root, path);
			return (root, path, key);
		}
		catch (WorkspaceException) {
			throw;
		}
		catch (Exception exception) when (IsPathException(exception)) {
			throw new WorkspaceException(
				failureCategory,
				$"Could not resolve a workspace for issue '{issueIdentifier}'.",
				exception);
		}
	}

	private static bool IsPathException(Exception exception) => exception is ArgumentException
		or IOException
		or NotSupportedException
		or UnauthorizedAccessException;

	private async Task RunFatalHookAsync(
		string hookName,
		string script,
		string workspacePath,
		int timeoutMs,
		CancellationToken cancellationToken) {
		var result = await hookRunner.RunAsync(
			hookName,
			script,
			workspacePath,
			TimeSpan.FromMilliseconds(timeoutMs),
			cancellationToken).ConfigureAwait(false);

		if (result.TimedOut) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.HookTimedOut,
				$"Hook '{hookName}' timed out.");
		}

		if (result.ExitCode != 0) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.HookFailed,
				$"Hook '{hookName}' failed with exit code {result.ExitCode}.");
		}
	}

	private async Task RunIgnoredHookAsync(
		string hookName,
		string script,
		string workspacePath,
		int timeoutMs,
		CancellationToken cancellationToken) {
		try {
			var result = await hookRunner.RunAsync(
				hookName,
				script,
				workspacePath,
				TimeSpan.FromMilliseconds(timeoutMs),
				cancellationToken).ConfigureAwait(false);
			if (result.TimedOut || result.ExitCode != 0) {
				LogIgnoredHookResult(
					logger,
					hookName,
					workspacePath,
					result.TimedOut,
					result.ExitCode);
			}
		}
		catch (Exception exception) when (exception is WorkspaceException or OperationCanceledException) {
			LogIgnoredHookException(logger, hookName, workspacePath, exception);
		}
	}

	[LoggerMessage(
		EventId = 1101,
		Level = LogLevel.Information,
		Message = "event=workspace_removed issue_identifier={IssueIdentifier} workspace_path={WorkspacePath}")]
	private static partial void LogWorkspaceRemoved(
		ILogger logger,
		string issueIdentifier,
		string workspacePath);

	[LoggerMessage(
		EventId = 1102,
		Level = LogLevel.Warning,
		Message = "event=workspace_hook_ignored_failure hook={HookName} workspace_path={WorkspacePath} timed_out={TimedOut} exit_code={ExitCode}")]
	private static partial void LogIgnoredHookResult(
		ILogger logger,
		string hookName,
		string workspacePath,
		bool timedOut,
		int exitCode);

	[LoggerMessage(
		EventId = 1103,
		Level = LogLevel.Warning,
		Message = "event=workspace_hook_ignored_failure hook={HookName} workspace_path={WorkspacePath}")]
	private static partial void LogIgnoredHookException(
		ILogger logger,
		string hookName,
		string workspacePath,
		Exception exception);
}
