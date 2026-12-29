---
description: "Model MCP administrator policy reference for machine-enforced restrictions and workstation settings."
---

# Policy reference

This page lists every setting that controls Model MCP, where it lives, and which one wins when two disagree.

Machine policy settings are listed first. Settings that a user can change are listed under [user settings](#user-settings-and-environment).

## Machine policy

A machine policy is set by an administrator and cannot be changed by a standard user. It is read by the add-in inside Revit. Two stores exist:

| Store | Location | Notes |
| --- | --- | --- |
| Registry | `HKLM\Software\Policies\RevitModelMcp` | Preferred. Works with Group Policy and Intune. |
| File | `%ProgramData%\RevitModelMcp\policy.json` | The MultiUser MSI creates the folder with the right access. See [the policy folder](#the-policy-folder). |

If both exist, the registry wins for every value it sets. Values not set in the registry are taken from the file.
The add-in rereads both stores about every ten seconds, so a change applies without restarting Revit. `TrustedNetworkRoots`, `RedactPaths` and `HttpEnabled` apply at the next Revit start.

| Value | Registry type | `policy.json` type | Meaning |
| --- | --- | --- | --- |
| `ReadOnly` | DWORD 0 or 1 | boolean | `1` refuses every action tool. Read tools are not affected. |
| `ToolDeny` | REG_MULTI_SZ | array of strings | Tool names that are refused. |
| `ToolAllow` | REG_MULTI_SZ | array of strings | Tool names that are allowed. Empty or absent means all tools. |
| `ExecuteCode` | REG_SZ `off` or `confirm` | string | `off` disables C# execution through MCP and the ribbon. `confirm` retains the administrator-authorized AI app handshake. Without a machine value, the Store distribution requires the Revit session switch and native consent. User settings are ignored. |
| `UpdateMode` | REG_SZ `off`, `notify` or `auto` | string | `off` makes no update request. `notify` only shows a notice. `auto` installs a per-user update. An unknown value makes the whole policy [unreadable](#unreadable-policy-fails-closed). See [automatic updates](../updates.md#modes). |
| `TrustedNetworkRoots` | REG_MULTI_SZ | array of strings | UNC roots (`\\server\share`) that export, save and open may use. A configured list replaces the per-user list, including an empty list. |
| `LogDir` | REG_SZ | string | Folder for the add-in log and `activity.log`. |
| `LogRetentionDays` | DWORD 1 to 3650 | number | Add-in log files older than this are deleted at start and on rotation. |
| `RedactPaths` | DWORD 0 or 1 | boolean | `1` redacts paths in add-in logs and audit files. |
| `HttpEnabled` | DWORD 0 or 1 | boolean | `0` switches the HTTP listener off. It wins over the settings file and over `REVIT_MCP_HTTP_ENABLED`, so the user cannot switch it on. |

### Unreadable policy fails closed

A policy that exists but cannot be trusted never means "no policy". If the add-in cannot read the registry key or `policy.json` (a read error, a file lock, a file that is empty or not valid JSON, a value of the wrong type, an unknown `ExecuteCode` or `UpdateMode` value, a number out of range, or a known name that appears twice), or if the file or its folder fails the [ownership check](#the-policy-folder), the whole policy turns into the fail-closed state:

- `ReadOnly=1`: every action tool is refused.
- `ExecuteCode=off`: `revit_execute_code`, saved tools through MCP and the ribbon, and code in `revit_process_models` are refused. `revit_compile_code` stays available because it never runs code.
- `UpdateMode=off`: no update request.
- `HttpEnabled=0`: the HTTP listener stays off, whatever the settings file or `REVIT_MCP_HTTP_ENABLED` say.

Refused calls return `Blocked by organization policy: the policy file could not be read.` with `errorCode: "policy_blocked"`. `revit_ping` stays available and its `policy` object contains `policyUnreadable: true`. The add-in log gets one warning that names the problem; it is logged again only when the problem changes. The state ends by itself, within about ten seconds, once the file or key is correct.

The last good policy is not kept. A stale copy can be looser than what the administrator wrote since, and an attacker who can force a read error would otherwise choose when the stale copy applies. A user who holds the file open can therefore only make the workstation read-only, not free.

Availability caveat: a standard user can force the fail-closed state by locking `policy.json` (opening it exclusively). That is intended: the failure mode is a read-only workstation, never a looser one.

Tolerated input: names are not case sensitive, so `readOnly` (the form `revit_ping` prints) and `ReadOnly` both work; a list setting accepts a single string instead of an array; a blank text value counts as not set. Everything else that is wrong fails closed instead of being skipped.

Unknown setting names are the exception: a newer `policy.json` can carry settings an older add-in does not know, and that must not block the machine. They are ignored, logged once as a warning, and listed in the `revit_ping` `policy` object as `ignoredKeys` (names only, comma-separated). A typo in a name therefore does not enforce anything: check `ignoredKeys` after you edit the policy. The Python server reads the same sources with the same rules and refuses fast with the same text.

### The policy folder

`%ProgramData%\RevitModelMcp` must be writable by Administrators and SYSTEM only. The add-in checks the folder and `policy.json` before it reads the file and treats the file as unreadable (fail-closed state) if either one:

- is a link (reparse point),
- is not owned by Administrators, SYSTEM or TrustedInstaller, or
- grants a write, append, delete, change-permissions or take-ownership right to anyone else.

The MultiUser MSI creates the folder as SYSTEM with a protected ACL: Administrators and SYSTEM full control, Users read and execute, no inheritance from `%ProgramData%`. It refuses (the install fails with a message in the log) a folder that already exists as a link or is owned by someone other than Administrators or SYSTEM; remove that folder and install again. An existing folder owned by an administrator gets its ACL reset. A folder you create by hand inherits write rights for Users from `%ProgramData%`, so protect it before you add `policy.json`:

```bat
icacls "%ProgramData%\RevitModelMcp" /inheritance:r /grant:r *S-1-5-32-544:(OI)(CI)F *S-1-5-18:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX
```

The Python server does not check the ACL. It is a fast-fail mirror; the add-in enforces every call.

Rules:

- Names are tool names such as `revit_delete` or command names such as `execute-code`. They are not case sensitive: `revit_delete`, `delete` and `Revit-Delete` mean the same tool. The full list is in the [tool manifest](../tool-manifest.md) and each tool is marked `read_only` or `modifying`. Two tools have a different command name, and both names work: `revit_run_actions` is the command `batch` and `revit_batch_start` is `batch-supervisor-start`.
- The server enforces `ToolDeny`, `ToolAllow` and read-only for the tools it handles itself: `revit_batch_start`, `revit_batch_status`, `revit_batch_cancel`, `revit_batch_fetch`, `revit_build_report`, `revit_issue_register`, `revit_list_instances`, `revit_api_versions` and `revit_cancel_job`. This needs the server to run on the workstation, where it can read the policy. Every other tool is also refused by the add-in.
- A tool in `ToolDeny` is refused even when it is in `ToolAllow`.
- When `ToolAllow` is not empty, every tool that is not listed is refused.
- `revit_ping` and `revit_jobs` are never blocked, so a client can always read the effective policy.
- `revit_tag_elements` and `revit_create_schedule` are modifying tools: `ReadOnly`, `ToolDeny` and `ToolAllow` apply to them like to every other action tool.
- A refusal is a normal tool result with `success: false`. Its message starts with `Blocked by organization policy:`. The server adds `errorCode: "policy_blocked"`, also for a `ReadOnly` policy, and the text is the same on the pipe, HTTP and SSH paths. `errorCode: "read_only"` with the text `read-only mode` stays for the workstation read-only lock. With `HttpEnabled=0` in the policy, `revit_ping` and `revit_list_instances` report the listener reason `HTTP is disabled by organization policy.` A blocked call is refused before the command runs, also inside `revit_batch` steps.
- Policy applies to the pipe, the file channel and the HTTP listener alike, because it is checked in the add-in.
- Read tools that are not denied keep working in read-only mode.

### Example: `policy.json`

```json
{
  "ReadOnly": false,
  "ToolDeny": ["revit_execute_code", "revit_delete", "revit_sync_document"],
  "ExecuteCode": "off",
  "UpdateMode": "notify",
  "TrustedNetworkRoots": ["\\\\fileserver\\bim"],
  "LogRetentionDays": 30,
  "RedactPaths": true,
  "HttpEnabled": false
}
```

### Example: registry import

```reg
Windows Registry Editor Version 5.00

[HKEY_LOCAL_MACHINE\Software\Policies\RevitModelMcp]
"ReadOnly"=dword:00000001
"ExecuteCode"="off"
"UpdateMode"="off"
"HttpEnabled"=dword:00000000
"ToolDeny"=hex(7):72,00,65,00,76,00,69,00,74,00,5f,00,64,00,65,00,6c,00,65,00,74,00,65,00,00,00,00,00
```

The MultiUser MSI properties `READONLY` and `EXECUTECODE` write the matching registry values only when you set them, and never touch a value that the installer did not write; see the [deployment guide](deployment.md#policy-properties-and-group-policy). `ToolDeny` and `ToolAllow` cannot be set through the MSI. The MSI property `UPDATEMODE` does not write the policy store: it writes `updateMode` to `settings.json`, below the machine policy `UpdateMode` in precedence.

### Reading the effective policy

`revit_ping` returns a `policy` object with the effective values. The pipe handshake behind `revit_list_instances` and the HTTP `/health` response carry the same object. Values are strings, lists are comma-separated, and network roots appear only as a count. The object contains no paths and no secrets.

### ADMX templates

`build/policy/RevitModelMcp.admx` and `build/policy/en-US/RevitModelMcp.adml` in the source repository define every value above. They are not installed by the MSI. Copy them to `%SystemRoot%\PolicyDefinitions` (or your central store); the policies appear under Computer Configuration, Administrative Templates, Model MCP for Revit. Without the templates, deploy the registry values with a Group Policy Registry preference item or an Intune custom OMA-URI setting that targets `HKLM\Software\Policies\RevitModelMcp`.

### Logging and Documents redirection

The add-in log is in `%USERPROFILE%\Documents\RevitModelMcp\Logs` and `activity.log` is in `%LOCALAPPDATA%\RevitModelMcp`. Documents is often redirected to OneDrive: set `LogDir` to a local folder if logs must not sync. `RedactPaths=1` removes model paths from responses, logs and the stored code files. [Read the log](../privacy.md#read-the-log) explains the lines.

## Precedence

For each setting, the first source that has a value wins.

1. Machine policy, registry first, then `policy.json`.
2. Add-in environment variable in the Revit process.
3. User settings file `%LOCALAPPDATA%\RevitModelMcp\settings.json`.
4. Built-in default.

Two exceptions keep the safer value:

- Read-only is on if the machine policy or the workstation read-only lock (ribbon button or `revit_set_read_only`) says so. No lower layer can turn policy read-only off.
- An update check is off if any layer turns it off (`UpdateMode=off`, `updateCheck: false`, `REVIT_MCP_NO_UPDATE_CHECK=1`). Per-machine installs and `dev` builds are capped at `notify`, and the `store` and `managed` channels never check. See [automatic updates](../updates.md#modes).

## User settings and environment

These exist without a machine policy. They are per user or per process, so a user can change them.

### Settings file

`%LOCALAPPDATA%\RevitModelMcp\settings.json` is created at the first Revit start, also when HTTP is off. A per-machine install can also write `%ProgramData%\RevitModelMcp\settings.json` for `updateCheck`; a false value there wins.

| Key | Default | Meaning |
| --- | --- | --- |
| `httpEnabled` | `false` | Start the HTTP listener. |
| `httpBind` | `127.0.0.1` | Address to bind. |
| `httpPort` | `53110` | Port to bind. |
| `token` | generated | 32-byte bearer token, created at first run. |
| `showActivityPaneOnAction` | `true` | Show the activity pane when an action runs. |
| `trustedNetworkRoots` | empty | UNC roots allowed for export, save and open. Restart Revit after a change. |
| `updateCheck` | `true` | Check for add-in updates. |
| `maxStoredResponses`, `maxStoredBytes` | built in | Limits for stored HTTP job responses. |
| `requestReadTimeoutSeconds`, `shutdownDrainSeconds` | built in | HTTP request and shutdown timing. |

### Add-in environment (Revit process)

| Variable | Meaning |
| --- | --- |
| `REVIT_MCP_HTTP_ENABLED`, `REVIT_MCP_HTTP_BIND`, `REVIT_MCP_HTTP_PORT` | Override the HTTP settings. A machine policy `HttpEnabled` still wins over `REVIT_MCP_HTTP_ENABLED`. |
| `REVIT_MCP_TOKEN` | Override the HTTP token. |
| `REVIT_MCP_CHANNEL_DIR` | Move the file channel folder. |
| `REVIT_MCP_REDACT_PATHS` | Redact paths in add-in logs and audit files. Set it in the Revit environment: setting it only in the MCP client affects the Python responses, not these files. |
| `REVIT_MCP_DEBUG_LOG` | `1` adds debug lines with technical details of errors to the add-in log. Restart Revit after a change. |
| `REVIT_MCP_NO_UPDATE_CHECK` | `1` turns the add-in update check off. |
| `REVIT_MCP_UPDATE_FEED` | HTTPS base URL of an internal release feed. |
| `REVIT_MCP_RSN_REST_BASE` | Revit Server REST base for multi-model runs. |
| `REVIT_MCP_REVIT_EXE_<year>` | Path to `Revit.exe` for multi-model runs. |

### Server environment (MCP client)

| Variable | Meaning |
| --- | --- |
| `REVIT_MCP_HOST` | `local`, an `http(s)://` workstation or an SSH alias. |
| `REVIT_MCP_REDACT_PATHS` | Redact paths in outgoing responses. |
| `REVIT_MCP_OUTPUT_ROOT` | Absolute directory that restricts where the server writes downloaded images, batch snapshots, issue registers and reports, across local, HTTP and SSH transports. Destinations outside it, including through symlinks, are refused. |
| `REVIT_MCP_TOKEN` | Bearer token for an HTTP workstation. |
| `REVIT_MCP_CHANNEL_DIR` | Channel folder on the workstation. |
| `REVIT_MCP_NO_UPDATE_CHECK` | `1` turns the daily PyPI check off. |
| `REVIT_MCP_TOOL_BUDGET_S` | Time budget per tool call in seconds. |
| `REVIT_MCP_ACTIVATE_TASK` | Windows task used to bring the Revit window forward. |
| `REVIT_MCP_SSH_MUX`, `REVIT_MCP_SSH_OPTIONS` | SSH connection sharing and extra options. |

Boolean variables accept `1/0`, `true/false`, `yes/no` and `on/off`.

## Enable code in the Store channel

Machine policy takes precedence over the **Code** switch on the Model MCP tab.

| Effective condition | Code behavior |
| --- | --- |
| Unreadable or untrusted machine policy, or `ExecuteCode=off` | Revit refuses code and disables the switch. |
| Trusted machine `ExecuteCode=confirm` | The administrator enables the existing AI app token handshake. Native ribbon review still applies. |
| No machine value; session switch off | Revit refuses code. This is the default on every Revit start. |
| No machine value; session switch on | Revit requires a local approval click for each chat request that executes code, including read tools and dry runs. |

The switch exists only in the current Revit process.
Neither a client request, a settings file, nor a Revit journal can enable it.
The native window does not accept UI Automation invocation of its approval button.
Turning off the switch denies pending approvals.

For the administrator-authorized route, the administrator can set the 64-bit registry value from an elevated console:

```cmd
reg add "HKLM\Software\Policies\RevitModelMcp" /v ExecuteCode /t REG_SZ /d confirm /f
```

Alternatively, the administrator writes `{"ExecuteCode":"confirm"}` to `%ProgramData%\RevitModelMcp\policy.json`.
The file and its directory must pass the ownership and write-permission checks described above.
Registry values take precedence over the policy file.
The native consent route accepts pipe and file transport requests, not HTTP or unattended batch workers.
`revit_process_models` can run code only through the administrator-authorized route.
Ribbon runs use local revision review and do not use the AI app token handshake.
All other execution gates are identical.
Settings import is a local action gated by `save-tool` policy and the workstation read-only lock.
Settings export follows `get-tool` policy and remains available while locked.
`ExecuteCode=off` disables both paths, and `ToolDeny` for `run-tool` disables both paths.
The workstation read-only lock takes precedence over either authorization route.
Display labels and last used arguments are stored unencrypted in the user's profile; secrets do not belong in tool arguments or labels.
Saving and deleting tools change the local saved-tool store; listing and reviewing tools do not execute C# or change that store.
The workstation read-only lock still refuses save, delete, and run commands.
Code runs with the Windows user's rights, without a sandbox.
A Revit rollback does not reverse file, process, network, or explicit save effects.
`revit_ping` reports native consent mode as `executeCode=ask` and `executeCodeSource=session`.

For MCP requests, `confirm_token` is a two-step handshake with the AI app.
The AI app is expected to show the action; the token does not prove human approval.
Ribbon runs use Revit dialogs instead of this handshake.
