using System.ComponentModel;
using System.Diagnostics;
using Symphony.Workspace;

namespace Symphony.Codex;

public sealed class AppServerProcessFactory : IAppServerProcessFactory {
	public IAppServerProcess Start(CodexProcessLaunch launch) {
		WorkspaceManager.ValidateAgentWorkingDirectory(
			launch.WorkspaceRoot,
			launch.WorkspacePath,
			launch.WorkspacePath);
		var agentWorkingDirectory = ResolveAgentWorkingDirectory(launch);

		var startInfo = new ProcessStartInfo {
			FileName = "bash",
			WorkingDirectory = launch.WorkspacePath,
			UseShellExecute = false,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};
		startInfo.ArgumentList.Add("-lc");
		startInfo.ArgumentList.Add(launch.Command);

		RemoveSecrets(startInfo, launch.SecretEnvironmentNames);

		var process = new Process { StartInfo = startInfo };
		try {
			if (!process.Start()) {
				process.Dispose();
				throw new CodexClientException(
					CodexErrorCategory.CodexNotFound,
					"Codex app-server process did not start.");
			}
		}
		catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) {
			process.Dispose();
			throw new CodexClientException(
				CodexErrorCategory.CodexNotFound,
				"Could not start 'bash -lc' for the Codex app-server command.",
				exception);
		}

		process.StandardInput.AutoFlush = true;
		return new AppServerProcess(process, agentWorkingDirectory);
	}

	private static string ResolveAgentWorkingDirectory(CodexProcessLaunch launch) {
		if (!OperatingSystem.IsWindows()) {
			return Path.GetFullPath(launch.WorkspacePath);
		}

		var startInfo = new ProcessStartInfo {
			FileName = "bash",
			WorkingDirectory = launch.WorkspacePath,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};
		startInfo.ArgumentList.Add("-lc");
		startInfo.ArgumentList.Add("pwd -P");
		RemoveSecrets(startInfo, launch.SecretEnvironmentNames);

		using var resolver = new Process { StartInfo = startInfo };
		try {
			if (!resolver.Start()) {
				throw new CodexClientException(
					CodexErrorCategory.CodexNotFound,
					"Could not start 'bash -lc' to resolve the agent workspace path.");
			}

			var outputTask = resolver.StandardOutput.ReadToEndAsync();
			var errorTask = resolver.StandardError.ReadToEndAsync();
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
			resolver.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
			Task.WhenAll(outputTask, errorTask).GetAwaiter().GetResult();
			if (resolver.ExitCode != 0) {
				throw new CodexClientException(
					CodexErrorCategory.InvalidWorkspaceCwd,
					"The target bash environment could not resolve the agent workspace path.");
			}

			var resolved = outputTask.Result
				.Replace("\r\n", "\n", StringComparison.Ordinal)
				.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.LastOrDefault();
			if (string.IsNullOrWhiteSpace(resolved) || !resolved.StartsWith('/')) {
				throw new CodexClientException(
					CodexErrorCategory.InvalidWorkspaceCwd,
					"The target bash environment returned an invalid agent workspace path.");
			}

			return resolved;
		}
		catch (OperationCanceledException exception) {
			TryKill(resolver);
			throw new CodexClientException(
				CodexErrorCategory.InvalidWorkspaceCwd,
				"Timed out while resolving the agent workspace path in bash.",
				exception);
		}
		catch (IOException exception) {
			throw new CodexClientException(
				CodexErrorCategory.InvalidWorkspaceCwd,
				"Could not read the agent workspace path from bash.",
				exception);
		}
		catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) {
			throw new CodexClientException(
				CodexErrorCategory.CodexNotFound,
				"Could not start 'bash -lc' to resolve the agent workspace path.",
				exception);
		}
	}

	private static void RemoveSecrets(
		ProcessStartInfo startInfo,
		IReadOnlySet<string> secretEnvironmentNames) {
		foreach (var secretName in secretEnvironmentNames) {
			var inheritedNames = startInfo.Environment.Keys
				.Where(name => string.Equals(name, secretName, StringComparison.OrdinalIgnoreCase))
				.ToArray();
			foreach (var inheritedName in inheritedNames) {
				startInfo.Environment.Remove(inheritedName);
			}
		}
	}

	private static void TryKill(Process process) {
		try {
			if (!process.HasExited) {
				process.Kill(entireProcessTree: true);
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) {
		}
	}

	private sealed class AppServerProcess : IAppServerProcess {
		private readonly Process _process;
		private readonly Task<int> _exitTask;

		public AppServerProcess(Process process, string agentWorkingDirectory) {
			_process = process;
			AgentWorkingDirectory = agentWorkingDirectory;
			_exitTask = ObserveExitAsync(process);
		}

		public int ProcessId => _process.Id;
		public string AgentWorkingDirectory { get; }
		public TextWriter StandardInput => _process.StandardInput;
		public TextReader StandardOutput => _process.StandardOutput;
		public TextReader StandardError => _process.StandardError;

		public Task<int> WaitForExitAsync(CancellationToken cancellationToken) =>
			_exitTask.WaitAsync(cancellationToken);

		public void Kill() {
			try {
				if (!_process.HasExited) {
					_process.Kill(entireProcessTree: true);
				}
			}
			catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) {
				// The process exited before the kill request completed.
			}
		}

		public async ValueTask DisposeAsync() {
			Kill();
			try {
				await _exitTask.ConfigureAwait(false);
			}
			catch (InvalidOperationException) {
				// Process teardown is best effort during disposal.
			}

			_process.Dispose();
		}

		private static async Task<int> ObserveExitAsync(Process process) {
			await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
			return process.ExitCode;
		}
	}
}
