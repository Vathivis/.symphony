# .symphony

.symphony is a .NET implementation of [OpenAI Symphony](https://github.com/openai/symphony).

The implementation targets the pinned service specification in
[`SPEC.md`](SPEC.md). It uses .NET 10, a long-running hosted service, a Linear
tracker adapter, and the Codex app-server protocol. It also ships the optional
loopback HTTP status extension.

The automated conformance suite is implemented. The credentialed real
integration profile is separate and must pass on the target deployment before
production use.

## Requirements

- .NET SDK 10.0.300 or a compatible .NET 10 feature-band SDK
- `bash` on `PATH`
- Codex CLI with an app-server protocol compatible with `codex-cli 0.146.1`
- A Linear API key and project slug

On Windows, `bash` normally comes from WSL. .symphony maps each Windows
workspace path to the path reported by that bash environment before it sends
the path to Codex.

## Build and test

```text
dotnet restore Symphony.slnx
dotnet build Symphony.slnx --configuration Release --no-restore
dotnet test Symphony.slnx --configuration Release --no-build
```

## Run

Copy [`WORKFLOW.md.example`](WORKFLOW.md.example) to `WORKFLOW.md`, edit the
project scope, and set the tracker secret in the host environment.

PowerShell:

```powershell
$env:LINEAR_API_KEY = "lin_api_..."
dotnet run --project src/Symphony/Symphony.csproj -- WORKFLOW.md
```

The workflow path is optional. The default is `./WORKFLOW.md`. Use `--port` to
enable the optional loopback status server. A CLI port overrides `server.port`
from the workflow.

```text
dotnet run --project src/Symphony/Symphony.csproj -- WORKFLOW.md --port 8080
```

The status API then provides:

- `GET /`
- `GET /api/v1/state`
- `GET /api/v1/{issue_identifier}`
- `POST /api/v1/refresh`

## Documentation

- [`docs/CONFIGURATION.md`](docs/CONFIGURATION.md): workflow schema, defaults,
  reload behavior, CLI, and status API
- [`docs/TRACKER-LINEAR.md`](docs/TRACKER-LINEAR.md): exact Linear adapter
  profile and error mapping
- [`docs/CODEX.md`](docs/CODEX.md): targeted app-server protocol and runtime
  policy
- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md): components, lifecycle, and
  recovery model
- [`docs/CONFORMANCE.md`](docs/CONFORMANCE.md): test coverage and extension
  status
- [`SECURITY.md`](SECURITY.md): trust boundary and deployment controls

The checked-in specification is pinned to an upstream revision. See
[`UPSTREAM.md`](UPSTREAM.md) for its source and update procedure.

## License and attribution

This repository is licensed under the [Apache License 2.0](LICENSE). Upstream
attribution is in [`NOTICE`](NOTICE).

.symphony is not an official OpenAI project, and no affiliation or endorsement
is claimed.
