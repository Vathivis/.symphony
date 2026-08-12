using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Symphony.Configuration;

namespace Symphony.Tracker;

public sealed partial class LinearTrackerProfile : ITrackerAdapterProfile {
	public const string AdapterKind = "linear";
	public const string DefaultEndpoint = "https://api.linear.app/graphql";
	public const string CanonicalApiKeyEnvironmentName = "LINEAR_API_KEY";

	public string Kind => AdapterKind;

	public IReadOnlyList<string>? DefaultActiveStates { get; } = ["Todo", "In Progress"];

	public IReadOnlyList<string>? DefaultTerminalStates { get; } =
		["Closed", "Cancelled", "Canceled", "Duplicate", "Done"];

	public TrackerProviderResolution ResolveAndValidateProvider(
		JsonObject provider,
		IEnvironmentVariables environment) {
		var result = provider.DeepClone().AsObject();
		var secretNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			CanonicalApiKeyEnvironmentName
		};

		var endpoint = GetOptionalString(result, "endpoint") ?? DefaultEndpoint;
		if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri)
			|| (endpointUri.Scheme != Uri.UriSchemeHttps && endpointUri.Scheme != Uri.UriSchemeHttp)) {
			throw new TrackerException(
				TrackerErrorCategory.InvalidTrackerConfig,
				"linear provider.endpoint must be an absolute HTTP or HTTPS URI.");
		}

		var projectSlug = GetOptionalString(result, "project_slug");
		if (string.IsNullOrWhiteSpace(projectSlug)) {
			throw new TrackerException(
				TrackerErrorCategory.InvalidTrackerConfig,
				"linear provider.project_slug is required.");
		}

		var configuredApiKey = GetOptionalString(result, "api_key");
		var apiKey = ResolveSecret(configuredApiKey, environment, secretNames);
		if (string.IsNullOrWhiteSpace(apiKey)) {
			throw new TrackerException(
				TrackerErrorCategory.MissingTrackerSecret,
				$"linear provider.api_key is missing; set it or {CanonicalApiKeyEnvironmentName}.");
		}

		var assignee = GetOptionalString(result, "assignee");
		var pageSize = GetOptionalInteger(result, "page_size") ?? 50;
		if (pageSize is < 1 or > 250) {
			throw new TrackerException(
				TrackerErrorCategory.InvalidTrackerConfig,
				"linear provider.page_size must be from 1 through 250.");
		}

		var timeoutMs = GetOptionalInteger(result, "timeout_ms") ?? 30_000;
		if (timeoutMs <= 0) {
			throw new TrackerException(
				TrackerErrorCategory.InvalidTrackerConfig,
				"linear provider.timeout_ms must be a positive integer.");
		}

		result["endpoint"] = endpoint;
		result["api_key"] = apiKey;
		result["project_slug"] = projectSlug.Trim();
		result["assignee"] = string.IsNullOrWhiteSpace(assignee) ? null : assignee.Trim();
		result["page_size"] = pageSize;
		result["timeout_ms"] = timeoutMs;

		return new TrackerProviderResolution(result, secretNames);
	}

	private static string? ResolveSecret(
		string? configured,
		IEnvironmentVariables environment,
		HashSet<string> secretNames) {
		if (configured is null) {
			return environment.GetValue(CanonicalApiKeyEnvironmentName);
		}

		var match = EnvironmentReferenceRegex().Match(configured);
		if (!match.Success) {
			return configured;
		}

		var name = match.Groups["name"].Value;
		secretNames.Add(name);
		return environment.GetValue(name);
	}

	private static string? GetOptionalString(JsonObject provider, string name) {
		if (!provider.TryGetPropertyValue(name, out var node) || node is null) {
			return null;
		}

		if (node is JsonValue value && value.TryGetValue<string>(out var result)) {
			return result;
		}

		throw new TrackerException(
			TrackerErrorCategory.InvalidTrackerConfig,
			$"linear provider.{name} must be a string or null.");
	}

	private static int? GetOptionalInteger(JsonObject provider, string name) {
		if (!provider.TryGetPropertyValue(name, out var node) || node is null) {
			return null;
		}

		if (node is JsonValue value) {
			if (value.TryGetValue<int>(out var integer)) {
				return integer;
			}

			if (value.TryGetValue<long>(out var longValue) && longValue is >= int.MinValue and <= int.MaxValue) {
				return (int)longValue;
			}
		}

		throw new TrackerException(
			TrackerErrorCategory.InvalidTrackerConfig,
			$"linear provider.{name} must be an integer or null.");
	}

	[GeneratedRegex(@"^\$(?<name>[A-Za-z_][A-Za-z0-9_]*)$")]
	private static partial Regex EnvironmentReferenceRegex();
}
