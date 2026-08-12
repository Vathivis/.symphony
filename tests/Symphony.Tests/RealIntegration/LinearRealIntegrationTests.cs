using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Symphony.Configuration;
using Symphony.Tracker;

namespace Symphony.Tests.RealIntegration;

public sealed class LinearRealIntegrationTests {
	[RealIntegrationFact]
	[Trait("Profile", "RealIntegration")]
	public async Task ReadsConfiguredLinearScopeWithoutMutation() {
		var apiKey = RequireEnvironmentValue("LINEAR_API_KEY");
		var projectSlug = RequireEnvironmentValue("SYMPHONY_LINEAR_PROJECT_SLUG");
		var state = RequireEnvironmentValue("SYMPHONY_LINEAR_STATE");
		var config = new TrackerConfig(
			"linear",
			new JsonObject {
				["endpoint"] = LinearTrackerProfile.DefaultEndpoint,
				["api_key"] = apiKey,
				["project_slug"] = projectSlug,
				["assignee"] = null,
				["page_size"] = 25,
				["timeout_ms"] = 30_000
			},
			[],
			[state],
			["Done"],
			new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LINEAR_API_KEY" });
		using var httpClient = new HttpClient();
		var client = new LinearIssueTrackerClient(
			httpClient,
			NullLogger<LinearIssueTrackerClient>.Instance);

		var issues = await client.FetchIssuesByStatesAsync(
			config,
			[state],
			CancellationToken.None);

		Assert.All(issues, issue => {
			Assert.False(string.IsNullOrWhiteSpace(issue.Id));
			Assert.False(string.IsNullOrWhiteSpace(issue.Identifier));
			Assert.False(string.IsNullOrWhiteSpace(issue.Title));
			Assert.Equal(state, issue.State, ignoreCase: true);
		});
	}

	private static string RequireEnvironmentValue(string name) {
		var value = Environment.GetEnvironmentVariable(name);
		return !string.IsNullOrWhiteSpace(value)
			? value
			: throw new InvalidOperationException(
				$"{name} is required when the real integration profile is enabled.");
	}
}

public sealed class RealIntegrationFactAttribute : FactAttribute {
	public RealIntegrationFactAttribute() {
		if (!string.Equals(
			Environment.GetEnvironmentVariable("SYMPHONY_RUN_REAL_INTEGRATION"),
			"1",
			StringComparison.Ordinal)) {
			Skip = "Set SYMPHONY_RUN_REAL_INTEGRATION=1 to enable the credentialed Linear smoke test.";
		}
	}
}
