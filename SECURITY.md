# Security

## Trust boundary

.symphony is intended for a trusted host and trusted workflow configuration.
It starts coding agents and executes scripts from `WORKFLOW.md`. Tracker text,
repository content, and agent output can still be untrusted inputs.

Workspace containment is a baseline control. It is not a full sandbox. Use a
dedicated operating-system account, restrict workspace-root permissions, and
add a container or virtual-machine boundary when the data or repository needs
strong isolation.

## Default Codex policy

The built-in defaults are:

- approval policy: `never`
- thread sandbox: `workspace-write`
- turn sandbox: `workspaceWrite`
- writable root: only the issue workspace
- turn network access: disabled

The client declines command and file-change approval requests that still reach
it. It returns empty answers to user-input requests so a run cannot wait for an
operator forever. It returns a structured failure for an unsupported dynamic
tool call and continues the session.

These settings are pass-through Codex values. A workflow can replace them and
can reduce safety. Review every workflow change before deployment.

## Tracker secrets

Use `$VAR_NAME` references or the documented adapter fallback. Do not put a
literal API key in a repository-owned workflow.

The Linear adapter declares `LINEAR_API_KEY` and any explicitly referenced
secret environment name. The launcher removes those names from both the path
resolver and the coding-agent child environment. It does not put the tracker
credential in prompt context or `native_ref`.

This control does not remove secrets from files, shell profiles, credential
helpers, or environment variables that an adapter did not declare. Use a
minimal host account and a minimal environment.

## Hooks

Hooks are fully trusted host-side scripts. On Windows they run with
`pwsh -NoLogo -NoProfile -Command`. On other systems they run with
`/bin/sh -lc`. Their working directory is the issue workspace.

All hooks have a required timeout. Captured output is limited to 64 Ki
characters per stream while all output is drained. `after_create` and
`before_run` failures stop the attempt.
`after_run` and `before_remove` failures are logged and ignored, as required by
the service lifecycle.

## Filesystem controls

- Workspace keys contain only `A-Z`, `a-z`, `0-9`, `.`, `_`, and `-`.
- An identifier changed by sanitization gets a stable 64-bit hash suffix.
- Every workspace path is normalized and checked to be below the configured
  root.
- The agent working directory must equal the issue workspace.
- Terminal cleanup deletes only the deterministic workspace or the exact,
  root-contained workspace that the active run reported.

## Status server

The optional HTTP server binds only to `127.0.0.1`. It has no authentication.
Do not expose it through a public proxy or port forward without adding an
external authentication and transport-security layer.

## Reporting a vulnerability

Use a private GitHub security advisory for this repository when that feature is
available. Do not include live credentials, private repository content, or
sensitive tracker data in a public issue.
