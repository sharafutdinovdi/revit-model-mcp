---
description: "Model MCP requirements, release MSI installation, client configuration, managed deployment, and uninstall instructions."
---

# Requirements and installation

## Install in five minutes

Use this path on Windows 10 or 11 with Revit 2022-2027 and an installed local MCP client.

1. Close Revit and download `RevitModelMcp-<version>-SingleUser.msi` from the [latest release](https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest).
2. Run the MSI and finish installation.
   It installs the Revit add-in and its own server; no Python, uv or .NET SDK is needed.
   The SingleUser installer needs no administrator rights.
3. Start Revit, choose **Always Load** for Model MCP, and open a model.
4. Click **Model MCP > Model MCP > Connect AI app**, then **Connect** for your app.
   For Claude Code, **Connect** registers the server in one click; **Copy command** is the manual alternative.
   Fully restart the app.
5. Ask: **Call `revit_ping`, then tell me which model is open.**
   Allow the read tool calls when your app requests permission.
   A successful ping confirms access to Revit; the model response confirms access to the open project.
   **Configured** alone is not evidence of a live connection.

Connect writes local configuration for Claude Desktop, Cursor, VS Code, Codex and OpenCode.
It does not provide a separate ChatGPT Desktop integration.
Configuration support is not a recorded live test; see [tested clients](tested-clients.md).
If an app shows **Not installed**, start it once to create its profile, then reopen Connect.
See [Connect an AI app](#connect-an-ai-app) for configuration states.

!!! note "Windows and Revit trust prompts"

    Release files are not code-signed.
    Windows may show an unknown-publisher or reputation warning when the MSI runs.
    It means Windows cannot verify the publisher through a code-signing certificate.
    Continue only for the installer downloaded from the official release.
    Revit's separate load prompt permits the unsigned add-in to run inside Revit.
    Choose **Always Load** only after checking that it identifies Model MCP and the expected installation path.
    See [code signing](code-signing.md).

??? info "Optional: verify the download"

    Download `SHA256SUMS.txt` from the same release as the MSI.
    Compare the MSI's SHA256 hash with its entry in that file.
    [Download verification](security.md#verify-downloads) includes commands and optional GitHub provenance verification.

## Other installation routes

The MSI path above includes both components.
The archive and MCPB alternatives below require separate server setup.
For installation by Claude Code, Codex, or Cursor, follow [Install with an AI agent](agent-install.md).
For an all-users installation, use the [MultiUser MSI](#install-from-the-msi-or-winget).
For a client on macOS or Linux, use a [remote Windows workstation](transport.md).

## Requirements

| Part | Requirement |
| --- | --- |
| Revit | Revit 2022, 2023, 2024, 2025, 2026 or 2027 on Windows 10 or 11. |
| Add-in | Installed on the Windows machine where Revit runs. No administrator rights are needed for the per-user installation. |
| Server runtime | The MSI installers carry a self-contained server (`revit-model-mcp.exe`, with its own Python): no Python and no uv are needed. The add-in bundle and the Claude Desktop `.mcpb` start the server through [uv](https://docs.astral.sh/uv/getting-started/installation/) (Python 3.11 or newer; uv downloads the server package and, if needed, a matching Python). |
| MCP client | An MCP client such as Claude Desktop or Claude Code. It can run on the same Windows machine, or on macOS or Linux with a [remote workstation](transport.md). |
| Network | Local use needs no open ports. Update checks and the first server download need internet access; see the [privacy policy](privacy.md). |

The add-in changes nothing in a model on its own. The MCP client asks for data or actions through the server. Actions are enabled by default and every one is a named undo entry. Switch to read-only mode if you only want to inspect models; see [actions](actions.md).

## Downloads

Download the installers, add-in archives, bundles and the Claude Desktop bundle from the [releases page](https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest).
The server package is on [PyPI](https://pypi.org/project/revit-model-mcp/).

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).
Signing starts with the first release after the project's application is approved; until then, releases are unsigned. See the [code signing policy](code-signing.md).

## Install the add-in bundle

For a per-year ZIP archive, extract `revit-model-mcp-addin-<version>-R<yy>.zip` into `%APPDATA%\Autodesk\Revit\Addins\<year>\` with Revit closed (`R26` for Revit 2026).
Keep the included `RevitModelMcp.addin` manifest beside its `RevitModelMcp` folder.
Then start Revit, accept the load prompt, and follow steps 5-7 below for server setup.

1. Get the add-in package from your BIM manager or IT team, or build it from the repository. It is an Autodesk `.bundle` folder with a `PackageContents.xml` file.
2. Close Revit and copy the folder to `%APPDATA%\Autodesk\ApplicationPlugins` (current user) or `%ProgramData%\Autodesk\ApplicationPlugins` (all users).
3. Start Revit and open a model. The first time, Revit asks whether to load the add-in. Choose **Always Load** after you check the publisher and path. Release builds are not code-signed yet; see [code signing](code-signing.md).
4. Find the **Model MCP** panel on the **Model MCP** tab. Its **Activity** button opens the activity pane, which lists every request and action, and its **Connect AI app** button registers the server in your AI apps (see [Connect an AI app](#connect-an-ai-app)). Installed tool packs appear on the same tab, right next to the **Model MCP** panel.

5. Install uv on the machine with your MCP client, following the [uv installation guide](https://docs.astral.sh/uv/getting-started/installation/).
6. Register the server in your MCP client.

   For Claude Code on the same Windows machine:

   ```sh
   claude mcp add revit-model-mcp -e REVIT_MCP_HOST=local -e REVIT_MCP_REDACT_PATHS=1 -- uvx revit-model-mcp
   ```

   For Claude Desktop, add this to its MCP configuration file, or use the `.mcpb` bundle from the [latest release](https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest):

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

7. Restart the client. With a model open in Revit, ask it to call `revit_ping`. A reply with `success: true` means both parts are connected.

### The Model MCP ribbon tab

Since 3.0.0 the product has a single **Model MCP** tab.
Tool packs you show on the ribbon sit right next to the **Model MCP** panel, and there is no separate **My tools** tab.
Manage packs in the [My tools window](my-tools.md#the-my-tools-window-in-30).

![Model MCP ribbon tab in Revit 2026 with the Model MCP panel and installed packs](assets/v3/ribbon-packs.png)

The **Model MCP** tab contains the **Model MCP** panel.
Command buttons provide contextual help through F1.
The Read-only toggle has an expanded tooltip with its lock scope and policy rules.

- **Model MCP** opens the product menu.
- **About** shows the product version, Revit year, update channel, and project links.
- **Check for updates** runs the configured update check and reports results in Activity; it appears only on the GitHub release channel and respects update policy.
- **Settings** opens `%LOCALAPPDATA%\RevitModelMcp` in Explorer for local settings and policy files.
- **Connect AI app** registers the server in the AI apps on this computer; see [Connect an AI app](#connect-an-ai-app).
- **Activity** shows or hides the activity pane.
- **Read-only** toggles one workstation lock for all running Revit versions under the current Windows user.
  While locked, Model MCP reads models and refuses actions.
  The button shows the lock state and becomes disabled when workstation policy enforces read-only mode.
  `revit_set_read_only` controls the same lock; turning it off from chat requires explicit confirmation.
  Ribbon and chat controls cannot override machine policy.
- **Help** opens the installation documentation.
- **Report issue** opens the GitHub issue chooser.
- **Support developer** opens the project's Ko-fi page.

Document tabs show a 3 px blue border while Model MCP works in that document.
Actions activate it immediately. Reads activate it after 1 second.
The indicator stays visible for at least 1.5 seconds and ends 1 second after the last job,
whichever is later. Its tooltip shows the client, action or `reading`, and available step counters.
Other documents keep their tab appearance. Existing tab colors are restored when work ends;
changes made by another add-in while the indicator is active are preserved.

Set `"tabActivityHighlight": false` in `%LOCALAPPDATA%\RevitModelMcp\settings.json`
to disable the indicator. The default is `true`. Restart Revit after changing it.
The border uses `#1F4E79` in light theme and `#7FB2E5` in dark theme.
It appears and disappears instantly; there are no animations, including with reduced motion enabled.

### Connect an AI app

**Connect AI app** has one **Connect** button per detected app.
**Connect** registers the local server with `REVIT_MCP_HOST=local` and `REVIT_MCP_REDACT_PATHS=1` in an app you explicitly choose.
When the MSI installed the bundled server, the entry starts that executable directly (`%LocalAppData%\Programs\Model MCP\server\revit-model-mcp.exe` for the single-user MSI, `%ProgramFiles%\Model MCP\server\revit-model-mcp.exe` for the multi-user MSI) and nothing else needs to be installed.
Without it (add-in bundle or ZIP installs) the entry is `uvx revit-model-mcp`, and uv must be on the PATH.
The dialog shows which one it will write.
It does not install the apps or change their configuration until you choose **Connect**, **Update** or **Remove**.

**Check connection** reads the local channel state and detected app configurations without changing them, then starts the bundled server briefly to verify its version and MCP tools.
Each line starts with **ok**, **not connected**, **warning** or **problem** and gives advice; the startup check stops after about 20 seconds and closes its process.
**not connected** means the app is installed but has no `revit-model-mcp` entry; it is not an error.
The `uvx` version cannot be checked offline.
The modal window cannot serve Revit API requests: close it and ask your AI app to call `revit_ping` for the full connection check.

![Connect AI app window with Connect and Check connection results](assets/gallery/connect-check.png)

The full-UI SingleUser MSI offers a final **Connect AI apps** window without opening Revit, with the same **Connect** choices.
All boxes start unchecked; only selected apps receive an entry, through the same backup and atomic-write code as the Revit dialog.
Claude Code is offered only when `claude.exe` is on PATH; registration uses the shared command with `--scope user`, has a 30-second timeout, and reports failure in the window.
Silent installs (`/qn`, WinGet and updater auto mode), upgrades, repairs and uninstalls never open this window or change client settings.
MultiUser installs skip this step entirely to avoid writing an administrator's profile; each user connects later from Revit.
Restart connected apps, open a model in Revit, and ask the app to call `revit_ping` and describe the open model; registration alone does not prove connectivity.

![Connect AI apps window at the end of the installer, with no app selected](assets/gallery/installer-connect.png)

| App | Configuration file |
|---|---|
| Claude Desktop | `%APPDATA%\Claude\claude_desktop_config.json` |
| Claude Desktop (Microsoft Store) | `%LOCALAPPDATA%\Packages\Claude_*\LocalCache\Roaming\Claude\claude_desktop_config.json` |
| Cursor | `%USERPROFILE%\.cursor\mcp.json` |
| Visual Studio Code | `%APPDATA%\Code\User\mcp.json` |
| Codex | `%USERPROFILE%\.codex\config.toml` (or `%CODEX_HOME%\config.toml` when `CODEX_HOME` is set) |
| OpenCode | `%USERPROFILE%\.config\opencode\opencode.json` (or `opencode.jsonc` when only that file exists) |

Each app shows one state:

- **Not installed**: the app's folder does not exist. Nothing can be changed.
- **Not configured**: the app is there and has no `revit-model-mcp` entry. **Connect** creates it.
- **Configured**: the entry exists and starts the server the dialog would write (same command and arguments; the environment is not compared). **Remove** deletes it. **Connect** never overwrites an existing entry.
- **Configured (custom command)**: the entry exists but starts another command, for example `uvx revit-model-mcp==0.6.0` while the bundled executable is installed. **Update** replaces only that entry with the one the dialog would write and keeps the environment variables you added to it, after a backup; **Remove** deletes it. Nothing is changed until you press a button.
- **Network folder, not checked**: `CODEX_HOME` points to a network folder. The window contacts it only when you press **Check** or **Check connection**. The installer window does not list Codex in this case.
- **Config unreadable**: the file cannot be read or is not valid JSON or TOML, or the entry uses a layout the add-in does not edit (for example an inline TOML table). The file is left untouched; fix it by hand.

Connect, Update and Remove change only the `revit-model-mcp` entry. Other servers, comments, unknown keys and indentation stay as they were. Before every change the add-in copies the old file next to it as `<file>.<yyyyMMdd-HHmmss>.bak`, then replaces the file in one step. Restart the app to load the change.

The **Claude Code** row has a **Connect** button that registers the server in one click, and a **Copy command** button for pasting the command into a terminal yourself.
It shows **Not installed** when `claude.exe` is not in a local PATH folder (network folders are skipped), **Installed** when it is, and **Connected** after **Connect** succeeds in this window.
The window does not read the Claude Code settings, so an earlier registration shows as **Installed**; run `claude mcp list` to see it.
With an MSI installation, this command uses the bundled executable, not uvx.
For a remote workstation, a managed install pinned to a release, or settings the dialog does not write, edit the configuration by hand as described above.

### Managed installs

Managed installs do not check for updates. If your organization delivers add-in updates itself, use `revit-model-mcp-<version>-managed.bundle.zip` from the [latest release](https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest). It is the same bundle, built with `ManagedInstall=true`; see [automatic updates](updates.md#channels). You can also build it yourself with that property.

The bundle does not contain the server. Pin the server launcher to the exact release version and turn off its daily check for a newer package on PyPI:

```sh
claude mcp add revit-model-mcp -e REVIT_MCP_HOST=local -e REVIT_MCP_NO_UPDATE_CHECK=1 -- uvx revit-model-mcp==<version>
```

In a JSON configuration, use `"args": ["revit-model-mcp==<version>"]` and set `REVIT_MCP_NO_UPDATE_CHECK` to `1` in `env`. A `README.txt` in the bundle repeats these commands for its version. With both settings, neither part makes an update request.

### Autodesk App Store build

The store build is the same add-in with the update channel `store`, packaged with a bundled server executable (`revit-model-mcp.exe`), so no Python or uv is needed. It is free, and the releases carry `RevitModelMcp-<version>-SingleUser-store.msi` and `revit-model-mcp-<version>-store.bundle.zip` next to the other assets. Differences from the regular build:

- No updater and no update check; updates arrive through the Autodesk App Manager. See [the store channel](updates.md#the-store-channel).
- The server and the add-in make no automatic update or telemetry requests. User-opened help links, configured workstation transports, and administrator-enabled C# can use the network.
- In the store channel, only an administrator can enable C# execution with the ExecuteCode machine policy set to confirm. The user executeCode value in settings.json is ignored. revit_ping reports executeCodeSource as policy or store-default. GitHub builds keep their existing behavior. See the [policy reference](admin/policy-reference.md#enable-code-in-the-store-channel).
- The releases are not code-signed yet; see [code signing](code-signing.md).

## Install from the MSI or WinGet

The installers published on the [releases page](https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest) install the same add-in with their own update path.
`RevitModelMcp-<version>-SingleUser.msi` installs for the current user, and `RevitModelMcp-<version>-MultiUser.msi` installs for all users.
The two installers are alternatives: install only one.
Each refuses to install while the other is present, so uninstall the other first (**Apps > Installed apps**), then install.
Upgrade within the same scope works in place.
A MultiUser upgrade removes the HTTP URL reservation that the installer made, so pass `HTTP_ENABLED=1` and `HTTP_URL_PREFIX` again on every upgrade, unless you manage the reservation yourself; see the [command](admin/deployment.md#silent-install).

Machines that had both 0.9.0 installer scopes need leftover cleanup with Revit and the MCP server closed:

1. Uninstall both the per-user and per-machine entries in **Apps > Installed apps**.
2. Remove leftover `RevitModelMcp*` files and folders from `%APPDATA%\Autodesk\Revit\Addins\<year>\` and `%ProgramData%\Autodesk\Revit\Addins\<year>\` for each installed Revit year.
3. Remove the leftover bundled server folders `%LOCALAPPDATA%\Programs\Model MCP\server` and `%ProgramFiles%\Model MCP\server`.
4. Install one scope. Local settings and other retained data follow the [privacy cleanup instructions](privacy.md#data-retention).

Run the installer with Revit closed, then start Revit and open a model.
The installer replaces the add-in files and the `RevitModelMcp.addin` manifest it ships, even when an older developer build left a higher file version or a manifest with absolute paths. It leaves other add-ins in the same folder alone.
The SingleUser MSI checks for updates and notifies by default.
Automatic installation is opt-in; MultiUser updates require an administrator.
See [updates](updates.md) for behavior and settings.
From a clone, `.\install.ps1 -Source Release` installs the release MSI; it is not required for the quick path.
WinGet publication is pending; generated manifests do not establish catalog availability.
Use the release MSI until the [submission](https://github.com/microsoft/winget-pkgs/pull/469197) is accepted.

Then use [Connect an AI app](#connect-an-ai-app) to register the bundled server.
Do not install uv or the MCPB bundle for this MSI route.

## Claude Desktop bundle

Install [uv](https://docs.astral.sh/uv/getting-started/installation/) on the client's PATH, download `revit-model-mcp-<version>.mcpb` from the [latest release](https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest), and open it in Claude Desktop.
The bundle starts from the local uv cache. The server checks for a newer stable release in the background once per day.
The next client start uses the refreshed version. Set `REVIT_MCP_NO_UPDATE_CHECK=1` to opt out.
The settings form configures the workstation host, path redaction and the HTTP bearer token without editing JSON.
Use `local` on the Windows Revit workstation, or configure a [remote workstation](transport.md) for macOS and Linux clients.
Path redaction starts enabled and actions start enabled.
The bundle has no read-only checkbox; use the **Read-only** switch on the Revit ribbon to refuse actions.
The Windows workstation still needs the add-in.
See the [bundle guide](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/bundle/README.md) for build details and prerequisites.
Release assets include GitHub build provenance attestations; see optional [download verification](security.md#verify-downloads).

## Uninstall

Close Revit, then remove the add-in from **Apps > Installed apps** (or delete the bundle folder). Remove the server by deleting its entry from your MCP client. Settings and logs remain until you delete them; the [privacy policy](privacy.md#data-retention) lists the folders.

### Removing local data

Model MCP keeps activity logs, settings and the HTTP access key, saved tools and packs, and audit history in `%LOCALAPPDATA%\RevitModelMcp` and `%LOCALAPPDATA%\revit-model-mcp`. Remove them in either way:

- Open **About** in the Model MCP ribbon tab, choose **Delete local data...** and confirm. While Revit stays open, Model MCP recreates a few active lock, key and instance files until Revit closes, so this does not leave the folders empty.
- Close Revit and run `revit-model-mcp clear-data --yes`. This removes both folders completely. Add `--dry-run` to preview or `--json` for machine-readable output. If some files are still in use, close Revit and run the command again.

If read-only mode is on, turn it off first: cleanup refuses to delete anything while the workstation lock is active.

## Get help

Report problems in [GitHub issues](https://github.com/sharafutdinovdi/revit-model-mcp/issues/new/choose) and ask usage questions in [Discussions](https://github.com/sharafutdinovdi/revit-model-mcp/discussions). Remove model names and paths from logs and screenshots first.
