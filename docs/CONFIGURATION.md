# Configuration

## Workflow file

The first positional CLI argument selects a workflow file. Without it,
.symphony uses `WORKFLOW.md` in the current directory.

The file can start with YAML front matter between two `---` lines. The trimmed
Markdown body is the prompt template. Without front matter, the full file is
the prompt and the config map is empty. Missing files, malformed YAML,
non-map front matter, and template failures use typed error categories.

Unknown top-level and provider keys are preserved or ignored as allowed by the
specification. They do not override core values.

## Resolution and reload

Configuration is resolved in this order:

1. select the workflow path;
2. parse YAML;
3. apply built-in and adapter defaults;
4. resolve supported `$VAR_NAME` references;
5. coerce and validate typed values.

Environment variables do not globally override YAML. Expansion applies to
local paths and exact adapter secret references only. It does not rewrite a URI
or `codex.command`. A relative workspace root resolves beside the selected
workflow file. `~` expands only for the workspace path.

The runtime rereads and revalidates the file before each poll and retry
operation. A valid change replaces the runtime for future decisions. An invalid
change is logged, dispatch is skipped, reconciliation continues with the last
good configuration, and the service remains running.

## Core fields

| Field | Default | Validation or behavior |
| --- | --- | --- |
| `tracker.kind` | none | Required; shipped value is `linear` |
| `tracker.provider` | `{}` | Adapter-owned; see the Linear profile |
| `tracker.required_labels` | `[]` | Trimmed and case-insensitive; blank matches nothing |
| `tracker.active_states` | adapter default | Linear: `Todo`, `In Progress` |
| `tracker.terminal_states` | adapter default | Linear: `Closed`, `Cancelled`, `Canceled`, `Duplicate`, `Done` |
| `polling.interval_ms` | `30000` | Positive integer |
| `workspace.root` | system temp plus `symphony_workspaces` | Absolute after path expansion |
| `hooks.after_create` | null | Fatal; new workspace only |
| `hooks.before_run` | null | Fatal; every attempt |
| `hooks.after_run` | null | Best effort; every completed attempt with a workspace |
| `hooks.before_remove` | null | Best effort; existing workspace only |
| `hooks.timeout_ms` | `60000` | Positive integer; all hooks |
| `agent.max_concurrent_agents` | `10` | Integer; non-positive values leave no global slots |
| `agent.max_turns` | `20` | Positive integer |
| `agent.max_retry_backoff_ms` | `300000` | Zero or greater |
| `agent.max_concurrent_agents_by_state` | `{}` | Positive values kept; keys trim and lowercase |
| `codex.command` | `codex app-server` | Non-empty shell command, preserved exactly |
| `codex.approval_policy` | `never` | Pass-through Codex value |
| `codex.thread_sandbox` | `workspace-write` | Pass-through Codex value |
| `codex.turn_sandbox_policy` | generated workspace policy | Pass-through Codex object when supplied |
| `codex.turn_timeout_ms` | `3600000` | Positive silence timeout |
| `codex.read_timeout_ms` | `5000` | Positive request timeout |
| `codex.stall_timeout_ms` | `300000` | Zero or less disables stall detection |

The generated turn sandbox uses the issue workspace as its only writable root
and disables network access.

## Prompt values

The template engine is Liquid-compatible and strict. Unknown variables and
unknown filters fail the affected attempt. The available globals are:

- `attempt`: null on the first attempt; a positive retry or continuation number
- `issue.id`
- `issue.native_ref`
- `issue.identifier`
- `issue.title`
- `issue.description`
- `issue.priority`
- `issue.state`
- `issue.branch_name`
- `issue.url`
- `issue.assignee_id`
- `issue.labels`
- `issue.blocked_by`
- `issue.dispatchable`
- `issue.created_at`
- `issue.updated_at`

An empty prompt body uses a small built-in issue prompt. Workflow read and parse
errors never use that fallback.

## Optional HTTP extension

Set `server.port` to an integer from 0 through 65535, or pass `--port`. Port 0
requests an ephemeral port. The CLI value wins. The listener binds to
`127.0.0.1` and does not hot-rebind after a workflow reload.

The API uses snake-case JSON. It exposes current running rows, retry rows,
token totals, rate limits, per-issue details, workflow errors, and a best-effort
refresh trigger. Unknown issues return a JSON `issue_not_found` envelope.
Unsupported methods on defined routes return HTTP 405.
