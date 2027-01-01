---
description: "Install Model MCP for Revit from a published MSI, verify its checksum, register a client, and check the connection."
---

# Install with an AI agent

Model MCP installs per user on Windows 10 or 11 with Revit 2022-2027.
Use the SingleUser MSI from the latest stable release.
For the manual path and the Windows and Revit trust prompts, see [Install in five minutes](install.md#install-in-five-minutes).
Close Revit before installation.
Before an upgrade, also close every AI app that uses Model MCP: the apps keep its server files open.
If the bundled server is still running, the silent installer changes nothing and stops with exit code 1603.
The MSI log (`/l*v <file>`) then has a line with `Model MCP: the Model MCP server is running`.
Ask the user to quit these programs completely, then run the installer again. Do not stop the processes yourself.
With the full interface, the installer shows the same request with **Retry** and **Cancel**.

## For agents

- Do not clone the repository or build from source for installation.
- Download the MSI and checksum manifest from the same release.
- Verify SHA256 before running the MSI.
- Report required human steps and every diagnostic problem.
- Never claim a live connection before a successful ping.
- Never unlock the workstation read-only lock without explicit user confirmation.

## Download and verify

Resolve the [latest stable release](https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest) and download its current-user installer and checksum manifest.
Run these commands in Windows PowerShell from a writable download folder:

```powershell
$release = Invoke-RestMethod 'https://api.github.com/repos/sharafutdinovdi/revit-model-mcp/releases/latest'
$version = $release.tag_name -replace '^v', ''
$msi = "RevitModelMcp-$version-SingleUser.msi"
$asset = @($release.assets | Where-Object name -eq $msi)
$sums = @($release.assets | Where-Object name -eq 'SHA256SUMS.txt')
if ($asset.Count -ne 1 -or $sums.Count -ne 1) { throw 'Release assets are incomplete' }
Invoke-WebRequest $asset[0].browser_download_url -OutFile $msi
Invoke-WebRequest $sums[0].browser_download_url -OutFile SHA256SUMS.txt
$entry = @(Get-Content SHA256SUMS.txt | Where-Object { $_ -match "^[0-9a-fA-F]{64}  $([regex]::Escape($msi))$" })
if ($entry.Count -ne 1) { throw 'Expected exactly one MSI checksum' }
$expected = ($entry[0] -split '  ', 2)[0]
if ((Get-FileHash $msi -Algorithm SHA256).Hash -ne $expected) { throw 'MSI checksum mismatch' }
$process = Start-Process msiexec.exe -ArgumentList @('/i', "`"$((Resolve-Path $msi).Path)`"", '/passive', '/norestart') -Wait -PassThru
if ($process.ExitCode -notin 0, 3010) { throw "MSI failed: $($process.ExitCode)" }
if ($process.ExitCode -eq 3010) { Write-Output 'Restart Windows to complete installation.' }
```

The SingleUser MSI requires no administrator rights.
For checksum provenance verification, see [Verify downloads](security.md#verify-downloads).

## Register the server

Start Revit, choose **Always Load** for Model MCP on first start, and open a model.
In Revit, **Model MCP > Model MCP > Connect AI app** registers the bundled executable in the selected client when you click **Connect**.
One click on **Claude** connects the Claude app and Claude Code; **Advanced > Copy the Claude Code command** stays as a fallback.
The full-UI SingleUser MSI also offers a **Connect AI apps** step at the end of installation; silent installs skip it.
**Advanced > Check setup** reads the channel state and starts the bundled server briefly to verify its version and tools.
Restart the client after registration.
The bundled executable needs no separate Python or uv installation.

Do not replace this MSI registration with uvx or an MCPB bundle.
Those are [alternative installation routes](install.md#other-installation-routes), not MSI prerequisites.
Configure only the client explicitly selected by the user.
OpenCode is supported too. When its `opencode.json` or `opencode.jsonc` contains comments, Connect never rewrites it and shows the entry to merge by hand.
Connect changes only its `revit-model-mcp` entry, keeps a timestamped `.bak` of an existing file, and replaces the configuration atomically.
On macOS and Linux, use the [SSH transport](transport.md) instead of `REVIT_MCP_HOST=local`.

### Task tool selection

The default connection exposes all tools.
Set the server environment variable `REVIT_MCP_TOOLSETS` in the client's MCP configuration to a [task preset](tools.md#toolsets), for example:

```json
{
  "env": {
    "REVIT_MCP_TOOLSETS": "preset:families"
  }
}
```

Merge this property into the existing server entry and retain its executable, arguments and other environment settings.
The server also accepts `--toolsets preset:families`; this argument overrides the environment variable.
Discovery instructions recommend `preset:audit` for reading and auditing, `preset:edit` for existing-element changes, `preset:families` for family work, `preset:sheets` for sheets and exports, and `preset:batch` for collection and processing.
Restart the server connection after changing the selection.
Comma-separated presets and toolsets combine; `all` restores every tool.
Hidden tools require a new selection before use.

## Verify

With a model open, ask the client: **Call `revit_ping`, then tell me which model is open.**
A successful ping confirms connectivity to Revit.
A response naming the open model confirms project access.
Client configuration or a local diagnostic result alone does not establish either result.

## Uninstall

Close Revit, then use Windows **Installed apps > Model MCP > Uninstall**.
Client configurations remain; remove the `revit-model-mcp` entry through **Connect AI app** before uninstalling or through the client afterward.

## Offline and managed installations

Download the MSI and `SHA256SUMS.txt` from the same release on a connected computer.
Transfer both files into a local folder and open PowerShell there.
Set `$msi` to the transferred MSI filename, then run the commands above starting at `$entry = ...`.
Skip the release lookup and download commands; they require internet access.
The bundled server supports client registration without a PyPI download.
Managed deployments can use the MultiUser MSI and [deployment guide](admin/deployment.md).
Machine policy and the workstation read-only lock remain authoritative.
