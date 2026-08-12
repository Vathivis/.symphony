using System.Text.Json.Nodes;

namespace Symphony.Configuration;

public sealed record TrackerConfig(
	string Kind,
	JsonObject Provider,
	IReadOnlyList<string> RequiredLabels,
	IReadOnlyList<string> ActiveStates,
	IReadOnlyList<string> TerminalStates,
	IReadOnlySet<string> SecretEnvironmentNames);

public sealed record PollingConfig(int IntervalMs);

public sealed record WorkspaceConfig(string Root);

public sealed record HooksConfig(
	string? AfterCreate,
	string? BeforeRun,
	string? AfterRun,
	string? BeforeRemove,
	int TimeoutMs);

public sealed record AgentConfig(
	int MaxConcurrentAgents,
	int MaxTurns,
	int MaxRetryBackoffMs,
	IReadOnlyDictionary<string, int> MaxConcurrentAgentsByState);

public sealed record CodexConfig(
	string Command,
	JsonNode ApprovalPolicy,
	string ThreadSandbox,
	JsonObject? TurnSandboxPolicy,
	int TurnTimeoutMs,
	int ReadTimeoutMs,
	int StallTimeoutMs);

public sealed record ServerConfig(int? Port);

public sealed record ServiceConfig(
	TrackerConfig Tracker,
	PollingConfig Polling,
	WorkspaceConfig Workspace,
	HooksConfig Hooks,
	AgentConfig Agent,
	CodexConfig Codex,
	ServerConfig Server);

public sealed record WorkflowRuntime(
	WorkflowDocument Document,
	ServiceConfig Config);
