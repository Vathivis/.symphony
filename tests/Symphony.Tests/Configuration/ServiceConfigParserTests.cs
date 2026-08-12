using System.Text.Json.Nodes;
using Symphony.Configuration;
using Symphony.Tracker;

namespace Symphony.Tests.Configuration;

public sealed class ServiceConfigParserTests {
	[Fact]
	public void AppliesDefaultsAndPreservesProviderKeys() {
		using var directory = new TemporaryDirectory();
		var document = ParseDocument(
			directory.Path,
			"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			    api_key: $TEST_LINEAR_KEY
			    custom_value: keep-me
			---
			{{ issue.identifier }}
			""");
		var parser = CreateParser(
			new Dictionary<string, string> { ["TEST_LINEAR_KEY"] = "secret" });

		var runtime = parser.Parse(document);

		Assert.Equal(30_000, runtime.Config.Polling.IntervalMs);
		Assert.Equal(20, runtime.Config.Agent.MaxTurns);
		Assert.Equal("codex app-server", runtime.Config.Codex.Command);
		Assert.Equal("workspace-write", runtime.Config.Codex.ThreadSandbox);
		Assert.Equal("keep-me", runtime.Config.Tracker.Provider["custom_value"]!.GetValue<string>());
		Assert.Equal("secret", runtime.Config.Tracker.Provider["api_key"]!.GetValue<string>());
		Assert.Contains("TEST_LINEAR_KEY", runtime.Config.Tracker.SecretEnvironmentNames);
		Assert.Equal(["Todo", "In Progress"], runtime.Config.Tracker.ActiveStates);
	}

	[Fact]
	public void ResolvesWorkspacePathButPreservesCommandText() {
		using var directory = new TemporaryDirectory();
		var home = Path.Combine(directory.Path, "home");
		var document = ParseDocument(
			directory.Path,
			"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			workspace:
			  root: $WORK_ROOT/issues
			codex:
			  command: $CODEX_BIN app-server
			---
			prompt
			""");
		var parser = CreateParser(
			new Dictionary<string, string> {
				["LINEAR_API_KEY"] = "secret",
				["WORK_ROOT"] = Path.Combine(home, "work")
			},
			home);

		var runtime = parser.Parse(document);

		Assert.Equal(
			Path.GetFullPath(Path.Combine(home, "work", "issues")),
			runtime.Config.Workspace.Root);
		Assert.Equal("$CODEX_BIN app-server", runtime.Config.Codex.Command);
	}

	[Fact]
	public void ResolvesRelativeWorkspaceBesideWorkflow() {
		using var directory = new TemporaryDirectory();
		var document = ParseDocument(
			directory.Path,
			"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			workspace:
			  root: relative/workspaces
			---
			prompt
			""");

		var runtime = CreateParser().Parse(document);

		Assert.Equal(
			Path.GetFullPath(Path.Combine(directory.Path, "relative", "workspaces")),
			runtime.Config.Workspace.Root);
	}

	[Fact]
	public void ExpandsHomeDirectoryOnlyForLocalPaths() {
		using var directory = new TemporaryDirectory();
		var home = Path.Combine(directory.Path, "home");
		var document = ParseDocument(
			directory.Path,
			"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			workspace:
			  root: ~/issues
			codex:
			  command: ~/bin/codex app-server
			---
			prompt
			""");

		var runtime = CreateParser(home: home).Parse(document);

		Assert.Equal(Path.GetFullPath(Path.Combine(home, "issues")), runtime.Config.Workspace.Root);
		Assert.Equal("~/bin/codex app-server", runtime.Config.Codex.Command);
	}

	[Fact]
	public void NormalizesPerStateLimitsAndIgnoresInvalidEntries() {
		using var directory = new TemporaryDirectory();
		var document = ParseDocument(
			directory.Path,
			"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			agent:
			  max_concurrent_agents_by_state:
			    " In Progress ": 2
			    Todo: 0
			    Broken: nope
			---
			prompt
			""");

		var limits = CreateParser().Parse(document).Config.Agent.MaxConcurrentAgentsByState;

		Assert.Equal(2, limits["in progress"]);
		Assert.Single(limits);
	}

	[Theory]
	[InlineData("hooks:\n  timeout_ms: 0")]
	[InlineData("agent:\n  max_turns: 0")]
	[InlineData("codex:\n  command: '   '")]
	public void RejectsInvalidRequiredPositiveValues(string fragment) {
		using var directory = new TemporaryDirectory();
		var source = $$"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			{{fragment}}
			---
			prompt
			""";
		var document = ParseDocument(directory.Path, source);

		var exception = Assert.Throws<WorkflowException>(() => CreateParser().Parse(document));

		Assert.Equal(WorkflowErrorCode.InvalidConfiguration, exception.Code);
	}

	[Fact]
	public void BlankRequiredLabelIsPreservedAndMatchesNothingByDesign() {
		using var directory = new TemporaryDirectory();
		var document = ParseDocument(
			directory.Path,
			"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			  required_labels: ["", " Symphony "]
			---
			prompt
			""");

		var labels = CreateParser().Parse(document).Config.Tracker.RequiredLabels;

		Assert.Equal(["", "symphony"], labels);
	}

	[Fact]
	public void RejectsUnsupportedTrackerKindWithPortableCategory() {
		using var directory = new TemporaryDirectory();
		var document = ParseDocument(
			directory.Path,
			"""
			---
			tracker:
			  kind: unknown
			---
			prompt
			""");

		var exception = Assert.Throws<TrackerException>(() => CreateParser().Parse(document));

		Assert.Equal(TrackerErrorCategory.UnsupportedTrackerKind, exception.Category);
	}

	[Fact]
	public void AdapterFallbackDoesNotOverrideLiteralProviderSecret() {
		using var directory = new TemporaryDirectory();
		var document = ParseDocument(
			directory.Path,
			"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			    api_key: literal-secret
			---
			prompt
			""");
		var parser = CreateParser(new Dictionary<string, string> {
			["LINEAR_API_KEY"] = "environment-secret"
		});

		var runtime = parser.Parse(document);

		Assert.Equal("literal-secret", runtime.Config.Tracker.Provider["api_key"]!.GetValue<string>());
	}

	[Fact]
	public void MissingAdapterSecretUsesPortableCategory() {
		using var directory = new TemporaryDirectory();
		var document = ParseDocument(
			directory.Path,
			"""
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: project-1
			---
			prompt
			""");

		var exception = Assert.Throws<TrackerException>(() =>
			CreateParser(new Dictionary<string, string>()).Parse(document));

		Assert.Equal(TrackerErrorCategory.MissingTrackerSecret, exception.Category);
	}

	private static WorkflowDocument ParseDocument(string directory, string source) =>
		WorkflowLoader.ParseDocument(source, Path.Combine(directory, "WORKFLOW.md"));

	private static ServiceConfigParser CreateParser(
		IReadOnlyDictionary<string, string>? values = null,
		string? home = null) {
		var effectiveValues = values ?? new Dictionary<string, string> {
			["LINEAR_API_KEY"] = "secret"
		};
		var registry = new TrackerAdapterRegistry([new LinearTrackerProfile()]);
		return new ServiceConfigParser(registry, new TestEnvironment(effectiveValues, home));
	}
}
