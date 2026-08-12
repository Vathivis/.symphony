using Microsoft.Extensions.Logging.Abstractions;
using Symphony.Configuration;
using Symphony.Tracker;

namespace Symphony.Tests.Configuration;

public sealed class WorkflowRuntimeProviderTests {
	[Fact]
	public async Task ReloadsValidChangesWithoutRestart() {
		using var directory = new TemporaryDirectory();
		var path = Path.Combine(directory.Path, "WORKFLOW.md");
		await File.WriteAllTextAsync(path, CreateWorkflow(5_000));
		var provider = CreateProvider();
		await provider.InitializeAsync(path, directory.Path, CancellationToken.None);

		await File.WriteAllTextAsync(path, CreateWorkflow(7_000));
		var result = await provider.RefreshAsync(CancellationToken.None);

		Assert.True(result.Changed);
		Assert.Null(result.ReloadError);
		Assert.Equal(7_000, result.Runtime.Config.Polling.IntervalMs);
		Assert.Equal(7_000, provider.Current.Config.Polling.IntervalMs);
	}

	[Fact]
	public async Task InvalidReloadKeepsLastKnownGoodRuntime() {
		using var directory = new TemporaryDirectory();
		var path = Path.Combine(directory.Path, "WORKFLOW.md");
		await File.WriteAllTextAsync(path, CreateWorkflow(5_000));
		var provider = CreateProvider();
		await provider.InitializeAsync(path, directory.Path, CancellationToken.None);

		await File.WriteAllTextAsync(path, CreateWorkflow(0));
		var result = await provider.RefreshAsync(CancellationToken.None);

		Assert.False(result.Changed);
		Assert.IsType<WorkflowException>(result.ReloadError);
		Assert.Same(result.ReloadError, provider.LastReloadError);
		Assert.Equal(5_000, provider.Current.Config.Polling.IntervalMs);
	}

	[Fact]
	public async Task RevalidatesUnchangedWorkflowAndReappliesEnvironmentReferences() {
		using var directory = new TemporaryDirectory();
		var path = Path.Combine(directory.Path, "WORKFLOW.md");
		await File.WriteAllTextAsync(path, """
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			    api_key: $TEST_LINEAR_KEY
			---
			Work on the issue.
			""");
		var values = new Dictionary<string, string> {
			["TEST_LINEAR_KEY"] = "first-secret"
		};
		var provider = CreateProvider(values);
		await provider.InitializeAsync(path, directory.Path, CancellationToken.None);

		values.Remove("TEST_LINEAR_KEY");
		var invalid = await provider.RefreshAsync(CancellationToken.None);

		Assert.False(invalid.Changed);
		var exception = Assert.IsType<TrackerException>(invalid.ReloadError);
		Assert.Equal(TrackerErrorCategory.MissingTrackerSecret, exception.Category);
		Assert.Equal(
			"first-secret",
			provider.Current.Config.Tracker.Provider["api_key"]!.GetValue<string>());

		values["TEST_LINEAR_KEY"] = "second-secret";
		var recovered = await provider.RefreshAsync(CancellationToken.None);

		Assert.False(recovered.Changed);
		Assert.Null(recovered.ReloadError);
		Assert.Equal(
			"second-secret",
			provider.Current.Config.Tracker.Provider["api_key"]!.GetValue<string>());
	}

	private static WorkflowRuntimeProvider CreateProvider(
		IReadOnlyDictionary<string, string>? values = null) {
		var registry = new TrackerAdapterRegistry([new LinearTrackerProfile()]);
		var parser = new ServiceConfigParser(
			registry,
			new TestEnvironment(values ?? new Dictionary<string, string> { ["LINEAR_API_KEY"] = "secret" }));
		return new WorkflowRuntimeProvider(parser, NullLogger<WorkflowRuntimeProvider>.Instance);
	}

	private static string CreateWorkflow(int pollingInterval) => $$"""
		---
		tracker:
		  kind: linear
		  provider:
		    project_slug: project-1
		polling:
		  interval_ms: {{pollingInterval}}
		---
		Work on the issue.
		""";
}
