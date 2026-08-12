using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Symphony.Configuration;
using Symphony.Domain;

namespace Symphony.Tracker;

public sealed partial class LinearIssueTrackerClient(
	HttpClient httpClient,
	ILogger<LinearIssueTrackerClient> logger) : IIssueTrackerClient {
	private const int MaximumResponseBytes = 10 * 1024 * 1024;
	private const int MaximumPages = 10_000;

	private const string IssuesByStatesQuery = """
		query SymphonyIssues($states: [String!]!, $projectSlug: String!, $first: Int!, $after: String) {
		  issues(
		    first: $first
		    after: $after
		    filter: {
		      project: { slugId: { eq: $projectSlug } }
		      state: { name: { in: $states } }
		    }
		  ) {
		    nodes {
		      id
		      identifier
		      title
		      description
		      priority
		      state { name }
		      branchName
		      url
		      assignee { id }
		      labels(first: 250) { nodes { name } }
		      inverseRelations(first: 250) {
		        nodes {
		          type
		          issue { id identifier state { name } }
		        }
		        pageInfo { hasNextPage }
		      }
		      createdAt
		      updatedAt
		    }
		    pageInfo { hasNextPage endCursor }
		  }
		}
		""";

	private const string IssuesByIdsQuery = """
		query SymphonyIssueRefresh($issueIds: [ID!]!, $projectSlug: String!, $first: Int!, $after: String) {
		  issues(
		    first: $first
		    after: $after
		    filter: {
		      id: { in: $issueIds }
		      project: { slugId: { eq: $projectSlug } }
		    }
		  ) {
		    nodes {
		      id
		      identifier
		      title
		      description
		      priority
		      state { name }
		      branchName
		      url
		      assignee { id }
		      labels(first: 250) { nodes { name } }
		      inverseRelations(first: 250) {
		        nodes {
		          type
		          issue { id identifier state { name } }
		        }
		        pageInfo { hasNextPage }
		      }
		      createdAt
		      updatedAt
		    }
		    pageInfo { hasNextPage endCursor }
		  }
		}
		""";

	public string Kind => LinearTrackerProfile.AdapterKind;

	public Task<IReadOnlyList<Issue>> FetchIssuesByStatesAsync(
		TrackerConfig config,
		IReadOnlyCollection<string> stateNames,
		CancellationToken cancellationToken) {
		ArgumentNullException.ThrowIfNull(config);
		ArgumentNullException.ThrowIfNull(stateNames);
		if (stateNames.Count == 0) {
			return Task.FromResult<IReadOnlyList<Issue>>([]);
		}

		var states = stateNames.Select(static state => state.Trim()).ToArray();
		return FetchAllPagesAsync(
			config,
			IssuesByStatesQuery,
			new JsonObject {
				["states"] = new JsonArray(states
					.Select(static state => (JsonNode?)JsonValue.Create(state))
					.ToArray())
			},
			strictRecords: false,
			requestedIds: null,
			cancellationToken);
	}

	public Task<IReadOnlyList<Issue>> FetchIssuesByIdsAsync(
		TrackerConfig config,
		IReadOnlyCollection<string> issueIds,
		CancellationToken cancellationToken) {
		ArgumentNullException.ThrowIfNull(config);
		ArgumentNullException.ThrowIfNull(issueIds);
		if (issueIds.Count == 0) {
			return Task.FromResult<IReadOnlyList<Issue>>([]);
		}

		var ids = issueIds.Distinct(StringComparer.Ordinal).ToArray();
		return FetchAllPagesAsync(
			config,
			IssuesByIdsQuery,
			new JsonObject {
				["issueIds"] = new JsonArray(ids
					.Select(static id => (JsonNode?)JsonValue.Create(id))
					.ToArray())
			},
			strictRecords: true,
			requestedIds: new HashSet<string>(ids, StringComparer.Ordinal),
			cancellationToken);
	}

	private async Task<IReadOnlyList<Issue>> FetchAllPagesAsync(
		TrackerConfig config,
		string query,
		JsonObject operationVariables,
		bool strictRecords,
		HashSet<string>? requestedIds,
		CancellationToken cancellationToken) {
		ValidateConfig(config);
		var endpoint = GetProviderString(config.Provider, "endpoint");
		var apiKey = GetProviderString(config.Provider, "api_key");
		var projectSlug = GetProviderString(config.Provider, "project_slug");
		var pageSize = GetProviderInteger(config.Provider, "page_size");
		var timeoutMs = GetProviderInteger(config.Provider, "timeout_ms");
		using var timeoutSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
		using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
			cancellationToken,
			timeoutSource.Token);

		var issues = new List<Issue>();
		var returnedIds = new HashSet<string>(StringComparer.Ordinal);
		var seenCursors = new HashSet<string>(StringComparer.Ordinal);
		string? cursor = null;
		var page = 0;

		try {
			do {
				page++;
				if (page > MaximumPages) {
					throw new TrackerException(
						TrackerErrorCategory.TrackerPagination,
						"Linear pagination exceeded the safety page limit.");
				}

				var variables = operationVariables.DeepClone().AsObject();
				variables["projectSlug"] = projectSlug;
				variables["first"] = pageSize;
				variables["after"] = cursor;
				using var document = await SendAsync(
					endpoint,
					apiKey,
					query,
					variables,
					linkedSource.Token).ConfigureAwait(false);

				var connection = GetIssuesConnection(document.RootElement);
				foreach (var node in connection.Nodes.EnumerateArray()) {
					Issue? issue;
					try {
						issue = NormalizeIssue(node, config);
					}
					catch (TrackerException exception) when (!strictRecords) {
						LogMalformedRecordOmitted(logger, exception.Message);
						continue;
					}

					if (!returnedIds.Add(issue.Id)) {
						throw new TrackerException(
							TrackerErrorCategory.TrackerResponse,
							$"Linear returned duplicate issue id '{issue.Id}'.");
					}

					if (requestedIds is not null && !requestedIds.Contains(issue.Id)) {
						throw new TrackerException(
							TrackerErrorCategory.TrackerResponse,
							"Linear returned an issue outside the requested ID set.");
					}

					issues.Add(issue);
				}

				if (!connection.HasNextPage) {
					break;
				}

				if (string.IsNullOrWhiteSpace(connection.EndCursor)
					|| !seenCursors.Add(connection.EndCursor)) {
					throw new TrackerException(
						TrackerErrorCategory.TrackerPagination,
						"Linear pagination returned a missing or repeated end cursor.");
				}

				cursor = connection.EndCursor;
			}
			while (true);
		}
		catch (OperationCanceledException exception) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
			throw new TrackerException(
				TrackerErrorCategory.TrackerRequest,
				$"Linear request timed out after {timeoutMs} ms.",
				exception);
		}

		return issues;
	}

	private async Task<JsonDocument> SendAsync(
		string endpoint,
		string apiKey,
		string query,
		JsonObject variables,
		CancellationToken cancellationToken) {
		using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
		request.Headers.TryAddWithoutValidation("Authorization", apiKey);
		request.Content = JsonContent.Create(new JsonObject {
			["query"] = query,
			["variables"] = variables
		});

		HttpResponseMessage response;
		try {
			response = await httpClient.SendAsync(
				request,
				HttpCompletionOption.ResponseHeadersRead,
				cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is HttpRequestException or IOException) {
			throw new TrackerException(
				TrackerErrorCategory.TrackerRequest,
				"Linear request failed before a valid response was received.",
				exception);
		}
		catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested) {
			throw new TrackerException(
				TrackerErrorCategory.TrackerRequest,
				"Linear request was canceled by the HTTP transport.",
				exception);
		}

		using (response) {
			if (response.StatusCode == HttpStatusCode.TooManyRequests) {
				throw new TrackerException(
					TrackerErrorCategory.TrackerRateLimited,
					"Linear rate limited the request.");
			}

			try {
				await response.Content.LoadIntoBufferAsync(
					MaximumResponseBytes,
					cancellationToken).ConfigureAwait(false);
			}
			catch (HttpRequestException exception) {
				throw new TrackerException(
					TrackerErrorCategory.TrackerResponse,
					"Linear response exceeded the maximum allowed size.",
					exception);
			}

			JsonDocument document;
			try {
				var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
				document = await JsonDocument.ParseAsync(
					stream,
					cancellationToken: cancellationToken).ConfigureAwait(false);
			}
			catch (JsonException exception) when (!response.IsSuccessStatusCode) {
				throw new TrackerException(
					TrackerErrorCategory.TrackerStatus,
					$"Linear returned HTTP status {(int)response.StatusCode}.",
					exception);
			}
			catch (JsonException exception) {
				throw new TrackerException(
					TrackerErrorCategory.TrackerResponse,
					"Linear returned malformed JSON.",
					exception);
			}

			if (TryGetGraphQlError(document.RootElement, out var graphQlMessage, out var rateLimited)) {
				document.Dispose();
				throw new TrackerException(
					rateLimited ? TrackerErrorCategory.TrackerRateLimited : TrackerErrorCategory.TrackerResponse,
					rateLimited
						? "Linear rate limited the GraphQL request."
						: $"Linear GraphQL request failed: {graphQlMessage}");
			}

			if (!response.IsSuccessStatusCode) {
				document.Dispose();
				throw new TrackerException(
					TrackerErrorCategory.TrackerStatus,
					$"Linear returned HTTP status {(int)response.StatusCode}.");
			}

			return document;
		}
	}

	private static Issue NormalizeIssue(JsonElement node, TrackerConfig config) {
		if (node.ValueKind != JsonValueKind.Object) {
			throw Malformed("Linear issue record is not an object.");
		}

		var id = GetRequiredString(node, "id");
		var identifier = GetRequiredString(node, "identifier");
		var title = GetRequiredString(node, "title");
		var state = TryGetJsonProperty(node, "state", out var stateNode)
			? GetRequiredString(stateNode, "name")
			: throw Malformed("Linear issue record has no state object.");
		var labels = ReadLabels(node);
		var (blockers, blockerDataComplete) = ReadBlockers(node);
		var assigneeId = ReadNestedString(node, "assignee", "id");
		var configuredAssignee = GetOptionalProviderString(config.Provider, "assignee");
		var terminalStates = new HashSet<string>(
			config.TerminalStates.Select(IssueNormalization.NormalizeState),
			StringComparer.Ordinal);
		var assignmentMatches = string.IsNullOrWhiteSpace(configuredAssignee)
			|| string.Equals(configuredAssignee.Trim(), assigneeId, StringComparison.OrdinalIgnoreCase);
		var blockersClear = blockers.All(blocker =>
			blocker.State is not null
			&& terminalStates.Contains(IssueNormalization.NormalizeState(blocker.State)));

		return new Issue {
			Id = id,
			NativeRef = new JsonObject {
				["linear_issue_id"] = id,
				["project_slug"] = GetProviderString(config.Provider, "project_slug")
			},
			Identifier = identifier,
			Title = title,
			Description = GetOptionalString(node, "description"),
			Priority = GetPriority(node),
			State = state,
			BranchName = GetOptionalString(node, "branchName"),
			Url = GetOptionalString(node, "url"),
			AssigneeId = assigneeId,
			Labels = labels,
			BlockedBy = blockers,
			Dispatchable = assignmentMatches && blockerDataComplete && blockersClear,
			CreatedAt = GetTimestamp(node, "createdAt"),
			UpdatedAt = GetTimestamp(node, "updatedAt")
		};
	}

	private static IReadOnlyList<string> ReadLabels(JsonElement node) {
		if (!TryGetJsonProperty(node, "labels", out var labels)
			|| !TryGetJsonProperty(labels, "nodes", out var nodes)
			|| nodes.ValueKind != JsonValueKind.Array) {
			return [];
		}

		return IssueNormalization.NormalizeLabels(nodes.EnumerateArray().Select(static label =>
			GetOptionalString(label, "name")));
	}

	private static (List<IssueBlocker> Blockers, bool Complete) ReadBlockers(JsonElement node) {
		if (!TryGetJsonProperty(node, "inverseRelations", out var relations)
			|| !TryGetJsonProperty(relations, "nodes", out var nodes)
			|| nodes.ValueKind != JsonValueKind.Array
			|| !TryGetJsonProperty(relations, "pageInfo", out var pageInfo)
			|| !TryGetJsonProperty(pageInfo, "hasNextPage", out var hasNextPage)
			|| hasNextPage.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) {
			return ([], Complete: false);
		}

		var result = new List<IssueBlocker>();
		foreach (var relation in nodes.EnumerateArray()) {
			if (!string.Equals(GetOptionalString(relation, "type"), "blocks", StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			if (!TryGetJsonProperty(relation, "issue", out var blocker)
				|| blocker.ValueKind != JsonValueKind.Object) {
				result.Add(new IssueBlocker(null, null, null));
				continue;
			}

			result.Add(new IssueBlocker(
				GetOptionalString(blocker, "id"),
				GetOptionalString(blocker, "identifier"),
				ReadNestedString(blocker, "state", "name")));
		}

		return (result, Complete: hasNextPage.ValueKind == JsonValueKind.False);
	}

	private static (JsonElement Nodes, bool HasNextPage, string? EndCursor) GetIssuesConnection(
		JsonElement root) {
		if (!TryGetJsonProperty(root, "data", out var data)
			|| !TryGetJsonProperty(data, "issues", out var issues)
			|| !TryGetJsonProperty(issues, "nodes", out var nodes)
			|| nodes.ValueKind != JsonValueKind.Array
			|| !TryGetJsonProperty(issues, "pageInfo", out var pageInfo)
			|| !TryGetJsonProperty(pageInfo, "hasNextPage", out var next)
			|| next.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) {
			throw new TrackerException(
				TrackerErrorCategory.TrackerResponse,
				"Linear response has no complete issues connection.");
		}

		var hasNextPage = next.ValueKind is JsonValueKind.True;
		var endCursor = GetOptionalString(pageInfo, "endCursor");
		return (nodes, hasNextPage, endCursor);
	}

	private static bool TryGetGraphQlError(
		JsonElement root,
		out string message,
		out bool rateLimited) {
		message = string.Empty;
		rateLimited = false;
		if (!TryGetJsonProperty(root, "errors", out var errors)
			|| errors.ValueKind != JsonValueKind.Array
			|| errors.GetArrayLength() == 0) {
			return false;
		}

		var first = errors[0];
		message = GetOptionalString(first, "message") ?? "unknown GraphQL error";
		if (message.Length > 512) {
			message = message[..512];
		}

		foreach (var error in errors.EnumerateArray()) {
			if (TryGetJsonProperty(error, "extensions", out var extensions)
				&& string.Equals(
					GetOptionalString(extensions, "code"),
					"RATELIMITED",
					StringComparison.OrdinalIgnoreCase)) {
				rateLimited = true;
				break;
			}
		}

		return true;
	}

	private static void ValidateConfig(TrackerConfig config) {
		if (!string.Equals(config.Kind, LinearTrackerProfile.AdapterKind, StringComparison.OrdinalIgnoreCase)) {
			throw new TrackerException(
				TrackerErrorCategory.InvalidTrackerConfig,
				$"Linear client cannot handle tracker kind '{config.Kind}'.");
		}

		_ = GetProviderString(config.Provider, "endpoint");
		_ = GetProviderString(config.Provider, "api_key");
		_ = GetProviderString(config.Provider, "project_slug");
		_ = GetProviderInteger(config.Provider, "page_size");
		_ = GetProviderInteger(config.Provider, "timeout_ms");
	}

	private static string GetProviderString(JsonObject provider, string propertyName) =>
		GetOptionalProviderString(provider, propertyName) is { Length: > 0 } value
			? value
			: throw new TrackerException(
				TrackerErrorCategory.InvalidTrackerConfig,
				$"linear provider.{propertyName} is missing.");

	private static string? GetOptionalProviderString(JsonObject provider, string propertyName) {
		if (provider.TryGetPropertyValue(propertyName, out var node)
			&& node is JsonValue value
			&& value.TryGetValue<string>(out var result)) {
			return result;
		}

		return null;
	}

	private static int GetProviderInteger(JsonObject provider, string propertyName) {
		if (provider.TryGetPropertyValue(propertyName, out var node) && node is JsonValue value) {
			if (value.TryGetValue<int>(out var integer)) {
				return integer;
			}

			if (value.TryGetValue<long>(out var longValue) && longValue is >= int.MinValue and <= int.MaxValue) {
				return (int)longValue;
			}
		}

		throw new TrackerException(
			TrackerErrorCategory.InvalidTrackerConfig,
			$"linear provider.{propertyName} is missing or invalid.");
	}

	private static string GetRequiredString(JsonElement node, string propertyName) {
		var value = GetOptionalString(node, propertyName);
		return !string.IsNullOrWhiteSpace(value)
			? value
			: throw Malformed($"Linear issue record has no valid {propertyName}.");
	}

	private static string? GetOptionalString(JsonElement node, string propertyName) {
		if (TryGetJsonProperty(node, propertyName, out var value)
			&& value.ValueKind == JsonValueKind.String) {
			return value.GetString();
		}

		return null;
	}

	private static string? ReadNestedString(JsonElement node, string objectName, string propertyName) =>
		TryGetJsonProperty(node, objectName, out var nested)
		&& nested.ValueKind == JsonValueKind.Object
			? GetOptionalString(nested, propertyName)
			: null;

	private static int? GetPriority(JsonElement node) {
		if (!TryGetJsonProperty(node, "priority", out var priority)
			|| !priority.TryGetInt32(out var value)) {
			return null;
		}

		return value;
	}

	private static DateTimeOffset? GetTimestamp(JsonElement node, string propertyName) {
		var value = GetOptionalString(node, propertyName);
		return DateTimeOffset.TryParse(
			value,
			System.Globalization.CultureInfo.InvariantCulture,
			System.Globalization.DateTimeStyles.RoundtripKind,
			out var timestamp)
			? timestamp
			: null;
	}

	private static bool TryGetJsonProperty(
		JsonElement node,
		string propertyName,
		out JsonElement value) {
		if (node.ValueKind == JsonValueKind.Object
			&& node.TryGetProperty(propertyName, out value)) {
			return true;
		}

		value = default;
		return false;
	}

	private static TrackerException Malformed(string message) =>
		new(TrackerErrorCategory.TrackerResponse, message);

	[LoggerMessage(
		EventId = 2001,
		Level = LogLevel.Warning,
		Message = "event=tracker_record_omitted tracker_kind=linear error={Error}")]
	private static partial void LogMalformedRecordOmitted(ILogger logger, string error);
}
