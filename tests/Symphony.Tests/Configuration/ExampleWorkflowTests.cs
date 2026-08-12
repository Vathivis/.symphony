using Microsoft.Extensions.Logging.Abstractions;
using Symphony.Configuration;
using Symphony.Domain;
using Symphony.Templating;
using Symphony.Tracker;

namespace Symphony.Tests.Configuration;

public sealed class ExampleWorkflowTests {
	[Fact]
	public async Task CheckedInExampleLoadsValidatesAndRenders() {
		var repositoryRoot = Path.GetFullPath(
			Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
		var examplePath = Path.Combine(repositoryRoot, "WORKFLOW.md.example");
		Assert.True(File.Exists(examplePath), $"Example workflow not found at '{examplePath}'.");
		var document = await WorkflowLoader.LoadAsync(
			examplePath,
			repositoryRoot,
			CancellationToken.None);
		var parser = new ServiceConfigParser(
			new TrackerAdapterRegistry([new LinearTrackerProfile()]),
			new TestEnvironment(new Dictionary<string, string> {
				["LINEAR_API_KEY"] = "test-secret"
			}));

		var runtime = parser.Parse(document);
		var prompt = await PromptTemplateRenderer.RenderAsync(
			runtime.Document.PromptTemplate,
			new Issue {
				Id = "opaque-1",
				Identifier = "ABC-1",
				Title = "Example issue",
				Description = "Do the example work.",
				State = "Todo",
				Dispatchable = true
			},
			attempt: null,
			CancellationToken.None);

		Assert.Equal("linear", runtime.Config.Tracker.Kind);
		Assert.Equal(Path.Combine(repositoryRoot, "workspaces"), runtime.Config.Workspace.Root);
		Assert.Equal(8080, runtime.Config.Server.Port);
		Assert.Contains("ABC-1", prompt, StringComparison.Ordinal);
		Assert.DoesNotContain("retry attempt", prompt, StringComparison.OrdinalIgnoreCase);
	}
}
