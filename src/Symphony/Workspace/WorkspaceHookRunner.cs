using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Symphony.Workspace;

public sealed partial class WorkspaceHookRunner(ILogger<WorkspaceHookRunner> logger) {
	private const int MaximumCapturedCharacters = 64 * 1024;

	public async Task<HookResult> RunAsync(
		string hookName,
		string script,
		string workspacePath,
		TimeSpan timeout,
		CancellationToken cancellationToken) {
		ArgumentException.ThrowIfNullOrWhiteSpace(hookName);
		ArgumentException.ThrowIfNullOrWhiteSpace(script);
		ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

		var startInfo = CreateStartInfo(script, workspacePath);
		using var process = new Process { StartInfo = startInfo };

		LogHookStarted(logger, hookName, workspacePath);

		try {
			if (!process.Start()) {
				throw new WorkspaceException(
					WorkspaceErrorCategory.HookFailed,
					$"Hook '{hookName}' did not start.");
			}
		}
		catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) {
			throw new WorkspaceException(
				WorkspaceErrorCategory.HookFailed,
				$"Hook '{hookName}' could not start.",
				exception);
		}

		var standardOutput = ReadTruncatedAsync(process.StandardOutput);
		var standardError = ReadTruncatedAsync(process.StandardError);
		using var timeoutSource = new CancellationTokenSource(timeout);
		using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
			cancellationToken,
			timeoutSource.Token);

		var timedOut = false;
		try {
			await process.WaitForExitAsync(linkedSource.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
			timedOut = true;
			TryKill(process);
			await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
		}
		catch (OperationCanceledException) {
			TryKill(process);
			throw;
		}

		var output = await standardOutput.ConfigureAwait(false);
		var error = await standardError.ConfigureAwait(false);
		if (timedOut) {
			LogHookTimedOut(logger, hookName, workspacePath, timeout.TotalMilliseconds);
			return new HookResult(process.ExitCode, output, error, TimedOut: true);
		}

		if (process.ExitCode != 0) {
			LogHookFailed(logger, hookName, workspacePath, process.ExitCode);
		}

		return new HookResult(process.ExitCode, output, error, TimedOut: false);
	}

	private static ProcessStartInfo CreateStartInfo(string script, string workspacePath) {
		var startInfo = new ProcessStartInfo {
			WorkingDirectory = workspacePath,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};

		if (OperatingSystem.IsWindows()) {
			startInfo.FileName = "pwsh";
			startInfo.ArgumentList.Add("-NoLogo");
			startInfo.ArgumentList.Add("-NoProfile");
			startInfo.ArgumentList.Add("-Command");
			startInfo.ArgumentList.Add(script);
		}
		else {
			startInfo.FileName = "/bin/sh";
			startInfo.ArgumentList.Add("-lc");
			startInfo.ArgumentList.Add(script);
		}

		return startInfo;
	}

	private static void TryKill(Process process) {
		try {
			if (!process.HasExited) {
				process.Kill(entireProcessTree: true);
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) {
			// The process exited between the state check and the kill request.
		}
	}

	private static async Task<string> ReadTruncatedAsync(TextReader reader) {
		var buffer = ArrayPool<char>.Shared.Rent(4_096);
		try {
			var result = new StringBuilder(Math.Min(MaximumCapturedCharacters, buffer.Length));
			var truncated = false;
			int read;
			do {
				read = await reader.ReadAsync(
					buffer.AsMemory(0, buffer.Length),
					CancellationToken.None).ConfigureAwait(false);
				var remaining = MaximumCapturedCharacters - result.Length;
				if (remaining > 0 && read > 0) {
					result.Append(buffer, 0, Math.Min(read, remaining));
				}

				truncated |= read > remaining;
			}
			while (read > 0);

			if (truncated) {
				result.Append("\n[output truncated]");
			}

			return result.ToString();
		}
		finally {
			ArrayPool<char>.Shared.Return(buffer);
		}
	}

	[LoggerMessage(
		EventId = 1001,
		Level = LogLevel.Information,
		Message = "event=workspace_hook_started hook={HookName} workspace_path={WorkspacePath}")]
	private static partial void LogHookStarted(ILogger logger, string hookName, string workspacePath);

	[LoggerMessage(
		EventId = 1002,
		Level = LogLevel.Warning,
		Message = "event=workspace_hook_timed_out hook={HookName} workspace_path={WorkspacePath} timeout_ms={TimeoutMs}")]
	private static partial void LogHookTimedOut(
		ILogger logger,
		string hookName,
		string workspacePath,
		double timeoutMs);

	[LoggerMessage(
		EventId = 1003,
		Level = LogLevel.Warning,
		Message = "event=workspace_hook_failed hook={HookName} workspace_path={WorkspacePath} exit_code={ExitCode}")]
	private static partial void LogHookFailed(
		ILogger logger,
		string hookName,
		string workspacePath,
		int exitCode);
}
