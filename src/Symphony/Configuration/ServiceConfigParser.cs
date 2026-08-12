using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Symphony.Domain;
using Symphony.Tracker;

namespace Symphony.Configuration;

public sealed partial class ServiceConfigParser(
	ITrackerAdapterRegistry trackerAdapters,
	IEnvironmentVariables environment) {
	private const int DefaultPollingIntervalMs = 30_000;
	private const int DefaultHookTimeoutMs = 60_000;
	private const int DefaultMaxConcurrentAgents = 10;
	private const int DefaultMaxTurns = 20;
	private const int DefaultMaxRetryBackoffMs = 300_000;
	private const int DefaultTurnTimeoutMs = 3_600_000;
	private const int DefaultReadTimeoutMs = 5_000;
	private const int DefaultStallTimeoutMs = 300_000;

	public WorkflowRuntime Parse(WorkflowDocument document) {
		var root = document.Config;
		var tracker = ParseTracker(GetObject(root, "tracker", required: true), document.Path);
		var polling = ParsePolling(GetObject(root, "polling", required: false), document.Path);
		var workspace = ParseWorkspace(GetObject(root, "workspace", required: false), document.Path);
		var hooks = ParseHooks(GetObject(root, "hooks", required: false), document.Path);
		var agent = ParseAgent(GetObject(root, "agent", required: false), document.Path);
		var codex = ParseCodex(GetObject(root, "codex", required: false), document.Path);
		var server = ParseServer(GetObject(root, "server", required: false), document.Path);

		return new WorkflowRuntime(
			document,
			new ServiceConfig(tracker, polling, workspace, hooks, agent, codex, server));
	}

	private TrackerConfig ParseTracker(JsonObject? node, string workflowPath) {
		if (node is null) {
			throw Invalid("tracker must be a map and tracker.kind is required.", workflowPath);
		}

		var kind = GetRequiredString(node, "kind", "tracker.kind", workflowPath).Trim();
		if (!trackerAdapters.TryGet(kind, out var profile)) {
			throw new TrackerException(
				TrackerErrorCategory.UnsupportedTrackerKind,
				$"Unsupported tracker kind '{kind}'.");
		}

		var rawProvider = GetObject(node, "provider", required: false) ?? [];
		var resolution = profile.ResolveAndValidateProvider(
			rawProvider.DeepClone().AsObject(),
			environment);

		var requiredLabels = GetStringList(node, "required_labels", workflowPath, defaultValue: [])
			.Select(static label => label.Trim().ToLowerInvariant())
			.Distinct(StringComparer.Ordinal)
			.ToArray();

		var activeStates = GetStateList(
			node,
			"active_states",
			profile.DefaultActiveStates,
			workflowPath);
		var terminalStates = GetStateList(
			node,
			"terminal_states",
			profile.DefaultTerminalStates,
			workflowPath);

		return new TrackerConfig(
			profile.Kind,
			resolution.Provider.DeepClone().AsObject(),
			requiredLabels,
			activeStates,
			terminalStates,
			new HashSet<string>(resolution.SecretEnvironmentNames, StringComparer.OrdinalIgnoreCase));
	}

	private static PollingConfig ParsePolling(JsonObject? node, string workflowPath) {
		var interval = GetInt(node, "interval_ms", DefaultPollingIntervalMs, "polling.interval_ms", workflowPath);
		if (interval <= 0) {
			throw Invalid("polling.interval_ms must be a positive integer.", workflowPath);
		}

		return new PollingConfig(interval);
	}

	private WorkspaceConfig ParseWorkspace(JsonObject? node, string workflowPath) {
		var configured = GetString(node, "root", null, "workspace.root", workflowPath)
			?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "symphony_workspaces");
		var expanded = ExpandPath(configured, workflowPath);
		var workflowDirectory = System.IO.Path.GetDirectoryName(workflowPath)
			?? throw Invalid("The workflow path has no parent directory.", workflowPath);

		string absolute;
		try {
			absolute = System.IO.Path.GetFullPath(expanded, workflowDirectory);
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			throw new WorkflowException(
				WorkflowErrorCode.InvalidConfiguration,
				$"workspace.root is not a valid path: {exception.Message}",
				workflowPath,
				exception);
		}

		return new WorkspaceConfig(absolute);
	}

	private static HooksConfig ParseHooks(JsonObject? node, string workflowPath) {
		var timeout = GetInt(node, "timeout_ms", DefaultHookTimeoutMs, "hooks.timeout_ms", workflowPath);
		if (timeout <= 0) {
			throw Invalid("hooks.timeout_ms must be a positive integer.", workflowPath);
		}

		return new HooksConfig(
			GetString(node, "after_create", null, "hooks.after_create", workflowPath),
			GetString(node, "before_run", null, "hooks.before_run", workflowPath),
			GetString(node, "after_run", null, "hooks.after_run", workflowPath),
			GetString(node, "before_remove", null, "hooks.before_remove", workflowPath),
			timeout);
	}

	private static AgentConfig ParseAgent(JsonObject? node, string workflowPath) {
		var maxConcurrent = GetInt(
			node,
			"max_concurrent_agents",
			DefaultMaxConcurrentAgents,
			"agent.max_concurrent_agents",
			workflowPath);
		var maxTurns = GetInt(node, "max_turns", DefaultMaxTurns, "agent.max_turns", workflowPath);
		if (maxTurns <= 0) {
			throw Invalid("agent.max_turns must be a positive integer.", workflowPath);
		}

		var retryCap = GetInt(
			node,
			"max_retry_backoff_ms",
			DefaultMaxRetryBackoffMs,
			"agent.max_retry_backoff_ms",
			workflowPath);
		if (retryCap < 0) {
			throw Invalid("agent.max_retry_backoff_ms must be zero or greater.", workflowPath);
		}

		var perState = new Dictionary<string, int>(StringComparer.Ordinal);
		if (node is not null && node.TryGetPropertyValue("max_concurrent_agents_by_state", out var mapNode)) {
			if (mapNode is not JsonObject map) {
				throw Invalid("agent.max_concurrent_agents_by_state must be a map.", workflowPath);
			}

			foreach (var pair in map) {
				var normalizedState = IssueNormalization.NormalizeState(pair.Key);
				if (normalizedState.Length == 0 || !TryGetInt(pair.Value, out var value) || value <= 0) {
					continue;
				}

				perState[normalizedState] = value;
			}
		}

		return new AgentConfig(maxConcurrent, maxTurns, retryCap, perState);
	}

	private static CodexConfig ParseCodex(JsonObject? node, string workflowPath) {
		var command = GetString(node, "command", "codex app-server", "codex.command", workflowPath)!;
		if (string.IsNullOrWhiteSpace(command)) {
			throw Invalid("codex.command must be a non-empty string.", workflowPath);
		}

		var approvalPolicy = CloneProperty(node, "approval_policy") ?? JsonValue.Create("never")!;
		var threadSandbox = GetString(
			node,
			"thread_sandbox",
			"workspace-write",
			"codex.thread_sandbox",
			workflowPath)!;
		var turnSandbox = CloneProperty(node, "turn_sandbox_policy") as JsonObject;
		if (node is not null
			&& node.TryGetPropertyValue("turn_sandbox_policy", out var rawTurnSandbox)
			&& rawTurnSandbox is not null
			&& turnSandbox is null) {
			throw Invalid("codex.turn_sandbox_policy must be a map or null.", workflowPath);
		}

		var turnTimeout = GetInt(node, "turn_timeout_ms", DefaultTurnTimeoutMs, "codex.turn_timeout_ms", workflowPath);
		var readTimeout = GetInt(node, "read_timeout_ms", DefaultReadTimeoutMs, "codex.read_timeout_ms", workflowPath);
		var stallTimeout = GetInt(node, "stall_timeout_ms", DefaultStallTimeoutMs, "codex.stall_timeout_ms", workflowPath);
		if (turnTimeout <= 0 || readTimeout <= 0) {
			throw Invalid("codex turn and read timeouts must be positive integers.", workflowPath);
		}

		return new CodexConfig(
			command,
			approvalPolicy,
			threadSandbox,
			turnSandbox,
			turnTimeout,
			readTimeout,
			stallTimeout);
	}

	private static ServerConfig ParseServer(JsonObject? node, string workflowPath) {
		if (node is null || !node.TryGetPropertyValue("port", out var portNode) || portNode is null) {
			return new ServerConfig(null);
		}

		if (!TryGetInt(portNode, out var port) || port is < 0 or > 65_535) {
			throw Invalid("server.port must be an integer from 0 through 65535.", workflowPath);
		}

		return new ServerConfig(port);
	}

	private string ExpandPath(string value, string workflowPath) {
		var expanded = value;
		if (expanded == "~") {
			expanded = environment.HomeDirectory;
		}
		else if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal)) {
			expanded = System.IO.Path.Combine(environment.HomeDirectory, expanded[2..]);
		}

		expanded = PathVariableRegex().Replace(expanded, match => {
			var name = match.Groups["braced"].Success
				? match.Groups["braced"].Value
				: match.Groups["plain"].Value;
			var resolved = environment.GetValue(name);
			if (string.IsNullOrEmpty(resolved)) {
				throw Invalid($"workspace.root references missing environment variable '{name}'.", workflowPath);
			}

			return resolved;
		});

		return expanded;
	}

	private static List<string> GetStateList(
		JsonObject node,
		string propertyName,
		IReadOnlyList<string>? adapterDefault,
		string workflowPath) {
		if (!node.ContainsKey(propertyName)) {
			if (adapterDefault is null) {
				throw Invalid($"tracker.{propertyName} is required by this adapter.", workflowPath);
			}

			return [.. adapterDefault];
		}

		return GetStringList(node, propertyName, workflowPath, defaultValue: null);
	}

	private static JsonObject? GetObject(JsonObject? parent, string propertyName, bool required) {
		if (parent is null || !parent.TryGetPropertyValue(propertyName, out var value) || value is null) {
			return required ? null : null;
		}

		if (value is JsonObject result) {
			return result;
		}

		throw Invalid($"{propertyName} must be a map.", null);
	}

	private static string GetRequiredString(
		JsonObject node,
		string propertyName,
		string displayName,
		string workflowPath) =>
		GetString(node, propertyName, null, displayName, workflowPath)
		?? throw Invalid($"{displayName} is required.", workflowPath);

	private static string? GetString(
		JsonObject? node,
		string propertyName,
		string? defaultValue,
		string displayName,
		string workflowPath) {
		if (node is null || !node.TryGetPropertyValue(propertyName, out var value) || value is null) {
			return defaultValue;
		}

		if (value is JsonValue scalar && scalar.TryGetValue<string>(out var result)) {
			return result;
		}

		throw Invalid($"{displayName} must be a string or null.", workflowPath);
	}

	private static int GetInt(
		JsonObject? node,
		string propertyName,
		int defaultValue,
		string displayName,
		string workflowPath) {
		if (node is null || !node.TryGetPropertyValue(propertyName, out var value) || value is null) {
			return defaultValue;
		}

		if (TryGetInt(value, out var result)) {
			return result;
		}

		throw Invalid($"{displayName} must be an integer.", workflowPath);
	}

	private static bool TryGetInt(JsonNode? value, out int result) {
		if (value is JsonValue scalar) {
			if (scalar.TryGetValue<int>(out result)) {
				return true;
			}

			if (scalar.TryGetValue<long>(out var longValue) && longValue is >= int.MinValue and <= int.MaxValue) {
				result = (int)longValue;
				return true;
			}
		}

		result = default;
		return false;
	}

	private static List<string> GetStringList(
		JsonObject node,
		string propertyName,
		string workflowPath,
		IReadOnlyList<string>? defaultValue) {
		if (!node.TryGetPropertyValue(propertyName, out var value) || value is null) {
			return defaultValue is null
				? throw Invalid($"tracker.{propertyName} must be a list of strings.", workflowPath)
				: [.. defaultValue];
		}

		if (value is not JsonArray array) {
			throw Invalid($"tracker.{propertyName} must be a list of strings.", workflowPath);
		}

		var result = new List<string>(array.Count);
		foreach (var item in array) {
			if (item is not JsonValue scalar || !scalar.TryGetValue<string>(out var text)) {
				throw Invalid($"tracker.{propertyName} must contain only strings.", workflowPath);
			}

			result.Add(text);
		}

		return result;
	}

	private static JsonNode? CloneProperty(JsonObject? node, string propertyName) =>
		node is not null && node.TryGetPropertyValue(propertyName, out var value)
			? value?.DeepClone()
			: null;

	private static WorkflowException Invalid(string message, string? workflowPath) =>
		new(WorkflowErrorCode.InvalidConfiguration, message, workflowPath);

	[GeneratedRegex(@"\$(?:\{(?<braced>[A-Za-z_][A-Za-z0-9_]*)\}|(?<plain>[A-Za-z_][A-Za-z0-9_]*))")]
	private static partial Regex PathVariableRegex();
}
