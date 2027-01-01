---
description: "Model MCP privacy policy: AI client data flow, update checks, local files, logs, redaction, retention, and removal."
---

# Privacy policy

Effective date: 30 October 2026.
Changes to this policy are recorded in the repository history.

## Summary

- Your model data stays on your machines. The project has no server that receives it.
- There is no analytics, telemetry, crash reporting or advertising code in the add-in or the Python server.
- Revit model data leaves the workstation only as responses to the MCP client you chose. That client may send it to an AI model service under its own policy.
- The Autodesk App Store build and its bundled server contain no update implementation or telemetry. User-requested workstation traffic still uses the configured transport. Other builds make update checks to `api.github.com` (add-in) and `pypi.org` (server), which you can switch off. They also read the online pack catalog when you or your AI app ask for it. These requests carry no model data.

## Data collection

Model MCP reads the model open in Revit on the configured workstation and returns the information requested by the MCP client.
Requested data can include model names, paths, element parameters, geometry, warnings and exported view images.
Actions change Revit data by default. The workstation read-only lock disables them: use the Read-only ribbon button or `revit_set_read_only`. The machine policy wins over the lock.
The product collects no accounts or usage statistics. The maintainer receives information that a person voluntarily includes in a support message.
Runtime network connections serve the configured Revit workstation through HTTP or SSH and any user-configured proxy or tunnel.

## Update checks

The add-in contacts `api.github.com` at most once every 24 hours after Revit starts to check the latest stable release.
The request is a plain HTTPS `GET` for the latest release of this repository, sent through the system proxy with the user agent `RevitModelMcp updater`.
It contains no model data, document names, user names or license information.
GitHub sees the network address of the request, as it does for any web request, and handles it under [its own privacy statement](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement).
The `REVIT_MCP_UPDATE_FEED` environment variable redirects the check to another HTTPS (or loopback HTTP) release feed, for example an internal mirror.
Per-user installs download the SingleUser MSI and its SHA256 checksum from the release assets when an update is available. Per-machine installs only show a notice.

The Autodesk App Store build (the `store` channel) never checks GitHub and ships without the updater. Its bundled server never contacts PyPI. Updates arrive through the Autodesk App Store. Managed builds (the `managed` channel) likewise make no update requests.
The **Connect AI app** window writes a local MCP client configuration entry on the workstation when you press **Connect**. For Claude Code it reads the `revit-model-mcp` entry in the local `.claude.json` and changes it only through the `claude` command. It makes no network request, skips network folders on `PATH` when it looks for Claude Code, and does not read `.claude.json` when `CLAUDE_CONFIG_DIR` is a network folder. **Get the app** opens the official download page in your browser. If `CODEX_HOME` points to a network folder, the window contacts that folder only after you press a button.

The Python server checks for a newer package once every 24 hours.
It looks up the package page on `pypi.org` and refreshes the cached package with `uvx`, which downloads from PyPI and its package hosting service.
These requests contain no model data.
The bundle launcher uses uvx to download the package and dependencies from PyPI and its package hosting service during installation or updates.
Prerelease bundles download the package wheel from GitHub Releases.

To turn the checks off:

| Check | How to disable |
| --- | --- |
| Add-in, one machine | Install the MSI with `UPDATEMODE=off` (or `UPDATECHECK=0`), or set `{"updateMode":"off"}` in `%ProgramData%\RevitModelMcp\settings.json` (all users) or `%LOCALAPPDATA%\RevitModelMcp\settings.json` (current user). |
| Add-in, environment | Set `REVIT_MCP_NO_UPDATE_CHECK=1` in the environment of the Revit process. |
| Add-in, managed install | A build made with the MSBuild property `ManagedInstall=true` never checks for updates. Use it when another system delivers add-in updates. |
| Server | Set `REVIT_MCP_NO_UPDATE_CHECK=1` in the MCP client's server settings. |

Any one of these is enough. Without them the default behavior stays on.
See [automatic updates](updates.md) for details.

## Online pack catalog

The **Get packs** tab and the `revit_catalog_packs` tool download the pack list from `raw.githubusercontent.com`.
A pack you choose to install is downloaded from the address in that list.
These are plain HTTPS requests without model data. They run only when you open the tab or when the AI app calls `revit_catalog_packs`, or `revit_install_pack` with `catalog_pack_id`.
GitHub sees the network address of the request.
The Autodesk App Store build does not include the online catalog. Install packs from a file there.

## AI client data flow

The add-in and the server do not send model data to the maintainer, to GitHub or to any AI provider.
The MCP client you choose (for example Claude Desktop or Claude Code) starts the server and receives its responses.
What that client does next is outside this project: it may pass the responses to a language model service in the cloud or to a local model, depending on its configuration.
Review the client's privacy policy and your project's confidentiality rules before you connect a client to a confidential model.
Use read-only mode and `REVIT_MCP_REDACT_PATHS=1` to reduce what a client can change or see.
Set `REVIT_MCP_OUTPUT_ROOT` to limit where the server writes files; see [Security](security.md).
No AI service is contacted by this project itself, and it ships no API key for one.

## Usage and storage

Responses are returned to the MCP client for the requested operation.
The local and SSH file channels write requests, responses and exported PNG files under `%LOCALAPPDATA%\RevitModelMcp` on the Windows workstation.
`REVIT_MCP_CHANNEL_DIR` overrides the channel directory.
Settings and the workstation `read-only` file remain in the default directory.
HTTP keeps completed job responses in memory until expiry; exported images also use the workstation channel directory.
Downloaded PNG files are written to the client path specified by `output_path`, or a new `revit-view-*` directory in the client's temporary directory.

`REVIT_MCP_REDACT_PATHS=1` removes directories from response `documentPath`, `path` and `centralPath` fields.
It also reduces Windows drive and UNC paths in `confirmationText`, `summary`, `error`, `message`, `warning` and `warnings` strings at any depth to file names.
The bundle enables this setting by default.
Document names, parameter values, remaining message text and exported image `localPath` values remain visible.
In the MCP client settings, redaction applies to answers and to the server log. The add-in log has its own switch: see [Read the log](#read-the-log).
Boolean settings also accept `true/false`, `yes/no` and `on/off`, without regard to case or surrounding whitespace; `1/0` remains the canonical form.

## Third-party sharing

The project does not send model data to its maintainer or an analytics service.
The selected MCP client receives the requested responses and may process or retain them under its own policy.
Claude Desktop is governed by [Anthropic's privacy policy](https://www.anthropic.com/legal/privacy).
Other MCP clients have their own privacy policies.
User-configured remote hosts, proxies and tunnels are part of the selected transport route.

## Data retention

The [transport contract](transport.md#result-retention) specifies that completed read results expire after ten minutes and action results after 24 hours. Action results are also stored as files in the instance `jobs` directory for the same 24 hours.
The add-in checks expiry once per minute and attempts to delete associated HTTP image artifacts.
In-memory results also disappear when the Revit process exits.
The file channel consumes the trigger during processing and attempts to remove response files and source PNG exports during retrieval.
Pending files and files left after interrupted operations or failed cleanup can remain on disk; there is no age-based expiry for these files.
Downloaded client PNG files have no project-managed expiry.

Add-in logs rotate at 10 MiB, and startup cleanup keeps the 14 most recently modified log files.
This is a file-count limit, not a retention period in days; an administrator can set days with the `LogRetentionDays` policy.
Logs can contain model names. They can contain paths unless path redaction is on in Revit.
Logs stay on the workstation. The project never uploads them; they leave the machine only if you attach them to a support request, so review and sanitize them first.
Python diagnostics go to the MCP client's logging stream; client retention is controlled by that client.

To remove project data, close Revit and the MCP server, uninstall the add-in and desktop extension, and remove both local data folders, `%LOCALAPPDATA%\RevitModelMcp` and `%LOCALAPPDATA%\revit-model-mcp`.
Closing Revit first and running `revit-model-mcp clear-data --yes` removes both completely; **Delete Model MCP data…** in the add-in About window cannot, because Model MCP recreates a few active lock, key and instance files while Revit is open.
Both ways also delete exported PDF, DWG and IFC files, images and reports saved in these folders, and the Revit files in `locals` (local copies of central models) and `new` (new models and families).
Synchronize or copy those Revit files first: changes that exist only there are lost. The confirmation shows how many there are.
Also remove any overridden channel directory, the log directories above and downloaded PNG files on the client.
Uninstalling alone leaves local settings intact.
Client conversations, client logs and package caches require separate deletion through the client or package manager.

## Read the log

The add-in writes one line for each event. The file is `RevitModelMcp-<date>.log` in the Windows Documents folder, under `RevitModelMcp\Logs`.
If that folder cannot be used, the file is in `%TEMP%\RevitModelMcp\Logs`. An administrator can set another folder with the `LogDir` policy.

A request that is done has two lines. The first says that it came, the second says how it ended:

```text
2026-12-24 14:03:07.215 +02:00 [INF] R26 pid 13472 | Request 9f31c2d47a5b received: query-elements from Claude over pipe.
2026-12-24 14:03:07.662 +02:00 [INF] R26 pid 13472 | Request 9f31c2d47a5b done: query-elements from Claude, model 'Tower A', 412 ms (waited 35 ms).
```

A request that failed gives the reason:

```text
2026-12-24 14:05:12.090 +02:00 [WRN] R26 pid 13472 | Request 41be07d9c3f2 failed: create-sheets from Claude, model 'Tower A', 88 ms (waited 12 ms). Reason: Title block 'A9' is not loaded.
```

A request that was refused did not start:

```text
2026-12-24 14:06:40.518 +02:00 [WRN] R26 pid 13472 | Request 7c20aa51e8d4 refused: delete from Claude over pipe. Reason: Read-only is on.
```

The parts of a line are the time, the level (`INF` information, `WRN` warning, `ERR` error, `DBG` debug), the Revit year, the process number of Revit and the text.
The request id here is short to fit the page. In the file it is longer. It is the same id that the AI app gets, so you can find all lines of one request.
Each time is in milliseconds. `waited` is the time in the queue before Revit started the work.

The log has no script text, no input values of saved tools and no access keys. A failed script shows only the type of its error.
A reason can name things in the model, for example a sheet or a family.

To hide folders in the add-in log, set `REVIT_MCP_REDACT_PATHS=1` in the Windows environment of Revit, or use the `RedactPaths` policy. File names stay visible.

To send a log to support:

1. Repeat the problem and note the time.
2. Open the file and copy the lines around that time. Lines with the same request id belong together.
3. Remove model names and other private text, then attach the lines to your report.

For more detail, set `REVIT_MCP_DEBUG_LOG=1` in the Windows environment, start Revit again and repeat the problem. The log then also has `DBG` lines with technical details of errors. Remove the variable after that.

The Python server writes its own lines to the MCP client. Look for them in the logs of that client.

## International processing

Model MCP has no publisher backend that transfers model data between countries.
The selected AI app, its provider, a remote workstation, and user-configured proxies or tunnels may process data in other countries under their own settings and agreements.
Support correspondence passes through the email or issue-hosting provider chosen for that request and may be processed internationally.

## Access and correction

A person can request access to or correction of personal information they supplied in support correspondence at the contact address below.
The request should identify the correspondence without including confidential model data.
The product maintains no publisher account or usage database.
Requests about an AI app or provider's records go to that provider.

## Contact

Privacy questions can be sent to [sharafutdinov.di.dev@outlook.com](mailto:sharafutdinov.di.dev@outlook.com).
Security-sensitive reports can use the [private GitHub security advisory form](https://github.com/sharafutdinovdi/revit-model-mcp/security/advisories/new).
