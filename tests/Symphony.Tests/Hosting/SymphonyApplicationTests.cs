using Symphony.Hosting;

namespace Symphony.Tests.Hosting;

public sealed class SymphonyApplicationTests {
	[Fact]
	public async Task HelpExitsSuccessfullyWithoutLoadingWorkflow() {
		using var output = new StringWriter();
		using var error = new StringWriter();

		var exitCode = await SymphonyApplication.RunAsync(["--help"], output, error);

		Assert.Equal(0, exitCode);
		Assert.Contains("path-to-WORKFLOW.md", output.ToString(), StringComparison.Ordinal);
		Assert.Equal(string.Empty, error.ToString());
	}

	[Fact]
	public async Task InvalidCommandLineReturnsUsageError() {
		using var output = new StringWriter();
		using var error = new StringWriter();

		var exitCode = await SymphonyApplication.RunAsync(["--port=no"], output, error);

		Assert.Equal(2, exitCode);
		Assert.Contains("--port must be an integer", error.ToString(), StringComparison.Ordinal);
	}

	[Fact]
	public async Task MissingExplicitWorkflowReturnsStartupFailure() {
		using var directory = new TemporaryDirectory();
		using var output = new StringWriter();
		using var error = new StringWriter();
		var missing = Path.Combine(directory.Path, "missing.md");

		var exitCode = await SymphonyApplication.RunAsync([missing], output, error);

		Assert.Equal(1, exitCode);
		Assert.Contains("missing_workflow_file", error.ToString(), StringComparison.Ordinal);
		Assert.Contains(missing, error.ToString(), StringComparison.Ordinal);
	}

	[Fact]
	public async Task MissingDefaultWorkflowReturnsStartupFailure() {
		using var directory = new TemporaryDirectory();
		using var output = new StringWriter();
		using var error = new StringWriter();

		var exitCode = await SymphonyApplication.RunAsync([], directory.Path, output, error);

		Assert.Equal(1, exitCode);
		Assert.Contains("missing_workflow_file", error.ToString(), StringComparison.Ordinal);
		Assert.Contains(Path.Combine(directory.Path, "WORKFLOW.md"), error.ToString(), StringComparison.Ordinal);
	}

	[Fact]
	public async Task NormalCancellationReturnsSuccess() {
		using var directory = new TemporaryDirectory();
		using var output = new StringWriter();
		using var error = new StringWriter();
		var workflow = Path.Combine(directory.Path, "WORKFLOW.md");
		await File.WriteAllTextAsync(workflow, """
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: test
			    api_key: test-only
			  active_states: []
			  terminal_states: []
			polling:
			  interval_ms: 60000
			---
			No issues are selected.
			""");
		using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

		var exitCode = await SymphonyApplication.RunAsync(
			[workflow],
			output,
			error,
			cancellation.Token);

		Assert.Equal(0, exitCode);
		Assert.Equal(string.Empty, error.ToString());
	}
}
