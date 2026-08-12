using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Symphony.Codex;
using Symphony.Configuration;
using Symphony.Orchestration;
using Symphony.Status;
using Symphony.Tracker;

namespace Symphony.Tests.Status;

public sealed class StatusServerHostedServiceTests {
	[Fact]
	public async Task ServesDashboardStateIssueRefreshAndMethodErrors() {
		using var directory = new TemporaryDirectory();
		var workflowPath = Path.Combine(directory.Path, "WORKFLOW.md");
		await File.WriteAllTextAsync(workflowPath, """
			---
			tracker:
			  kind: linear
			  provider:
			    project_slug: test
			    api_key: test-only
			server:
			  port: 65535
			---
			Test.
			""");
		using var workflowProvider = CreateWorkflowProvider();
		await workflowProvider.InitializeAsync(workflowPath, directory.Path, CancellationToken.None);
		var state = new FakeRuntimeStateView();
		var service = new StatusServerHostedService(
			workflowProvider,
			state,
			new SymphonyHostOptions(workflowPath, directory.Path, 0),
			TimeProvider.System,
			NullLogger<StatusServerHostedService>.Instance);

		try {
			await service.StartAsync(CancellationToken.None);
			Assert.NotNull(service.BoundAddress);
			var boundAddress = new Uri(service.BoundAddress);
			Assert.True(IPAddress.IsLoopback(IPAddress.Parse(boundAddress.Host)));
			Assert.NotEqual(65_535, boundAddress.Port);
			using var client = new HttpClient { BaseAddress = boundAddress };

			var dashboard = await client.GetStringAsync("/");
			Assert.Contains(".symphony", dashboard, StringComparison.Ordinal);

			using var stateResponse = await client.GetAsync("/api/v1/state");
			Assert.Equal(HttpStatusCode.OK, stateResponse.StatusCode);
			var stateJson = await stateResponse.Content.ReadAsStringAsync();
			Assert.Contains("\"generated_at\"", stateJson, StringComparison.Ordinal);
			Assert.Contains("\"codex_totals\"", stateJson, StringComparison.Ordinal);
			Assert.DoesNotContain("GeneratedAt", stateJson, StringComparison.Ordinal);

			using var issueResponse = await client.GetAsync("/api/v1/ABC-1");
			Assert.Equal(HttpStatusCode.OK, issueResponse.StatusCode);
			using var issueJson = JsonDocument.Parse(await issueResponse.Content.ReadAsStringAsync());
			Assert.Equal("ABC-1", issueJson.RootElement.GetProperty("issue_identifier").GetString());

			using var missingResponse = await client.GetAsync("/api/v1/UNKNOWN-1");
			Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);
			using var missingJson = JsonDocument.Parse(await missingResponse.Content.ReadAsStringAsync());
			Assert.Equal(
				"issue_not_found",
				missingJson.RootElement.GetProperty("error").GetProperty("code").GetString());

			using var refreshResponse = await client.PostAsync("/api/v1/refresh", null);
			Assert.Equal(HttpStatusCode.Accepted, refreshResponse.StatusCode);
			Assert.Equal(1, state.RefreshRequests);

			using var refreshMethodResponse = await client.GetAsync("/api/v1/refresh");
			Assert.Equal(HttpStatusCode.MethodNotAllowed, refreshMethodResponse.StatusCode);

			using var methodResponse = await client.PutAsync("/api/v1/state", null);
			Assert.Equal(HttpStatusCode.MethodNotAllowed, methodResponse.StatusCode);
		}
		finally {
			await service.StopAsync(CancellationToken.None);
			await service.DisposeAsync();
		}
	}

	private static WorkflowRuntimeProvider CreateWorkflowProvider() {
		var parser = new ServiceConfigParser(
			new TrackerAdapterRegistry([new LinearTrackerProfile()]),
			new TestEnvironment());
		return new WorkflowRuntimeProvider(parser, NullLogger<WorkflowRuntimeProvider>.Instance);
	}

	private sealed class FakeRuntimeStateView : IRuntimeStateView {
		private readonly IssueRuntimeSnapshot _issue;
		private readonly OrchestratorSnapshot _snapshot;
		private int _refreshRequests;

		public FakeRuntimeStateView() {
			var now = DateTimeOffset.UtcNow;
			var tokens = new CodexTokenUsage(10, 5, 15);
			var running = new RunningSnapshot(
				"opaque-1",
				"ABC-1",
				"https://tracker.example/ABC-1",
				"In Progress",
				"thread-1-turn-1",
				123,
				2,
				AttemptPhase.StreamingTurn,
				"notification",
				"Working",
				now.AddMinutes(-1),
				now,
				tokens,
				"/tmp/ABC-1");
			var retry = new RetrySnapshot(
				"opaque-2",
				"ABC-2",
				null,
				2,
				now.AddSeconds(20),
				"test");
			_issue = new IssueRuntimeSnapshot(
				running.IssueId,
				running.IssueIdentifier,
				running.IssueUrl,
				running.State,
				"running",
				running.WorkspacePath,
				running,
				null);
			_snapshot = new OrchestratorSnapshot(
				now,
				30_000,
				10,
				null,
				[running],
				[retry],
				new CodexTotalsSnapshot(10, 5, 15, 60),
				new JsonObject { ["remaining"] = 42 },
				[_issue]);
		}

		public int RefreshRequests => Volatile.Read(ref _refreshRequests);

		public OrchestratorSnapshot GetSnapshot() => _snapshot;

		public IssueRuntimeSnapshot? FindIssue(string issueIdentifier) =>
			string.Equals(issueIdentifier, _issue.IssueIdentifier, StringComparison.OrdinalIgnoreCase)
				? _issue
				: null;

		public bool RequestRefresh() {
			Interlocked.Increment(ref _refreshRequests);
			return true;
		}
	}
}
