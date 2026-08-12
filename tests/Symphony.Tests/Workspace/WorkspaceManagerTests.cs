using Microsoft.Extensions.Logging.Abstractions;
using Symphony.Configuration;
using Symphony.Workspace;

namespace Symphony.Tests.Workspace;

public sealed class WorkspaceManagerTests {
	[Fact]
	public async Task CreatesThenReusesWorkspaceAndRunsAfterCreateOnce() {
		using var directory = new TemporaryDirectory();
		var manager = CreateManager();
		var workspaceConfig = new WorkspaceConfig(Path.Combine(directory.Path, "root"));
		var hooks = EmptyHooks() with { AfterCreate = CreateMarkerScript("created.txt") };

		var created = await manager.PrepareAsync("ABC-123", workspaceConfig, hooks, CancellationToken.None);
		var reused = await manager.PrepareAsync("ABC-123", workspaceConfig, hooks, CancellationToken.None);

		Assert.True(created.CreatedNow);
		Assert.False(reused.CreatedNow);
		Assert.Equal(created.Path, reused.Path);
		Assert.True(File.Exists(Path.Combine(created.Path, "created.txt")));
	}

	[Fact]
	public async Task ExistingFileAtWorkspacePathFailsSafely() {
		using var directory = new TemporaryDirectory();
		var root = Path.Combine(directory.Path, "root");
		Directory.CreateDirectory(root);
		await File.WriteAllTextAsync(Path.Combine(root, "ABC-123"), "not a directory");

		var exception = await Assert.ThrowsAsync<WorkspaceException>(
			() => CreateManager().PrepareAsync(
				"ABC-123",
				new WorkspaceConfig(root),
				EmptyHooks(),
				CancellationToken.None));

		Assert.Equal(WorkspaceErrorCategory.ExistingNonDirectory, exception.Category);
	}

	[Fact]
	public async Task AfterCreateFailureIsFatal() {
		using var directory = new TemporaryDirectory();
		var exception = await Assert.ThrowsAsync<WorkspaceException>(() =>
			CreateManager().PrepareAsync(
				"ABC-123",
				new WorkspaceConfig(Path.Combine(directory.Path, "root")),
				EmptyHooks() with { AfterCreate = FailureScript() },
				CancellationToken.None));

		Assert.Equal(WorkspaceErrorCategory.HookFailed, exception.Category);
	}

	[Fact]
	public async Task FatalHookTimeoutUsesTypedError() {
		using var directory = new TemporaryDirectory();
		var exception = await Assert.ThrowsAsync<WorkspaceException>(() =>
			CreateManager().PrepareAsync(
				"ABC-123",
				new WorkspaceConfig(Path.Combine(directory.Path, "root")),
				EmptyHooks() with {
					AfterCreate = DelayScript(),
					TimeoutMs = 20
				},
				CancellationToken.None));

		Assert.Equal(WorkspaceErrorCategory.HookTimedOut, exception.Category);
	}

	[Fact]
	public async Task HookOutputIsDrainedButCapturedAtTheDocumentedLimit() {
		using var directory = new TemporaryDirectory();
		var runner = new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance);
		var script = OperatingSystem.IsWindows()
			? "[Console]::Out.Write(('x' * 70000))"
			: "i=0; while [ $i -lt 70000 ]; do printf x; i=$((i + 1)); done";

		var result = await runner.RunAsync(
			"large_output",
			script,
			directory.Path,
			TimeSpan.FromSeconds(10),
			CancellationToken.None);

		Assert.Equal(0, result.ExitCode);
		Assert.StartsWith(new string('x', 64), result.StandardOutput, StringComparison.Ordinal);
		Assert.EndsWith("[output truncated]", result.StandardOutput, StringComparison.Ordinal);
		Assert.True(result.StandardOutput.Length < 66_000);
	}

	[Fact]
	public void RejectsPathsOutsideRootAndMismatchedAgentCwd() {
		using var directory = new TemporaryDirectory();
		var root = Path.Combine(directory.Path, "root");
		var workspace = Path.Combine(root, "ABC-123");
		var outside = Path.Combine(directory.Path, "outside");

		var outsideException = Assert.Throws<WorkspaceException>(
			() => WorkspaceManager.EnsureContained(root, outside));
		var cwdException = Assert.Throws<WorkspaceException>(
			() => WorkspaceManager.ValidateAgentWorkingDirectory(root, workspace, outside));

		Assert.Equal(WorkspaceErrorCategory.OutsideRoot, outsideException.Category);
		Assert.Equal(WorkspaceErrorCategory.InvalidAgentCwd, cwdException.Category);
	}

	[Fact]
	public async Task InvalidPathsUseTypedWorkspaceErrors() {
		using var directory = new TemporaryDirectory();
		var manager = CreateManager();
		var invalidPath = $"invalid{Path.DirectorySeparatorChar}\0path";

		var removeException = await Assert.ThrowsAsync<WorkspaceException>(() =>
			manager.RemoveAsync(
				"ABC-123",
				new WorkspaceConfig(invalidPath),
				EmptyHooks(),
				CancellationToken.None));
		var cwdException = Assert.Throws<WorkspaceException>(() =>
			WorkspaceManager.ValidateAgentWorkingDirectory(
				directory.Path,
				Path.Combine(directory.Path, "ABC-123"),
				invalidPath));

		Assert.Equal(WorkspaceErrorCategory.RemoveFailed, removeException.Category);
		Assert.Equal(WorkspaceErrorCategory.InvalidAgentCwd, cwdException.Category);
	}

	[Fact]
	public async Task BeforeRunFailureIsFatalButAfterRunFailureIsIgnored() {
		using var directory = new TemporaryDirectory();
		var manager = CreateManager();
		var workspace = await manager.PrepareAsync(
			"ABC-123",
			new WorkspaceConfig(Path.Combine(directory.Path, "root")),
			EmptyHooks(),
			CancellationToken.None);
		var failingHooks = EmptyHooks() with {
			BeforeRun = FailureScript(),
			AfterRun = FailureScript()
		};

		var exception = await Assert.ThrowsAsync<WorkspaceException>(
			() => manager.RunBeforeRunAsync(workspace, failingHooks, CancellationToken.None));
		await manager.RunAfterRunAsync(workspace, failingHooks, CancellationToken.None);

		Assert.Equal(WorkspaceErrorCategory.HookFailed, exception.Category);
	}

	[Fact]
	public async Task RemoveRunsHookAndDeletesWorkspace() {
		using var directory = new TemporaryDirectory();
		var manager = CreateManager();
		var workspaceConfig = new WorkspaceConfig(Path.Combine(directory.Path, "root"));
		var workspace = await manager.PrepareAsync(
			"ABC-123",
			workspaceConfig,
			EmptyHooks(),
			CancellationToken.None);
		var hooks = EmptyHooks() with { BeforeRemove = CreateMarkerScript("remove-marker.txt") };

		await manager.RemoveAsync("ABC-123", workspaceConfig, hooks, CancellationToken.None);

		Assert.False(Directory.Exists(workspace.Path));
	}

	[Fact]
	public async Task BeforeRemoveFailureIsIgnoredAndWorkspaceIsDeleted() {
		using var directory = new TemporaryDirectory();
		var manager = CreateManager();
		var workspaceConfig = new WorkspaceConfig(Path.Combine(directory.Path, "root"));
		var workspace = await manager.PrepareAsync(
			"ABC-123",
			workspaceConfig,
			EmptyHooks(),
			CancellationToken.None);

		await manager.RemoveAsync(
			"ABC-123",
			workspaceConfig,
			EmptyHooks() with { BeforeRemove = FailureScript() },
			CancellationToken.None);

		Assert.False(Directory.Exists(workspace.Path));
	}

	private static WorkspaceManager CreateManager() {
		var runner = new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance);
		return new WorkspaceManager(runner, NullLogger<WorkspaceManager>.Instance);
	}

	private static HooksConfig EmptyHooks() => new(null, null, null, null, 5_000);

	private static string CreateMarkerScript(string fileName) => OperatingSystem.IsWindows()
		? $"Set-Content -LiteralPath '{fileName}' -Value 'created'"
		: $"printf created > '{fileName}'";

	private static string FailureScript() => "exit 7";

	private static string DelayScript() => OperatingSystem.IsWindows()
		? "Start-Sleep -Milliseconds 500"
		: "sleep 1";
}
