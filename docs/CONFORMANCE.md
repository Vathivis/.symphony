# Conformance status

## Targets

- Service specification: local [`SPEC.md`](../SPEC.md), upstream commit recorded
  in [`UPSTREAM.md`](../UPSTREAM.md)
- Runtime: .NET 10
- Codex app-server protocol tested target: `codex-cli 0.146.1`
- Shipped tracker profile: Linear

## Core conformance evidence

The deterministic tests under `tests/Symphony.Tests` cover the required core
matrix:

| Specification area | Main test files |
| --- | --- |
| Workflow path, YAML, defaults, environment values, reload, last-good behavior | `Configuration/*Tests.cs` |
| Strict `issue` and `attempt` prompt context | `Templating/PromptTemplateRendererTests.cs` |
| Workspace keys, containment, cwd, hook gates, timeout, and cleanup | `Workspace/*Tests.cs` |
| Linear scope, pagination, normalization, opaque refresh, malformed data, dispatchability, and errors | `Tracker/LinearIssueTrackerClientTests.cs` |
| Sort, eligibility, slots, backoff, reconciliation, cleanup, stalls, retry, and runtime snapshots | `Orchestration/*Tests.cs` |
| `bash -lc`, secret removal, target-native cwd, framing, protocol lifecycle, timeout, approvals, input, tools, telemetry, and process failure | `Codex/*Tests.cs` |
| CLI paths, exit codes, and startup failure | `Hosting/*Tests.cs` |
| Optional dashboard and JSON API | `Status/StatusServerHostedServiceTests.cs` |

Build analyzers and warnings are treated as errors. The final release check is:

```text
dotnet restore Symphony.slnx
dotnet build Symphony.slnx --configuration Release --no-restore
dotnet test Symphony.slnx --configuration Release --no-build
dotnet format Symphony.slnx --verify-no-changes --no-restore
dotnet list Symphony.slnx package --vulnerable --include-transitive
```

## Shipped extension

The optional HTTP server extension is shipped. It supports CLI-over-config port
precedence, port 0, loopback-only binding, the baseline dashboard and API,
snake-case JSON, 404 error envelopes, HTTP 405 for unsupported methods, and a
best-effort refresh trigger. Its tests use a real ephemeral Kestrel listener.

## Not shipped

- provider-native agent tools
- SSH worker-pool extension
- retry or live-session persistence
- configurable non-loopback status binding
- a generic tracker mutation API

These items are optional or explicitly deferred by the specification. Their
absence does not change the core scheduler contract.

## Real integration profile

The normal test run does not use a live Linear credential or start a paid Codex
turn. A gated read-only Linear smoke test is reported as skipped unless an
operator explicitly enables it. Before production use, run that profile with
an isolated project and validate hooks, bash path mapping, Codex authentication,
and the chosen HTTP port on the target host.

PowerShell:

```powershell
$env:SYMPHONY_RUN_REAL_INTEGRATION = "1"
$env:LINEAR_API_KEY = "lin_api_..."
$env:SYMPHONY_LINEAR_PROJECT_SLUG = "isolated-project-slug"
$env:SYMPHONY_LINEAR_STATE = "Todo"
dotnet test Symphony.slnx --configuration Release --filter "Profile=RealIntegration"
```

The profile performs read-only Linear requests. It does not mutate an issue or
start a Codex turn.
