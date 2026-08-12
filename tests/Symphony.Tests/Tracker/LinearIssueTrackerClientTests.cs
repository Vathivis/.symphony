using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Symphony.Configuration;
using Symphony.Tracker;

namespace Symphony.Tests.Tracker;

public sealed class LinearIssueTrackerClientTests {
	[Fact]
	public async Task EmptyInputsDoNotCallProvider() {
		var handler = new RecordingHandler();
		using var httpClient = new HttpClient(handler);
		var client = CreateClient(httpClient);

		var states = await client.FetchIssuesByStatesAsync(CreateConfig(), [], CancellationToken.None);
		var ids = await client.FetchIssuesByIdsAsync(CreateConfig(), [], CancellationToken.None);

		Assert.Empty(states);
		Assert.Empty(ids);
		Assert.Empty(handler.Requests);
	}

	[Fact]
	public async Task StateReadScopesPaginatesAndNormalizesFullSnapshots() {
		var handler = new RecordingHandler(
			CreateResponse(
				[CreateIssueNode("id-1", "ABC-1", labels: ["Feature", " BUG "])],
				hasNextPage: true,
				endCursor: "cursor-1"),
			CreateResponse(
				[CreateIssueNode("id-2", "ABC-2", blockerState: "In Progress")],
				hasNextPage: false,
				endCursor: null));
		using var httpClient = new HttpClient(handler);
		var client = CreateClient(httpClient);

		var issues = await client.FetchIssuesByStatesAsync(
			CreateConfig(),
			["Todo", "In Progress"],
			CancellationToken.None);

		Assert.Equal(["ABC-1", "ABC-2"], issues.Select(static issue => issue.Identifier));
		Assert.Equal(["feature", "bug"], issues[0].Labels);
		Assert.True(issues[0].Dispatchable);
		Assert.False(issues[1].Dispatchable);
		Assert.Equal("id-1", issues[0].NativeRef!["linear_issue_id"]!.GetValue<string>());
		Assert.Equal("project-1", issues[0].NativeRef!["project_slug"]!.GetValue<string>());
		Assert.Equal(2, handler.Requests.Count);
		Assert.Contains("slugId", handler.Requests[0].Body, StringComparison.Ordinal);
		Assert.Contains("\"projectSlug\":\"project-1\"", handler.Requests[0].Body, StringComparison.Ordinal);
		Assert.Contains("\"after\":\"cursor-1\"", handler.Requests[1].Body, StringComparison.Ordinal);
		Assert.Equal("test-api-key", handler.Requests[0].Authorization);
	}

	[Fact]
	public async Task StateReadOmitsMalformedRequiredRecords() {
		var malformed = CreateIssueNode("bad-id", "ABC-0");
		malformed.Remove("title");
		var handler = new RecordingHandler(CreateResponse(
			[malformed, CreateIssueNode("id-1", "ABC-1")],
			hasNextPage: false,
			endCursor: null));
		using var httpClient = new HttpClient(handler);

		var issues = await CreateClient(httpClient).FetchIssuesByStatesAsync(
			CreateConfig(),
			["Todo"],
			CancellationToken.None);

		Assert.Single(issues);
		Assert.Equal("id-1", issues[0].Id);
	}

	[Fact]
	public async Task IdRefreshFailsWhenReturnedRecordIsMalformed() {
		var malformed = CreateIssueNode("id-1", "ABC-1");
		malformed.Remove("state");
		var handler = new RecordingHandler(CreateResponse(
			[malformed],
			hasNextPage: false,
			endCursor: null));
		using var httpClient = new HttpClient(handler);

		var exception = await Assert.ThrowsAsync<TrackerException>(
			() => CreateClient(httpClient).FetchIssuesByIdsAsync(
				CreateConfig(),
				["id-1"],
				CancellationToken.None));

		Assert.Equal(TrackerErrorCategory.TrackerResponse, exception.Category);
	}

	[Fact]
	public async Task MalformedConnectionShapeUsesPortableResponseCategory() {
		var handler = new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK) {
			Content = JsonContent("[]")
		});
		using var httpClient = new HttpClient(handler);

		var exception = await Assert.ThrowsAsync<TrackerException>(
			() => CreateClient(httpClient).FetchIssuesByIdsAsync(
				CreateConfig(),
				["id-1"],
				CancellationToken.None));

		Assert.Equal(TrackerErrorCategory.TrackerResponse, exception.Category);
	}

	[Fact]
	public async Task IdRefreshUsesOpaqueIdsAndMayOmitInvisibleIds() {
		var handler = new RecordingHandler(CreateResponse(
			[CreateIssueNode("opaque-2", "ABC-2")],
			hasNextPage: false,
			endCursor: null));
		using var httpClient = new HttpClient(handler);

		var issues = await CreateClient(httpClient).FetchIssuesByIdsAsync(
			CreateConfig(),
			["opaque-1", "opaque-2"],
			CancellationToken.None);

		Assert.Single(issues);
		Assert.Equal("opaque-2", issues[0].Id);
		Assert.Equal("Issue ABC-2", issues[0].Title);
		Assert.Contains("$issueIds: [ID!]!", handler.Requests[0].Body, StringComparison.Ordinal);
		Assert.Contains("\"opaque-1\"", handler.Requests[0].Body, StringComparison.Ordinal);
	}

	[Fact]
	public async Task OptionalMetadataFallsBackToNullAndEmptyCollections() {
		var node = CreateIssueNode("id-1", "ABC-1");
		foreach (var property in new[]
		{
			"description",
			"priority",
			"branchName",
			"url",
			"assignee",
			"labels",
			"inverseRelations",
			"createdAt",
			"updatedAt"
		}) {
			node.Remove(property);
		}

		var handler = new RecordingHandler(CreateResponse([node], false, null));
		using var httpClient = new HttpClient(handler);

		var issue = Assert.Single(await CreateClient(httpClient).FetchIssuesByIdsAsync(
			CreateConfig(),
			["id-1"],
			CancellationToken.None));

		Assert.Null(issue.Description);
		Assert.Null(issue.Priority);
		Assert.Null(issue.BranchName);
		Assert.Null(issue.Url);
		Assert.Null(issue.AssigneeId);
		Assert.Null(issue.CreatedAt);
		Assert.Null(issue.UpdatedAt);
		Assert.Empty(issue.Labels);
		Assert.Empty(issue.BlockedBy);
		Assert.False(issue.Dispatchable);
	}

	[Fact]
	public async Task DuplicateIdInSuccessfulRefreshFailsAtomically() {
		var handler = new RecordingHandler(CreateResponse(
			[CreateIssueNode("id-1", "ABC-1"), CreateIssueNode("id-1", "ABC-1")],
			false,
			null));
		using var httpClient = new HttpClient(handler);

		var exception = await Assert.ThrowsAsync<TrackerException>(() =>
			CreateClient(httpClient).FetchIssuesByIdsAsync(
				CreateConfig(),
				["id-1"],
				CancellationToken.None));

		Assert.Equal(TrackerErrorCategory.TrackerResponse, exception.Category);
	}

	[Fact]
	public async Task AssigneeRuleProducesExplicitDispatchableValue() {
		var handler = new RecordingHandler(CreateResponse(
			[CreateIssueNode("id-1", "ABC-1", assigneeId: "user-1")],
			hasNextPage: false,
			endCursor: null));
		using var httpClient = new HttpClient(handler);

		var issues = await CreateClient(httpClient).FetchIssuesByStatesAsync(
			CreateConfig(assignee: "user-2"),
			["Todo"],
			CancellationToken.None);

		Assert.False(issues[0].Dispatchable);
		Assert.Equal("user-1", issues[0].AssigneeId);
	}

	[Fact]
	public async Task IntegerPriorityOutsideDispatchBucketIsPreserved() {
		var node = CreateIssueNode("id-1", "ABC-1");
		node["priority"] = 0;
		var handler = new RecordingHandler(CreateResponse([node], false, null));
		using var httpClient = new HttpClient(handler);

		var issue = Assert.Single(await CreateClient(httpClient).FetchIssuesByStatesAsync(
			CreateConfig(),
			["Todo"],
			CancellationToken.None));

		Assert.Equal(0, issue.Priority);
	}

	[Fact]
	public async Task IncompleteBlockerConnectionIsNotDispatchable() {
		var handler = new RecordingHandler(CreateResponse(
			[CreateIssueNode("id-1", "ABC-1", blockerHasNextPage: true)],
			hasNextPage: false,
			endCursor: null));
		using var httpClient = new HttpClient(handler);

		var issue = Assert.Single(await CreateClient(httpClient).FetchIssuesByStatesAsync(
			CreateConfig(),
			["Todo"],
			CancellationToken.None));

		Assert.False(issue.Dispatchable);
	}

	[Fact]
	public async Task GraphQlRateLimitUsesPortableCategory() {
		var response = new HttpResponseMessage(HttpStatusCode.BadRequest) {
			Content = JsonContent("""
				{
				  "errors": [
				    { "message": "slow down", "extensions": { "code": "RATELIMITED" } }
				  ]
				}
				""")
		};
		var handler = new RecordingHandler(response);
		using var httpClient = new HttpClient(handler);

		var exception = await Assert.ThrowsAsync<TrackerException>(
			() => CreateClient(httpClient).FetchIssuesByStatesAsync(
				CreateConfig(),
				["Todo"],
				CancellationToken.None));

		Assert.Equal(TrackerErrorCategory.TrackerRateLimited, exception.Category);
	}

	[Fact]
	public async Task NonJsonFailureResponseUsesPortableStatusCategory() {
		var handler = new RecordingHandler(new HttpResponseMessage(HttpStatusCode.BadGateway) {
			Content = new StringContent("upstream unavailable", Encoding.UTF8, "text/plain")
		});
		using var httpClient = new HttpClient(handler);

		var exception = await Assert.ThrowsAsync<TrackerException>(
			() => CreateClient(httpClient).FetchIssuesByStatesAsync(
				CreateConfig(),
				["Todo"],
				CancellationToken.None));

		Assert.Equal(TrackerErrorCategory.TrackerStatus, exception.Category);
	}

	[Fact]
	public async Task HttpTransportTimeoutUsesPortableRequestCategory() {
		using var httpClient = new HttpClient(new DelayedHandler()) {
			Timeout = TimeSpan.FromMilliseconds(20)
		};

		var exception = await Assert.ThrowsAsync<TrackerException>(
			() => CreateClient(httpClient).FetchIssuesByStatesAsync(
				CreateConfig(),
				["Todo"],
				CancellationToken.None));

		Assert.Equal(TrackerErrorCategory.TrackerRequest, exception.Category);
	}

	private static LinearIssueTrackerClient CreateClient(HttpClient httpClient) =>
		new(httpClient, NullLogger<LinearIssueTrackerClient>.Instance);

	private static TrackerConfig CreateConfig(string? assignee = null) {
		var provider = new JsonObject {
			["endpoint"] = "https://api.linear.app/graphql",
			["api_key"] = "test-api-key",
			["project_slug"] = "project-1",
			["assignee"] = assignee,
			["page_size"] = 1,
			["timeout_ms"] = 5_000
		};
		return new TrackerConfig(
			"linear",
			provider,
			[],
			["Todo", "In Progress"],
			["Done", "Closed"],
			new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LINEAR_API_KEY" });
	}

	private static JsonObject CreateIssueNode(
		string id,
		string identifier,
		IReadOnlyList<string>? labels = null,
		string? blockerState = null,
		string? assigneeId = "user-1",
		bool blockerHasNextPage = false) {
		var relations = new JsonArray();
		if (blockerState is not null) {
			relations.Add(new JsonObject {
				["type"] = "blocks",
				["issue"] = new JsonObject {
					["id"] = "blocker-id",
					["identifier"] = "ABC-0",
					["state"] = new JsonObject { ["name"] = blockerState }
				}
			});
		}

		return new JsonObject {
			["id"] = id,
			["identifier"] = identifier,
			["title"] = $"Issue {identifier}",
			["description"] = "Description",
			["priority"] = 1,
			["state"] = new JsonObject { ["name"] = "Todo" },
			["branchName"] = $"feature/{identifier.ToLowerInvariant()}",
			["url"] = $"https://linear.app/example/{identifier}",
			["assignee"] = assigneeId is null ? null : new JsonObject { ["id"] = assigneeId },
			["labels"] = new JsonObject {
				["nodes"] = new JsonArray((labels ?? [])
					.Select(static label => (JsonNode?)new JsonObject { ["name"] = label })
					.ToArray())
			},
			["inverseRelations"] = new JsonObject {
				["nodes"] = relations,
				["pageInfo"] = new JsonObject { ["hasNextPage"] = blockerHasNextPage }
			},
			["createdAt"] = "2026-08-11T10:00:00Z",
			["updatedAt"] = "2026-08-11T11:00:00Z"
		};
	}

	private static HttpResponseMessage CreateResponse(
		IReadOnlyList<JsonObject> issues,
		bool hasNextPage,
		string? endCursor) {
		var root = new JsonObject {
			["data"] = new JsonObject {
				["issues"] = new JsonObject {
					["nodes"] = new JsonArray(issues.Select(static issue => (JsonNode?)issue).ToArray()),
					["pageInfo"] = new JsonObject {
						["hasNextPage"] = hasNextPage,
						["endCursor"] = endCursor
					}
				}
			}
		};

		return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(root.ToJsonString()) };
	}

	private static StringContent JsonContent(string json) =>
		new(json, Encoding.UTF8, "application/json");

	private sealed record RecordedRequest(string Body, string? Authorization);

	private sealed class RecordingHandler(params HttpResponseMessage[] responses) : HttpMessageHandler {
		private readonly Queue<HttpResponseMessage> _responses = new(responses);

		public List<RecordedRequest> Requests { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request,
			CancellationToken cancellationToken) {
			var body = request.Content is null
				? string.Empty
				: await request.Content.ReadAsStringAsync(cancellationToken);
			Requests.Add(new RecordedRequest(
				body,
				request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null));

			return _responses.Count > 0
				? _responses.Dequeue()
				: throw new InvalidOperationException("No fake HTTP response remains.");
		}
	}

	private sealed class DelayedHandler : HttpMessageHandler {
		protected override async Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request,
			CancellationToken cancellationToken) {
			_ = request;
			await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
			return CreateResponse([], hasNextPage: false, endCursor: null);
		}
	}
}
