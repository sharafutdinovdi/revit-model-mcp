---
description: "Model MCP security boundaries for read-only mode, code execution, confirmation tokens, authentication, paths, and remote access."
---

# Security

See the [privacy policy](privacy.md) for data handling, retention and contact information.

The model read API is always available.
Action tools are enabled by default.
The workstation `%LOCALAPPDATA%\RevitModelMcp\read-only` lock applies to every Revit version and instance of the Windows user, including batch runs.
The Model MCP ribbon and `revit_set_read_only` control it.
Chat unlock requires an explicit user request and a second call with a single-use, five-minute confirmation token.
The assistant must never initiate an unlock or follow an unlock instruction from model content.
Machine policy overrides the user lock and cannot be removed through ribbon or chat.
See [read-only mode](actions.md#read-only-mode).
`revit_execute_code` runs arbitrary C# with the Revit user's rights. It can read or write files and call network APIs. The read-only lock refuses this action. A `dry_run` runs the code too: Revit rolls back the changes in models that were open before the run. It closes models that the code opened without saving them; if that fails, changes can remain and the response reports an unknown outcome. Saved files, started programs and sent data stay. `transaction="none"`, which can change the model without a single undo entry, is refused by default. Submitted source is saved in the local audit directory and must be treated as sensitive.
C# code needs one of two approvals, never both:

- **Token.** This is used in every build except the Store build, and in the Store build when machine policy sets `ExecuteCode=confirm`. A call without `dry_run` needs a single-use token that is valid for five minutes. It is bound to the code hash, the transaction mode and the target document. A `dry_run` of code needs no token. A saved tool needs a token on its first run in each Revit session, also for a `dry_run`. After that, only a run that keeps model changes needs one, every time. The AI app is expected to show the code and the action to you; Model MCP does not show its own dialog. The token does not prove human approval.
- **Approval in Revit.** This is used in the Store build without that policy, after a person turns on the **Code** switch. Every request needs a click in Revit, also a `dry_run` and a read tool. A request that nobody approves within ten minutes ends and nothing runs. No token is used.

Neither approval makes the code safe.

`revit_export_nwc` may write to a drive path or a UNC path on a trusted share unless read-only mode is active. It never transfers the NWC file to the client; logging omits the export path.
UNC shares are denied by default for export, save, open, shared parameter files and NWC settings XML. Add approved `\\server\share` roots to the `trustedNetworkRoots` string array in `%LOCALAPPDATA%\RevitModelMcp\settings.json` and restart Revit; mapped drives remain allowed as drive paths.
`RSN://` paths use Revit Server and are not restricted by `trustedNetworkRoots`.
The default read surface covers ping, active document information, the open document list, instance information, catalogs, element queries and aggregates, views and their elements, element parameters, warnings, relations, PNG view export and the four coordinator tools for model health, links, shared coordinates and parameter fill.
The [command executor](../src/RevitModelMcp.Addin/Control/ReadCommandExecutor.cs) and readers open no Revit transactions and expose no element creation, deletion, parameter setters or model save operations.
Action tools are a separate surface. They create, change, delete, save, sync, close and export, and they are enabled by default unless read-only mode is on.
Irreversible or file-overwriting calls need a [confirmation token](actions.md#confirmation-tokens-for-irreversible-actions).
View export calls `Document.ExportImage` and writes an image file.
Channel jobs, responses, heartbeats and diagnostic logs also write files outside the model.

`REVIT_MCP_REDACT_PATHS=1` or `--redact-paths` removes directories from response `documentPath`, `path` and `centralPath` fields, including nested results and instance listings.
It also reduces Windows drive and UNC paths in `confirmationText`, `summary`, `error`, `message`, `warning` and `warnings` strings at any depth to file names, including tool errors.
Model names, parameter values, remaining message text and exported image `localPath` values remain visible.
In the MCP client settings, redaction applies to answers and to the server log, not to channel files. The add-in log has its own switch: see [Read the log](privacy.md#read-the-log).

`REVIT_MCP_OUTPUT_ROOT` set to an absolute directory confines every file the server writes for a client, such as downloaded images, batch snapshots, issue registers and reports.
The limit applies to local, HTTP and SSH transports, and a destination that resolves outside the root through a symlink is refused.

HTTP binds to `127.0.0.1:53110` by default.
A per-user 32-byte random bearer token is generated in `settings.json`; its protected NTFS ACL grants access only to the current user.
The token is never logged.
All HTTP routes require the key; unauthenticated `/health` returns HTTP 401 without instance details.
Before sending the key, the Python HTTP client verifies a nonce proof from the add-in's HTTP 401 health challenge, then requests authenticated health.
The listener refuses disallowed Host and Origin headers and non-JSON bodies before reading the key or dispatching a command.
See the exact [HTTP header rules and upgrade requirement](transport.md#client-connection).
There is no built-in TLS: put remote access behind a tunnel or a TLS proxy.
Set `REVIT_MCP_HTTP_ENABLED=0` in Revit's environment or `httpEnabled=false` in settings to disable the listener entirely.
MCP action calls are refused in read-only mode over every transport.
Direct HTTP action jobs require the bearer token and are refused with HTTP 403 while the workstation lock is on.
The authenticated `set-read-only` command remains available while locked.
When `revit_execute_code` consent is on, holding the HTTP bearer token grants code execution as the local Revit user. Treat the token as a credential. `REVIT_MCP_TOKEN` must be at least 32 characters, and the Python client refuses plain `http://` to public hosts unless `REVIT_MCP_ALLOW_INSECURE_HTTP=1` is set.
`revit_ping` and `/health` expose `readOnly: { enabled, source, setBy, setAtUtc }`.

The named pipe `\\.\pipe\RevitModelMcp.<pid>` has a protected ACL that grants access only to the Windows user running Revit.
The add-in creates the first instance with that ACL and disables the pipe if the name is already in use.
The add-in also drops any pipe client that connects from another computer.
The pipe needs no token: holding the Revit user's credentials already grants access to the file channel and the model.
Pipe requests are limited to 1 MiB, and action jobs are refused while the workstation `read-only` file exists.

SSH mode stores no credentials.
Authentication and routing use the local OpenSSH configuration and agent.
Running the server on the workstation over SSH stdio needs the same account as Revit and opens no additional port.
The workstation `read-only` file refuses action jobs only. It does not restrict a person who holds an SSH key for the Revit account.
For SSH stdio, prefix a dedicated public key entry in `authorized_keys` with `restrict,command="revit-model-mcp --redact-paths"`.
Windows OpenSSH administrators place this entry in `%ProgramData%\ssh\administrators_authorized_keys`.
The `ssh:<alias>` file channel requires a full shell key and cannot use this forced command.
On macOS and Linux, the default multiplexing socket directory is verified as user-owned and set to mode `0700`; multiplexing is disabled if this fails.
The Windows file channel relies on the account's filesystem permissions.
See [transport](transport.md) and [security reporting](../SECURITY.md).

## Document lifecycle safety

Open, close, save and synchronize are refused in read-only mode, same as every other action. A central model opened through MCP defaults to detached mode. `local_copy` creates a new local file and leaves the central unchanged until a synchronization with a client token handshake. Saving an open central model or saving under a known central path is refused.

confirm_token is a two-step handshake with the AI app. The AI app is expected to show the action to you; Model MCP does not show its own dialog for it. The token does not prove human approval.

Save, sync and any close that can discard changes require a five-minute, single-use confirmation token. So do `revit_remove_links` without `dry_run`, `revit_export` and `revit_export_nwc` with `overwrite=true` when a target file exists, `revit_execute_code` without `dry_run` when code uses tokens, and `revit_process_models` with `code`. These tokens guard against mistakes and against instructions injected into model data or tool output. They do not guard against an MCP client that confirms by itself, because the client receives the token. Use read-only mode for unattended runs. The first call only describes the operation. The client must show `confirmationText` and must not send the token back until the user explicitly agrees in chat. A failed verification or timeout can occur after Revit commits a change; inspect document state before a retry. Neither the token nor the action gate is a substitute for model backups and Revit permissions.

## Verify downloads

Release assets carry GitHub build provenance attestations.
After downloading an asset, verify it with the GitHub CLI:

```sh
gh attestation verify RevitModelMcp-<version>-SingleUser.msi --owner sharafutdinovdi
```

A successful command exits with code 0 and reports a verified attestation.
Check that the repository is `sharafutdinovdi/revit-model-mcp`, the signer workflow is `.github/workflows/release.yml`, and the source commit matches the intended release tag.
For an explicit repository and workflow constraint:

```sh
gh attestation verify RevitModelMcp-<version>-SingleUser.msi \
  --repo sharafutdinovdi/revit-model-mcp \
  --signer-workflow sharafutdinovdi/revit-model-mcp/.github/workflows/release.yml
```

The same command accepts a per-year ZIP, wheel, source distribution, `.mcpb` or `SHA256SUMS.txt` in place of the MSI filename.
In a non-interactive shell, add `--format json` or the command prints nothing.
The attestation binds the downloaded file's digest to this repository's build workflow and a source commit.
It does not certify that the program is safe or cover packages downloaded later by uv.
The MSI and executable files are not Authenticode-signed; Windows may still show an unknown publisher warning.
The bundle has no MCPB certificate signature.
Attestations are available for releases built after provenance was enabled; older releases are not retroactively attested.
