# Architecture

## Process model

.symphony is one .NET 10 process. It has no runtime database. The tracker and
the workspace filesystem are the durable sources used after a restart.

The main components are:

1. `WorkflowLoader` selects and parses `WORKFLOW.md`.
2. `ServiceConfigParser` applies defaults, resolves allowed environment
   references, and validates the selected tracker profile.
3. `WorkflowRuntimeProvider` rereads and revalidates the workflow before each
   poll and retry operation. Invalid reloads keep the last good runtime.
4. `IIssueTrackerClient` provides provider-neutral state-list and opaque-ID
   refresh reads. The shipped implementation is Linear.
5. `WorkspaceManager` creates collision-resistant issue workspaces, runs
   lifecycle hooks, validates the agent cwd, and removes terminal workspaces.
6. `SymphonyOrchestrator` owns scheduling state and applies reconciliation,
   concurrency, retry, and cleanup rules.
7. `AgentWorkerRunner` prepares the workspace, renders the prompt, runs one
   live Codex session, and refreshes the issue after every turn.
8. `CodexAppServerClient` handles the version-targeted app-server protocol over
   standard input and standard output. Diagnostic standard error stays
   separate.
9. `StatusServerHostedService` is an optional, read-mostly view over atomic
   orchestrator snapshots.

## Single state authority

Only the orchestrator loop mutates claimed, running, retry, completed, and
known-issue state. Worker tasks send progress and completion commands through a
single-reader channel. HTTP handlers only read published immutable snapshots or
request a refresh through that channel.

## Poll and reconciliation flow

Each poll does this work in order:

1. detect stalled runs using the last known good runtime;
2. refresh all running issues by opaque ID;
3. stop missing, terminal, inactive, or newly unroutable runs;
4. reread and validate the workflow;
5. skip dispatch if the workflow reload is invalid;
6. fetch active candidates through the selected adapter;
7. sort and dispatch candidates while global and per-state slots are open;
8. publish an atomic status snapshot.

A terminal transition removes the workspace. An inactive or unroutable
transition stops the run without deleting the workspace.

## Worker flow

One worker attempt:

1. creates or reuses the issue workspace;
2. runs `after_create` only for a new directory;
3. runs `before_run`;
4. renders the strict Liquid-compatible prompt;
5. starts `bash -lc <codex.command>` in that workspace;
6. initializes one Codex thread and runs up to `agent.max_turns` turns;
7. refreshes the complete issue snapshot after every turn;
8. uses short continuation guidance for later turns on the same thread;
9. runs `after_run` on every exit after workspace creation.

A clean active exit schedules attempt 1 after one second. A failure schedules
10-second exponential backoff, capped by the configured maximum.

## Restart and recovery

Retry timers and live Codex sessions are not persisted. On restart, the service
first removes workspaces for terminal tracker issues, then polls active issues
and dispatches them again. Existing active workspaces are reused without a
destructive reset.

The optional HTTP listener does not hot-rebind. A changed `server.port` takes
effect after restart. Other valid workflow changes apply to future dispatch,
retry, hook, prompt, and Codex-launch decisions. Reconciliation uses the new
runtime from the next tick.
