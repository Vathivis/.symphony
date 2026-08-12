using Symphony.Codex;

namespace Symphony.Tests.Codex;

public sealed class AppServerProcessFactoryTests {
	[Fact]
	public async Task LaunchesThroughBashInWorkspaceWithoutDeclaredSecrets() {
		using var directory = new TemporaryDirectory();
		var workspaceRoot = Path.Combine(directory.Path, "root");
		var workspacePath = Path.Combine(workspaceRoot, "ABC-123");
		Directory.CreateDirectory(workspacePath);
		var secretName = $"SYMPHONY_TEST_SECRET_{Guid.NewGuid():N}";
		Environment.SetEnvironmentVariable(secretName, "must-not-leak");
		try {
			var command = "pwd -P > protocol-cwd.txt; if [ -z \"$" + secretName
				+ "\" ]; then printf removed > result.txt; else printf leaked > result.txt; fi";
			var launch = new CodexProcessLaunch(
				command,
				workspaceRoot,
				workspacePath,
				new HashSet<string>(StringComparer.OrdinalIgnoreCase) { secretName });

			await using var process = new AppServerProcessFactory().Start(launch);
			var exitCode = await process.WaitForExitAsync(CancellationToken.None)
				.WaitAsync(TimeSpan.FromSeconds(10));

			Assert.Equal(0, exitCode);
			Assert.Equal("removed", await File.ReadAllTextAsync(Path.Combine(workspacePath, "result.txt")));
			Assert.Equal(
				process.AgentWorkingDirectory,
				(await File.ReadAllTextAsync(Path.Combine(workspacePath, "protocol-cwd.txt"))).Trim());
		}
		finally {
			Environment.SetEnvironmentVariable(secretName, null);
		}
	}
}
