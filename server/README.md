# Model MCP server

Windows release installation: [Install with an AI agent](https://sharafutdinovdi.github.io/revit-model-mcp/agent-install/).

The Python package of Model MCP for Autodesk® Revit® exposes Revit tools over MCP stdio; actions run by default.
One workstation read-only lock refuses ordinary actions without hiding the action tools.
The Read-only ribbon button and `revit_set_read_only` control the lock.
Chat unlock requires explicit confirmation, and administrator policy remains enforced.
The server requires Python 3.11 or later and the matching add-in loaded in Revit on Windows.

## Features in 2.0

2.0 adds [approved saved tools](https://sharafutdinovdi.github.io/revit-model-mcp/my-tools/), grouped C# transactions, [model audit packs and XLSX/HTML reports](https://sharafutdinovdi.github.io/revit-model-mcp/model-audit/), sheet inspection, Revit API lookup, and [progress notifications](https://sharafutdinovdi.github.io/revit-model-mcp/transport/#progress-notifications).
The add-in provides Activity, a shared read-only lock, and [confirmed channel permission repair](https://sharafutdinovdi.github.io/revit-model-mcp/transport/#channel-permissions).
See the [installation guide](https://sharafutdinovdi.github.io/revit-model-mcp/install/) for client setup and the [workflow guide](https://sharafutdinovdi.github.io/revit-model-mcp/prompts/) for daily QA, sheet set, and family authoring workflows.

## Upgrading from 1.x

`REVIT_MCP_READ_ONLY` is no longer used.
Remove it from client configuration and set the workstation lock with the Revit ribbon or `revit_set_read_only`.
The lock applies across clients and running Revit versions for the Windows user.
Chat unlock requires explicit confirmation, and administrator policy remains enforced.
See [read-only mode](https://sharafutdinovdi.github.io/revit-model-mcp/actions/#read-only-mode) and the [2.0.0 changelog](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/CHANGELOG.md#200-2026-11-03).

## Install and run

Run the published package with uv:

```sh
uvx revit-model-mcp
```

Register the local Windows server with Claude Code:

```sh
claude mcp add revit-model-mcp -e REVIT_MCP_HOST=local -- uvx revit-model-mcp
```

For a client on macOS or Linux:

```sh
claude mcp add revit-model-mcp -e REVIT_MCP_HOST=ssh:revit-host -e REVIT_MCP_REDACT_PATHS=1 -- uvx revit-model-mcp
```

Replace `revit-host` with an alias from the client's SSH configuration.
The Windows SSH session must use the same account as Revit or an explicitly shared channel directory.

Claude Desktop uses this entry in `claude_desktop_config.json` on Windows:

```json
{
  "mcpServers": {
    "revit-model-mcp": {
      "command": "uvx",
      "args": ["revit-model-mcp"],
      "env": {
        "REVIT_MCP_HOST": "local",
        "REVIT_MCP_REDACT_PATHS": "1"
      }
    }
  }
}
```

`uvx` must be available on the client's PATH; an absolute executable path is also supported.
A remote Desktop client uses `REVIT_MCP_HOST=ssh:revit-host`.

For development, run from the repository root:

```sh
uv run --directory server revit-model-mcp
claude mcp add revit-model-mcp -e REVIT_MCP_HOST=local -- uv run --directory /absolute/path/to/revit-model-mcp/server revit-model-mcp
```

mcp-name: io.github.sharafutdinovdi/revit-model-mcp

## Configuration

Set server variables in the MCP client's `env` block. Set add-in variables in the environment of the Revit process before it starts, and restart Revit after a change.
Boolean server variables accept `1`, `true`, `yes`, `on` and `0`, `false`, `no`, `off`; any other value is an error. Add-in variables that say `1` accept only `1`.

| Variable | Read by | Default | Behavior |
|---|---|---|---|
| `REVIT_MCP_HOST` | Server | `local` | Local PowerShell or pipe, `ssh:<alias>` or an `http://` / `https://` add-in endpoint. `--host` overrides it. |
| `REVIT_MCP_TOOLSETS` | Server | `all` | Comma-separated toolsets whose tools `tools/list` exposes: `all`, `core`, `read`, `actions`, `documents`, `views-sheets`, `family`, `links`, `cad-mep`, `export`, `batch`, `code`. `core` is included except for `preset:local` alone. `--toolsets` overrides it; an unknown name stops the server. It limits visibility, not permission: read-only mode and confirmation tokens still apply. See [Toolsets](https://sharafutdinovdi.github.io/revit-model-mcp/tools/#toolsets). |
| `REVIT_MCP_REDACT_PATHS` | Server and add-in | Off | `1` removes directories from response `documentPath`, `path` and `centralPath` fields and Windows paths in message fields. `--redact-paths` enables the same behavior in the server. When also set in Revit, the add-in separately redacts stored C# and Activity code summaries and suppresses exception details in logs. Existing files are not scrubbed. |
| `REVIT_MCP_TOKEN` | Server and add-in | Unset | HTTP bearer token. The server sends it; `--token` overrides it. In Revit it overrides the `token` in `settings.json`. |
| `REVIT_MCP_CHANNEL_DIR` | Server and add-in | `%LOCALAPPDATA%\RevitModelMcp` on Windows | Absolute Windows channel path. Set the same value in the server environment and in Revit's environment before starting Revit. In SSH mode this path belongs to the remote host. `settings.json` and the `read-only` file stay in the default directory. |
| `REVIT_MCP_SSH_MUX` | Server | Enabled | `0` disables OpenSSH connection multiplexing. Local mode ignores SSH settings. |
| `REVIT_MCP_SSH_OPTIONS` | Server | Unset | Extra SSH arguments, parsed with shell quoting and appended after built-in options, before the host. Example: `-o ServerAliveInterval=30 -p 2222`. |
| `REVIT_MCP_ACTIVATE_TASK` | Server | Unset | Optional existing Windows scheduled task. Runs once after 60 seconds if the trigger remains pending. The task must activate the interactive Revit window. No task is created by the server. |
| `REVIT_MCP_PICKUP_TIMEOUT_SECONDS` | Server | `300` | Seconds to wait for the add-in to pick up a file-channel job. Accepts positive integers; invalid values raise a channel error on first use. HTTP ignores this timeout. |
| `REVIT_MCP_TOOL_BUDGET_S` | Server | `40` | Seconds the first response of a long action waits before it returns `status:"running"`. Accepts 10 through 200. |
| `REVIT_MCP_NO_UPDATE_CHECK` | Server | Off | `1` disables the background package refresh and the PyPI version lookup. |
| `REVIT_MCP_HTTP_ENABLED` | Add-in | `httpEnabled` from `settings.json` | `0` or `1` turns the HTTP listener off or on. Other values disable HTTP. |
| `REVIT_MCP_HTTP_BIND` | Add-in | `httpBind` from `settings.json` | IPv4 interface address for the listener. |
| `REVIT_MCP_HTTP_PORT` | Add-in | `httpPort` from `settings.json` | Listener port, 1-65535. Give each HTTP-enabled Revit process its own port. |
| `REVIT_MCP_UPDATE_FEED` | Add-in | GitHub API | Release feed base URL for update checks. Must be HTTPS, or HTTP on loopback. |
| `REVIT_MCP_REVIT_EXE_<year>` | Add-in | `Program Files\Autodesk\Revit <year>\Revit.exe` | Path to `Revit.exe` for the batch collector, for each year from 2022 to 2027. |
| `REVIT_MCP_RSN_REST_BASE` | Add-in (batch supervisor) | Unset | `AdminRESTService.svc/` URL of the Revit Server host. Required to read RSN model metadata before a batch run. |

The add-in also reads `REVIT_MCP_BATCH_WORKER`; the batch supervisor sets it on worker processes, so do not set it yourself.
See the [settings reference](https://sharafutdinovdi.github.io/revit-model-mcp/transport/#settings-reference) for the `settings.json` keys.

`revit_family_audit` is a read tool. It inspects an open family when `families` is omitted, or exact family names / `["*"]` in a project. `revit_edit_families` applies ordered shared-parameter, removal, purge and shared-flag operations. Project edits use one family load per family and one undo entry; `dry_run=true` rolls back. The edit tool is refused in read-only mode. Family audit defaults to a 600-second response budget; family edits default to 1800 seconds.

SSH mode passes `ControlMaster=auto`, `ControlPath=<dir>/mux-%C` and `ControlPersist=600` on every invocation.
The socket directory is `$XDG_RUNTIME_DIR` when nonempty, otherwise `/tmp/revit-model-mcp-<uid>/`.
The directory is created or restricted to mode `0700` on macOS and Linux.
Keep its absolute path short for Unix socket limits; `%C` hashes the connection identity.
The master connection remains available for 600 seconds after its last client disconnects.
Extra options follow OpenSSH's first-value-wins behavior.
To supply a custom multiplexing path or lifetime, set `REVIT_MCP_SSH_MUX=0` and provide all three `Control*` options through `REVIT_MCP_SSH_OPTIONS`.
Clients whose OpenSSH lacks multiplexing support, such as native Windows OpenSSH, use `REVIT_MCP_SSH_MUX=0`.

`uv run --directory server revit-model-mcp --help` prints the environment host mode, Windows channel directory and path redaction flag without contacting Revit.

The server reads activation configuration at process startup.
A configured task may restore and focus the Revit window.
Without a task the server only polls for pickup.

## Responses and privacy

`confirm_token` is a two-step handshake with the AI app.
The app is expected to show the action for explicit approval; Model MCP does not show its own dialog.
The token does not prove human approval.
A timeout or failed verification can follow a committed change; inspect Revit before retrying.

Model paths occur in responder metadata and instance listings.
Redaction covers `documentPath`, `path` and `centralPath` fields in MCP results, including RVT/CAD/image link paths from `revit_links_status`.
It also reduces Windows drive and UNC paths in `confirmationText`, `summary`, `error`, `message`, `warning` and `warnings` strings at any depth to file names, including tool errors.
It preserves exported image `localPath` values for clients that open the downloaded file.
Names, parameter values, and remaining message text stay visible.
Python redaction applies to outgoing responses and does not rewrite channel files.
With the variable also set in Revit, the add-in separately redacts stored C# and Activity code summaries and suppresses exception details in logs.
Existing files are not scrubbed.
Revit model data and errors can retain their original language.
Python tool descriptions and server-generated messages are English.

## Request behavior

For HTTP setup and remote access commands, see [transport](https://sharafutdinovdi.github.io/revit-model-mcp/transport/#http-configuration).
HTTP submits once and polls by job ID within `timeout_seconds`; pickup timeout applies only to file transports.
HTTP exports download PNG directly without remote PowerShell.
Each HTTP endpoint represents one Revit process.

The default file pickup timeout is 300 seconds.
The response timeout is 120 seconds after pickup.
`REVIT_MCP_PICKUP_TIMEOUT_SECONDS` configures file pickup for all tools.
Most tools accept `timeout_seconds` for the response timeout.
`revit_export_view` uses the defaults.
Supply `document` when multiple Revit instances run on the host.
Use a distinctive document title or file name.
Matching is case-insensitive and accepts substrings.
A pending job remains in the channel after pickup timeout and may execute later.
Use one MCP server process per channel directory.

See [transport](https://sharafutdinovdi.github.io/revit-model-mcp/transport/) for file handling and SSH behavior.

## Tests

From the repository root:

```sh
cd server
uv run --with pytest --with hypothesis --with lxml==6.1.3 pytest -q
```

The tests use mocked host operations and exercise MCP stdio without Revit.

See the [tool arguments](https://sharafutdinovdi.github.io/revit-model-mcp/tools/), [action arguments](https://sharafutdinovdi.github.io/revit-model-mcp/actions/) and [response contract](https://sharafutdinovdi.github.io/revit-model-mcp/feed-format/#command-responses).

## License

[MIT](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/LICENSE).
