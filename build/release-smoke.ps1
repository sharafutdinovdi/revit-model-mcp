[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Release')][string]$Tag,
    [Parameter(Mandatory, ParameterSetName = 'Msi')][string]$Msi,
    [Parameter(Mandatory, ParameterSetName = 'Build')][string]$BuildDirectory,
    # Only puts back the files of a check that was stopped before its cleanup.
    [Parameter(Mandatory, ParameterSetName = 'Restore')][switch]$Restore,
    [ValidateRange(2022, 2027)][int[]]$Years,
    [Parameter(Mandatory, ParameterSetName = 'Release')]
    [Parameter(Mandatory, ParameterSetName = 'Msi')]
    [Parameter(Mandatory, ParameterSetName = 'Build')]
    [string]$ModelDirectory,
    [string]$OutputDirectory = (Join-Path $env:LOCALAPPDATA 'RevitModelMcp-release-checks'),
    [ValidateRange(30, 900)][int]$TimeoutSeconds = 300
)
$ErrorActionPreference = 'Stop'
$results = New-Object 'Collections.Generic.List[object]'
$dataDirectory = Join-Path $env:LOCALAPPDATA 'RevitModelMcp'
$connectorDirectory = Join-Path $env:LOCALAPPDATA 'revit-model-mcp'
$programDirectory = Join-Path $env:LOCALAPPDATA 'Programs\Model MCP'
$stateDirectory = Join-Path $env:LOCALAPPDATA 'RevitModelMcp-release-check'
$addinRoot = Join-Path $env:APPDATA 'Autodesk\Revit\Addins'
$stateFile = Join-Path $stateDirectory 'state.json'
$movedFolders = @($dataDirectory, $connectorDirectory, $programDirectory, $stateDirectory) + @(2022..2027 | ForEach-Object { Join-Path $addinRoot "$_\RevitModelMcp" })
# A stopped check has its paths in the journal. Documents can be somewhere else by now, or not available.
if (Test-Path -LiteralPath $stateFile) { $movedFolders += (Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json).Items | ForEach-Object { $_.Path } }
if (!$Restore) {
    $documents = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders').Personal
    if (!$documents) { throw 'The Documents folder of this user is unknown.' }
    $logDirectory = Join-Path $documents 'RevitModelMcp\Logs'
    $movedFolders += $logDirectory
}
# The check moves or deletes these folders, and a report inside them would be lost.
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
foreach ($folder in $movedFolders) {
    $separator = [IO.Path]::DirectorySeparatorChar
    if ("$OutputDirectory$separator".StartsWith([IO.Path]::GetFullPath($folder) + $separator, [StringComparison]::OrdinalIgnoreCase)) { throw "Choose an -OutputDirectory outside $folder." }
}
$runDirectory = Join-Path $OutputDirectory ((Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $runDirectory | Out-Null
function Result([int]$Year, [string]$Check, [bool]$Passed, [string]$Detail) {
    $results.Add([pscustomobject]@{ Year = $Year; Check = $Check; Result = $(if ($Passed) { 'PASS' } else { 'FAIL' }); Detail = $Detail })
}
$root = Split-Path $PSScriptRoot -Parent
$settings = Join-Path $dataDirectory 'settings.json'
$lock = Join-Path $dataDirectory 'read-only'

# The user's files are renamed next to where they were, and the check works with new ones. A rename is one step, so a stopped
# check leaves each original whole, under one of two names. The journal lists the files and every other change to undo.
$ownLockFile = Join-Path $stateDirectory 'read-only'
$savedSuffix = '.release-check-saved'
$installerProgress = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Installer\InProgress'
$state = $null
$running = $null
function Save-State {
    $bytes = [Text.Encoding]::UTF8.GetPreamble() + [Text.Encoding]::UTF8.GetBytes(($state | ConvertTo-Json -Depth 5))
    $stream = [IO.File]::Create("$stateFile.new")
    # The journal must be on the disk before the rename, or a power loss can leave it empty.
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    # Replaces the journal in one step; Move-Item -Force would delete the old one first.
    if (Test-Path -LiteralPath $stateFile) { [IO.File]::Replace("$stateFile.new", $stateFile, [NullString]::Value) }
    else { [IO.File]::Move("$stateFile.new", $stateFile) }
}
function Rename-Path([string]$From, [string]$To) {
    try {
        if (Test-Path -LiteralPath $From -PathType Container) { [IO.Directory]::Move($From, $To) } else { [IO.File]::Move($From, $To) }
    }
    catch { throw "Could not rename $From. Close Revit and the AI apps that use Model MCP. $($_.Exception.GetBaseException().Message)" }
}
# Tells the untouched files of this check from files the user changed later.
# A path without files gives an empty text.
function Get-Fingerprint([string]$Path) {
    if (!(Test-Path -LiteralPath $Path)) { return '' }
    $lines = @(Get-Item -LiteralPath $Path -Force) + @(Get-ChildItem -LiteralPath $Path -Recurse -Force) | Where-Object { !$_.PSIsContainer } |
        ForEach-Object { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" } | Sort-Object -Unique
    if (!$lines) { return '' }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($lines -join "`n"))) } finally { $sha.Dispose() }
}
function Get-InstalledPackage {
    Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue | Where-Object DisplayName -eq 'Model MCP'
}
function Get-ProductCode([string]$Path) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, 0))
    $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @("SELECT Value FROM Property WHERE Property = 'ProductCode'"))
    [void]$view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
    $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
    $code = [string]$record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, @(1))
    [void]$view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null)
    if ($code -notmatch '^\{[0-9A-F-]{36}\}$') { throw "Could not read the product code of $Path." }
    return $code
}
function Save-Workstation([int[]]$AddinYears, [bool]$Package) {
    # The add-in deletes its oldest log files, so the logs are saved too.
    $data = $dataDirectory, $connectorDirectory, $logDirectory
    $installed = @(foreach ($year in $AddinYears) { Join-Path $addinRoot "$year\RevitModelMcp.addin"; Join-Path $addinRoot "$year\RevitModelMcp" })
    if ($Package) { $installed += $programDirectory }
    foreach ($path in @($data) + $installed) {
        if (Test-Path -LiteralPath "$path$savedSuffix") { throw "$path$savedSuffix is left from an earlier check without a journal. Compare it with $path, keep the right one and start again." }
    }
    $parents = @(foreach ($year in $AddinYears) { Join-Path $addinRoot $year }) + (Split-Path $programDirectory) + (Split-Path $logDirectory)
    $script:state = [pscustomobject]@{
        RunDirectory = $runDirectory
        Installing = $false
        ProductCode = ''
        PackagePath = ''
        InstallerStarted = $false
        OtherProducts = @(Get-InstalledPackage | ForEach-Object { $_.PSChildName })
        NewFolders = @($parents | Where-Object { !(Test-Path -LiteralPath $_) })
        Urls = @()
        TaskNames = @()
        Items = @(foreach ($path in @($data) + $installed) {
                [pscustomobject]@{ Path = $path; Existed = (Test-Path -LiteralPath $path); Installed = ($path -in $installed); Fingerprint = ''; Moved = ''; Keep = $false; Done = $false }
            })
    }
    New-Item -ItemType Directory -Force $stateDirectory | Out-Null
    if (Test-Path -LiteralPath $ownLockFile) { Remove-Item -LiteralPath $ownLockFile -Force }
    Save-State
    Write-Host "If this check is stopped, put your files back with: $PSCommandPath -Restore"
    foreach ($item in $state.Items) { if ($item.Existed) { Rename-Path $item.Path "$($item.Path)$savedSuffix" } }
    New-Item -ItemType Directory $dataDirectory | Out-Null
    # Elevated PowerShell makes Administrators the owner. The add-in sets private permissions only on a folder of the user.
    & icacls $dataDirectory /setowner "$env:USERDOMAIN\$env:USERNAME" /q | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Could not set the owner of $dataDirectory." }
}
function Set-Installed {
    foreach ($item in $state.Items) { if ($item.Installed) { $item.Fingerprint = Get-Fingerprint $item.Path } }
    Save-State
}
function Get-UrlReservation([string]$Url) {
    @(& netsh http show urlacl "url=$Url") -join "`n" | Where-Object { $_.Contains($Url) }
}
function Remove-UrlReservation([string]$Url) {
    $reservation = Get-UrlReservation $Url
    # A reservation of another account is not from this check.
    if ($reservation -and $reservation.Contains([Security.Principal.WindowsIdentity]::GetCurrent().Name)) {
        & netsh http delete urlacl "url=$Url" | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "HTTP URL reservation cleanup failed: $Url. Run this script from elevated PowerShell." }
    }
    $state.Urls = @($state.Urls | Where-Object { $_ -ne $Url })
    Save-State
}
function Test-WindowsInstaller {
    [Threading.Mutex]$mutex = $null
    try {
        if (![Threading.Mutex]::TryOpenExisting('Global\_MSIExecute', [ref]$mutex)) { return $false }
        if ($mutex.WaitOne(0)) { $mutex.ReleaseMutex(); return $false }
    }
    catch [UnauthorizedAccessException] { }
    finally { if ($mutex) { $mutex.Dispose() } }
    return $true
}
# Windows finishes an installation even when the process that started it is gone.
function Wait-WindowsInstaller {
    $deadline = (Get-Date).AddMinutes(10)
    while (Test-WindowsInstaller) {
        if ((Get-Date) -ge $deadline) { throw 'Another installation is still running. Wait for it to finish.' }
        Start-Sleep -Seconds 5
    }
}
# The mark stays in the journal when the check stops while the installer runs.
function Invoke-Installer([string]$Arguments) {
    $state.InstallerStarted = $true
    Save-State
    $exitCode = (Start-Process msiexec.exe -ArgumentList $Arguments -PassThru -Wait).ExitCode
    $state.InstallerStarted = $false
    Save-State
    return $exitCode
}
# A new msiexec process does not hold the mutex yet, so it is found by its command line.
function Assert-InstallerEnded {
    if (!$state.InstallerStarted) { return }
    $processes = @(Get-CimInstance Win32_Process -Filter "Name = 'msiexec.exe'" | Where-Object {
            # Without administrator rights the command line of an elevated installer is empty. The Windows Installer service runs in session 0.
            if ($_.CommandLine) { $_.CommandLine.Contains($state.PackagePath) -or $_.CommandLine.Contains($state.ProductCode) } else { $_.SessionId -ne 0 }
        })
    if ($processes.Count -or (Test-WindowsInstaller)) { throw 'The installer of the checked MSI is still running. Wait until it ends.' }
    $state.InstallerStarted = $false
}
# Uninstalls exactly the product of this check. Returns the exit code, or nothing when it is not installed.
function Uninstall-CheckedPackage {
    if (!$state.ProductCode) { return }
    Assert-InstallerEnded
    Wait-WindowsInstaller
    $exitCode = $null
    if (@(Get-InstalledPackage | Where-Object PSChildName -eq $state.ProductCode).Count) {
        $exitCode = Invoke-Installer "/x $($state.ProductCode) /qn /norestart"
        if ($exitCode -notin 0, 3010 -or @(Get-InstalledPackage | Where-Object PSChildName -eq $state.ProductCode).Count) {
            throw "Could not uninstall the checked package $($state.ProductCode): exit $exitCode."
        }
    }
    # After a power loss Windows can hold an unfinished installation that is not in the list of programs yet.
    if (Test-Path -LiteralPath $installerProgress) {
        throw 'Windows has an unfinished installation. Start the checked MSI again to finish it or roll it back.'
    }
    $state.ProductCode = ''
    Save-State
    return $exitCode
}
function Restore-Item($Item, [bool]$Stopped, [bool]$OtherInstalled) {
    $saved = "$($Item.Path)$savedSuffix"
    if (!$Item.Done) {
        $hasSaved = Test-Path -LiteralPath $saved
        # The original was never renamed or is back already, or the path was free and the check did not use it.
        $untouched = !$hasSaved -and ($Item.Existed -or ($Item.Installed -and !$state.Installing))
        # The path was free, and an earlier restore stopped after it moved the files of the check. Only the lock below can be left to do.
        $resumed = !$hasSaved -and $Item.Moved -and (Test-Path -LiteralPath $Item.Moved)
        if ($Item.Installed -and $OtherInstalled) {
            if ($hasSaved) {
                $kept = "$($Item.Path).release-check-kept-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
                Rename-Path $saved $kept
                $kept
            }
        }
        elseif (!$untouched) {
            if (!$resumed -and (Test-Path -LiteralPath $Item.Path)) {
                if ($Item.Moved -and (Test-Path -LiteralPath $Item.Moved)) {
                    if ($Item.Keep) { $Item.Moved } else { Remove-Item -LiteralPath $Item.Moved -Recurse -Force }
                }
                # After a stopped check these files can be the user's own work, so only the check's unchanged installation is deleted.
                $Item.Keep = $Stopped -and (Get-Fingerprint $Item.Path) -and !($Item.Fingerprint -and (Get-Fingerprint $Item.Path) -eq $Item.Fingerprint)
                $Item.Moved = "$($Item.Path).release-check-$(if ($Item.Keep) { 'kept' } else { 'old' })-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
                Save-State
                Rename-Path $Item.Path $Item.Moved
            }
            # Read-only that the user turned on after the check stopped stays on.
            $newLock = if ($Item.Moved) { Join-Path $Item.Moved 'read-only' }
            if (!$Item.Installed -and $newLock -and (Test-Path -LiteralPath $newLock)) {
                $own = if (Test-Path -LiteralPath $ownLockFile) { Get-Content -LiteralPath $ownLockFile -Raw }
                $target = if ($hasSaved) { $saved } else { $Item.Path }
                if ((Get-Content -LiteralPath $newLock -Raw) -ne $own -and !(Test-Path -LiteralPath (Join-Path $target 'read-only'))) {
                    New-Item -ItemType Directory -Force $target | Out-Null
                    Copy-Item -LiteralPath $newLock -Destination $target
                }
            }
            if ($hasSaved) { Rename-Path $saved $Item.Path }
        }
        $Item.Done = $true
        Save-State
    }
    if ($Item.Moved -and (Test-Path -LiteralPath $Item.Moved)) {
        if ($Item.Keep) { $Item.Moved } else { Remove-Item -LiteralPath $Item.Moved -Recurse -Force }
    }
}
# Every finished step is written to the journal and is not repeated. A failed step keeps the journal for the next start.
function Restore-Workstation([bool]$Stopped) {
    if (@(Get-Process Revit -ErrorAction SilentlyContinue).Count) { throw 'Revit is running. Close it, then put your files back with -Restore.' }
    $failures = @()
    foreach ($taskName in $state.TaskNames) {
        try { Unregister-ScheduledTask $taskName -Confirm:$false -ErrorAction Stop }
        catch { if ($_.CategoryInfo.Category -ne 'ObjectNotFound') { $failures += "Could not delete the scheduled task ${taskName}: $($_.Exception.Message)" } }
    }
    foreach ($url in $state.Urls) { try { Remove-UrlReservation $url } catch { $failures += $_.Exception.Message } }
    # Windows Installer deletes by path, so the user's add-ins return only after the checked package is gone.
    $removed = $true
    try { [void](Uninstall-CheckedPackage) } catch { $removed = $false; $failures += $_.Exception.Message }
    $installerActive = !$removed -and ($state.InstallerStarted -or (Test-Path -LiteralPath $installerProgress))
    $otherInstalled = $Stopped -and @(Get-InstalledPackage | Where-Object { $_.PSChildName -notin $state.OtherProducts -and $_.PSChildName -ne $state.ProductCode }).Count -gt 0
    $kept = @()
    foreach ($item in $state.Items) {
        if ($item.Installed -and !$removed) { continue }
        # The installer writes the update settings, so it must not reach the settings of the user.
        if ($item.Path -eq $dataDirectory -and $installerActive) { continue }
        try { $kept += @(Restore-Item $item $Stopped $otherInstalled) } catch { $failures += $_.Exception.Message }
    }
    if ($failures.Count) {
        $aside = @($state.Items | Where-Object { Test-Path -LiteralPath "$($_.Path)$savedSuffix" } | ForEach-Object {
                if ($_.Installed) { 'add-ins and programs' }
                elseif ($_.Path -eq $dataDirectory) { 'settings, tools and read-only state' }
                elseif ($_.Path -eq $connectorDirectory) { 'connector data' }
                else { 'logs' }
            } | Select-Object -Unique)
        $files = if ($aside.Count) { "Not back yet: $($aside -join '; '). They are safe next to their places, with $savedSuffix in the name." } else { 'Your files are back.' }
        $next = if ($installerActive) { 'After the installer ends, run the script with -Restore again.' } else { 'Fix this and run the script with -Restore.' }
        throw "$($failures -join ' ') $files $next"
    }
    foreach ($folder in $state.NewFolders) {
        if ((Test-Path -LiteralPath $folder) -and !@(Get-ChildItem -LiteralPath $folder -Force).Count) { Remove-Item -LiteralPath $folder -Force }
    }
    Remove-Item -LiteralPath $stateFile -Force
    Remove-Item -LiteralPath $stateDirectory -Recurse -Force
    $script:state = $null
    if ($kept.Count) { "Files changed after the check stopped are kept: $($kept -join ', ')" } else { 'Add-ins, programs, settings, tools and read-only are as before' }
}
$launchSource = @'
param([string]$Model, [string]$PidFile, [string]$Executable, [string]$AddinDll, [string]$DialogLog)
$ErrorActionPreference = 'Stop'
# The machine policy or the user's settings can turn automatic updates on.
$env:REVIT_MCP_NO_UPDATE_CHECK = '1'
$process = Start-Process $Executable -ArgumentList "`"$Model`"" -PassThru
[IO.File]::WriteAllText($PidFile, [string]$process.Id)
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class RmmSmokeDialogs {
    public delegate bool Callback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] public static extern bool EnumWindows(Callback callback, IntPtr state);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr window, StringBuilder text, int size);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr word, IntPtr value);
    public static List<IntPtr> List(int owned) {
        var found = new List<IntPtr>();
        EnumWindows((window, state) => {
            uint process; GetWindowThreadProcessId(window, out process);
            if (process != owned || !IsWindowVisible(window)) return true;
            var kind = new StringBuilder(256); GetClassName(window, kind, kind.Capacity);
            if (kind.ToString() == "#32770") found.Add(window);
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@
$reported = @{}
while (!$process.HasExited) {
    foreach ($window in [RmmSmokeDialogs]::List($process.Id)) {
        try {
            $dialog = [Windows.Automation.AutomationElement]::FromHandle($window)
            $title = $dialog.Current.Name
            $text = (@(foreach ($element in $dialog.FindAll('Descendants', [Windows.Automation.Condition]::TrueCondition)) { $element.Current.Name }) | Select-Object -Unique) -join ' '
        }
        catch { continue }
        $dlls = @([regex]::Matches($text, '[A-Za-z]:\\[^<>"|?*\r\n]+?\.dll', 'IgnoreCase') | ForEach-Object { $_.Value })
        $answer = 'reported, not answered'
        # Buttons of the unsigned add-in dialog: 1001 Always load, 1002 Load once, 1003 Do not load.
        if ($title -match 'Безопасность|Security' -and $dlls.Count) {
            $own = !@($dlls | Where-Object { $_ -ne $AddinDll }).Count
            $answer = if ($own) { 'Always load' } else { 'Do not load' }
            [void][RmmSmokeDialogs]::PostMessage($window, 0x466, [IntPtr]$(if ($own) { 1001 } else { 1003 }), [IntPtr]::Zero)
        }
        elseif ($title -match 'Необработанные ссылки|Unresolved References') {
            $answer = 'Closed'
            [void][RmmSmokeDialogs]::PostMessage($window, 0x466, [IntPtr]2, [IntPtr]::Zero)
        }
        # Only file names go to the report: a dialog can show the folders of a model, a link or a server.
        $line = "${answer}: $title $text" -replace '\s+', ' ' -replace '(?:[A-Za-z]:[\\/]|\\\\|[A-Za-z]+://|(?:\.{3}|…)[\\/])(?:[^<>"|?*:]*[\\/])?', ''
        if (!$reported.ContainsKey($line)) { $reported[$line] = $true; Add-Content -LiteralPath $DialogLog -Value $line -Encoding UTF8 }
    }
    Start-Sleep -Seconds 2
    $process.Refresh()
}
'@
$driverSource = @'
import asyncio
import json
import os
import sys
import urllib.error
import urllib.request
from pathlib import Path
from revit_model_mcp.actions import redact_model_paths
from revit_model_mcp.http_host import HttpHost
from revit_model_mcp.pipe_host import LocalPipeHost, PipeJobHost
from revit_model_mcp.revit_channel import Job, PolicyRefusedError, RevitChannel, ReadOnlyRefusedError

if not __debug__:
    raise SystemExit("Python runs without assert statements, so the checks would always pass. Unset PYTHONOPTIMIZE.")

pid, folder, port, token = int(sys.argv[1]), Path(sys.argv[2]), int(sys.argv[3]), sys.argv[4]
data_lock, own_lock = Path(sys.argv[5]), Path(sys.argv[6])
os.environ["REVIT_MCP_REDACT_PATHS"] = "1"
rows = []

def shown(result):
    def hide(value):
        if isinstance(value, dict):
            return {key: "hidden" if "token" in key.lower() and nested else hide(nested) for key, nested in value.items()}
        return [hide(item) for item in value] if isinstance(value, list) else value
    return json.dumps(redact_model_paths(hide(result)), ensure_ascii=True)

def record(check, passed, detail):
    rows.append(dict(Check=check, Result="PASS" if passed else "FAIL", Detail=detail))

async def check_http(url, token):
    try:
        with urllib.request.urlopen(url + "/health", timeout=15):
            raise AssertionError("Unauthenticated health must return HTTP 401")
    except urllib.error.HTTPError as error:
        try:
            assert error.code == 401, "Unauthenticated health must return HTTP 401"
            denied = json.load(error)
            assert set(denied) == {"error"}, "Unauthenticated health disclosed details"
        finally:
            error.close()
    record("HTTP anonymous", True, "HTTP 401; no instance details")
    health = await HttpHost(url, token).health()
    assert health.get("commands"), "Authenticated health returned no commands"
    record("HTTP authenticated", True, "Verified health; nonempty commands")

class PipeOnlyHost(LocalPipeHost):
    async def select_job(self, job):
        selected, addressed = await super().select_job(job)
        assert isinstance(selected, PipeJobHost), "Named pipe required"
        return selected, addressed

async def main():
    host = PipeOnlyHost()
    channel = RevitChannel(host)
    locked = False
    async def send(command, **payload):
        result = await channel.execute(Job(command, dict(command=command, targetProcessId=pid, **payload)), timeout_seconds=90)
        print(shown(result), flush=True)
        assert result.get("success") is True, shown(result)
        return result.get("data")
    async def unlock():
        preview = await send("set-read-only", enabled=False)
        assert preview.get("confirmToken"), "Turning read-only off returned no confirmation token"
        result = await send("set-read-only", enabled=False, confirmToken=preview["confirmToken"])
        return result
    try:
        assert await send("ping") == "pong"
        record("Ping", True, "pong over pipe/1")
        info = await send("document-info")
        level = info["levels"][0]["name"]
        fixture = await send("create-wall", startMm=[100000,100000], endMm=[101000,100000], level=level, heightMm=1000)
        element = fixture["id"]
        before = await send("element-details", id=element)
        moved = await send("move", elementIds=[element], dxMm=25, dyMm=0, dzMm=0)
        assert moved["count"] == 1, "Move did not change exactly one element"
        after = await send("element-details", id=element)
        assert before != after, "Move did not change element details"
        record("Move", True, "25 mm; one element changed")
        await send("undo-last")
        for _ in range(30):
            restored = await send("element-details", id=element)
            if restored == before:
                break
            await asyncio.sleep(1)
        assert restored == before, "Undo did not restore element details"
        record("Undo", True, "Element details restored")
        image = folder / "view.png"
        views = await send("list-views", viewType="FloorPlan")
        assert views["views"], "No floor plan view for capture"
        job = Job.export_view(str(views["views"][0]["id"]), pixel_size=800, output_path=str(image)).for_process(pid)
        result = await channel.execute(job, timeout_seconds=90)
        print(shown(result), flush=True)
        assert result.get("success") is True, shown(result)
        assert image.is_file() and image.stat().st_size > 0, "No view image"
        assert image.read_bytes()[:8] == b"\x89PNG\r\n\x1a\n", "Invalid PNG signature"
        record("Capture", True, "Nonempty PNG with valid signature")
        await send("set-read-only", enabled=True)
        locked = True
        # A later cleanup can tell this lock from one that the user sets.
        own_lock.write_bytes(data_lock.read_bytes())
        for command, payload in (
            ("move", dict(elementIds=[element], dxMm=25, dyMm=0, dzMm=0)),
            ("execute-code", dict(code="ctx.Document.Delete(new ElementId(%d)); return null;" % element, transaction="auto")),
            ("run-tool", dict(name="release_check", toolArgs="{}", transaction="auto")),
        ):
            try:
                result = await channel.execute(Job(command, dict(command=command, targetProcessId=pid, **payload)), timeout_seconds=30)
                refused = result.get("errorCode") == "read_only"
                detail = shown(result)
            except ReadOnlyRefusedError as error:
                # A policy refusal says nothing about the read-only lock.
                refused = not isinstance(error, PolicyRefusedError)
                detail = str(error)
            assert refused, "%s was not refused as read_only: %s" % (command, detail)
        await unlock()
        locked = False
        assert await send("element-details", id=element) == before, "Refused action changed the element"
        record("Read-only", True, "Move, script and saved tool refused; token unlock; element unchanged")
        await check_http("http://127.0.0.1:%d" % port, token)
    except Exception as error:
        record("Live checks", False, str(error))
        raise
    finally:
        try:
            if locked:
                await unlock()
        finally:
            await host.aclose()
            (folder / "checks.json").write_text(json.dumps(rows, indent=2), encoding="utf-8")

asyncio.run(main())

'@
try {
    # Windows closes and deletes this file also when the check is stopped.
    try { $running = New-Object IO.FileStream("$stateDirectory.lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose) }
    catch { throw "Another release check is running. $($_.Exception.GetBaseException().Message)" }
    if (Test-Path -LiteralPath $stateFile) {
        $state = Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json
        $stoppedRun = $state.RunDirectory
        try { Result 0 'Recovery' $true "$(Restore-Workstation $true). Stopped check: $stoppedRun" }
        catch { $state = $null; throw }
    }
    else {
        # Without a journal nothing of the user was renamed.
        if (Test-Path -LiteralPath $stateDirectory) { Remove-Item -LiteralPath $stateDirectory -Recurse -Force }
        if ($Restore) { Result 0 'Recovery' $true 'Nothing to put back' }
    }
    if ($Restore) { return }
    if (@(Get-Process Revit -ErrorAction SilentlyContinue).Count) { throw 'Close Revit before the release check. It uses the same settings and tools.' }
    # The check moves the lock away, so a stopped check would leave the models open to changes.
    if (Test-Path -LiteralPath $lock) { throw 'Read-only is on. Turn it off before the release check.' }
    if (!$Years) { $Years = @(2022..2027 | Where-Object { Test-Path "C:\Program Files\Autodesk\Revit $_\Revit.exe" }) }
    $Years = @($Years | Sort-Object -Unique)
    if (!$Years.Count) { throw 'No supported Revit installation found.' }
    if ($Tag) {
        $assets = Join-Path $runDirectory 'assets'
        New-Item -ItemType Directory $assets | Out-Null
        & gh release download $Tag --repo sharafutdinovdi/revit-model-mcp --dir $assets --pattern 'SHA256SUMS.txt' --pattern '*SingleUser*.msi'
        if ($LASTEXITCODE -ne 0) { throw 'Release asset download failed.' }
        $packages = @(Get-ChildItem $assets -Filter '*SingleUser*.msi')
        if ($packages.Count -ne 1) { throw 'Expected one SingleUser MSI.' }
        $package = $packages[0]
        $lines = @(Get-Content (Join-Path $assets 'SHA256SUMS.txt') | Where-Object { $_ -match ('^[0-9a-fA-F]{64}  ' + [regex]::Escape($package.Name) + '$') })
        if ($lines.Count -ne 1 -or (Get-FileHash $package.FullName -Algorithm SHA256).Hash -ne $lines[0].Substring(0, 64)) { throw 'Release checksum verification failed.' }
        & gh attestation verify $package.FullName --repo sharafutdinovdi/revit-model-mcp
        if ($LASTEXITCODE -ne 0) { throw 'Release attestation verification failed.' }
        Result 0 'Assets' $true 'SHA256 and attestation verified'
    }
    elseif ($Msi) {
        $package = Get-Item -LiteralPath $Msi
        # The arguments below install for one user; the MultiUser package installs elsewhere.
        if ($package.Name -notlike '*SingleUser*.msi') { throw "Expected a SingleUser .msi file: $Msi" }
        Result 0 'Package' $true "$($package.Name); SHA256 $((Get-FileHash $package.FullName -Algorithm SHA256).Hash); no published checksum or attestation"
    }
    if ($package) {
        if (@(Get-InstalledPackage).Count) { throw 'The MSI check needs a Windows account without an installed Model MCP MSI.' }
        $productCode = Get-ProductCode $package.FullName
        # The package installs the add-in for all years, also without Revit.
        Save-Workstation (2022..2027) $true
        $state.ProductCode = $productCode
        $state.PackagePath = $package.FullName
        $state.Installing = $true
        Save-State
        $installExit = Invoke-Installer "/i `"$($package.FullName)`" /qn /norestart ALLUSERS=2 MSIINSTALLPERUSER=1 /l*v `"$(Join-Path $runDirectory 'install.log')`""
        if ($installExit -notin 0, 3010) { throw "MSI install failed: $installExit" }
        Set-Installed
    }
    else {
        $BuildDirectory = (Resolve-Path $BuildDirectory).Path
        Save-Workstation $Years $false
        $state.Installing = $true
        Save-State
        $previousReuse = $env:MSBUILDDISABLENODEREUSE
        $previousCompilation = $env:UseSharedCompilation
        try {
            $env:MSBUILDDISABLENODEREUSE = '1'
            $env:UseSharedCompilation = 'false'
            & (Join-Path $BuildDirectory 'install.ps1') -Source Build -Year @($Years | ForEach-Object { [string]$_ }) -Force
            if ($LASTEXITCODE -ne 0) { throw 'Build installation failed.' }
            Set-Installed
        }
        finally {
            $env:MSBUILDDISABLENODEREUSE = $previousReuse
            $env:UseSharedCompilation = $previousCompilation
        }
    }
    foreach ($year in $Years) {
        $ownedId = 0
        $reservedUrl = $null
        $taskName = 'release-check-' + [guid]::NewGuid().ToString('N')
        $yearDirectory = Join-Path $runDirectory $year
        New-Item -ItemType Directory $yearDirectory | Out-Null
        try {
            $executable = "C:\Program Files\Autodesk\Revit $year\Revit.exe"
            if (!(Test-Path $executable)) { throw "Revit $year is not installed." }
            $models = @(Get-ChildItem (Join-Path $ModelDirectory $year) -Filter '*.rvt' -File)
            if ($models.Count -ne 1) { throw "Supply exactly one disposable .rvt in the $year model directory (links belong in subdirectories)." }
            $model = $models[0].FullName
            foreach ($attempt in 1..20) {
                $listener = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
                $listener.Start()
                $port = $listener.LocalEndpoint.Port
                $listener.Stop()
                $url = "http://127.0.0.1:$port/"
                if (!(Get-UrlReservation $url)) { break }
                $url = $null
            }
            if (!$url) { throw 'No free loopback port without an HTTP reservation was found.' }
            $state.Urls += $url
            Save-State
            Write-Host "HTTP reservation rollback: netsh http delete urlacl url=$url"
            & netsh http add urlacl "url=$url" "user=$([Security.Principal.WindowsIdentity]::GetCurrent().Name)" | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'HTTP URL reservation failed. Run the release check from elevated PowerShell.' }
            $reservedUrl = $url
            $httpToken = [guid]::NewGuid().ToString('N')
            @{ httpEnabled = $true; httpBind = '127.0.0.1'; httpPort = $port; token = $httpToken; showActivityPaneOnAction = $false } | ConvertTo-Json | Set-Content $settings -Encoding UTF8
            $launcher = Join-Path $yearDirectory 'launch.ps1'
            $launchSource | Set-Content $launcher -Encoding UTF8
            $pidFile = Join-Path $yearDirectory 'revit.pid'
            $action = New-ScheduledTaskAction -Execute 'conhost.exe' -Argument "--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$launcher`" -Model `"$model`" -PidFile `"$pidFile`" -Executable `"$executable`" -AddinDll `"$(Join-Path $addinRoot "$year\RevitModelMcp\RevitModelMcp.dll")`" -DialogLog `"$(Join-Path $yearDirectory 'dialogs.txt')`""
            $principal = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive
            $state.TaskNames += $taskName
            Save-State
            Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal | Out-Null
            Start-ScheduledTask $taskName
            $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
            while (!(Test-Path $pidFile) -and (Get-Date) -lt $deadline) { Start-Sleep 1 }
            if (!(Test-Path $pidFile)) { throw 'Interactive launch did not report a PID.' }
            $ownedId = [int](Get-Content $pidFile -Raw)
            $heartbeatPath = Join-Path $env:LOCALAPPDATA "RevitModelMcp\instance_$ownedId.json"
            $ready = $false
            while ((Get-Date) -lt $deadline) {
                if (Test-Path $heartbeatPath) {
                    # Revit replaces this file every few seconds. A busy file is read again on the next pass.
                    $heartbeat = Get-Content $heartbeatPath -Raw -ErrorAction SilentlyContinue | ConvertFrom-Json
                    if ($heartbeat -and $heartbeat.documentPath -eq $model -and (Get-Date $heartbeat.updatedUtc) -gt (Get-Date).AddSeconds(-60)) { $ready = $true; break }
                }
                Start-Sleep 2
            }
            if (!$ready) {
                $logs = Get-ChildItem -LiteralPath $logDirectory -Filter '*.log' -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime
                $reason = $logs | ForEach-Object { Get-Content -LiteralPath $_.FullName -Encoding UTF8 -ErrorAction SilentlyContinue } |
                    Where-Object { $_ -like "*pid $ownedId |*File channel disabled*" } | Select-Object -Last 1
                throw "Timed out waiting for the test model heartbeat. Look for an open dialog in dialogs.txt.$(if ($reason) { " Add-in log: $reason" })"
            }
            Result $year 'Install/start' $true "Fresh test model heartbeat; add-in $($heartbeat.addinVersion)"
            $driver = Join-Path $yearDirectory 'checks.py'
            $driverSource | Set-Content $driver -Encoding UTF8
            $server = if ($BuildDirectory) { Join-Path $BuildDirectory 'server' } else { Join-Path $root 'server' }
            $previousPythonPath = $env:PYTHONPATH
            $previousErrorPreference = $ErrorActionPreference
            try {
                $env:PYTHONPATH = $server
                # Windows PowerShell treats native stderr as ErrorRecord objects, even on exit 0.
                $ErrorActionPreference = 'Continue'
                & uv run --project $server python $driver $ownedId $yearDirectory $port $httpToken $lock $ownLockFile 2>&1 | Tee-Object (Join-Path $yearDirectory 'checks.log') | Out-Host
                $driverExit = $LASTEXITCODE
            }
            finally {
                $env:PYTHONPATH = $previousPythonPath
                $ErrorActionPreference = $previousErrorPreference
            }
            $report = Join-Path $yearDirectory 'checks.json'
            if (Test-Path $report) {
                foreach ($row in (Get-Content $report -Raw | ConvertFrom-Json)) { Result $year $row.Check ($row.Result -eq 'PASS') $row.Detail }
            }
            if ($driverExit -ne 0) { throw 'Live checks failed; see checks.log.' }
        }
        catch { Result $year 'Smoke' $false $_.Exception.Message }
        finally {
            if (!$ownedId -and (Test-Path (Join-Path $yearDirectory 'revit.pid'))) { $ownedId = [int](Get-Content (Join-Path $yearDirectory 'revit.pid') -Raw) }
            try {
                if (Test-Path $lock) { Remove-Item $lock -Force }
                if ($ownedId) {
                    $process = Get-Process -Id $ownedId -ErrorAction SilentlyContinue
                    if ($process -and $process.ProcessName -eq 'Revit') {
                        $null = $process.CloseMainWindow()
                        if (!$process.WaitForExit(20000)) { Stop-Process -Id $ownedId -Force; $process.WaitForExit() }
                    }
                }
                if ($reservedUrl) { Remove-UrlReservation $reservedUrl }
                Result $year 'Cleanup' (!(Test-Path $lock)) 'Read-only off; owned Revit closed without saving'
            }
            catch { Result $year 'Cleanup' $false $_.Exception.Message }
            Stop-ScheduledTask $taskName -ErrorAction SilentlyContinue
            Unregister-ScheduledTask $taskName -Confirm:$false -ErrorAction SilentlyContinue
        }
    }
}
catch { Result 0 'Setup' $false $_.Exception.Message }
finally {
    if ($state) {
        try {
            if ($state.ProductCode) {
                $exitCode = Uninstall-CheckedPackage
                $remaining = @($state.Items | Where-Object Installed | ForEach-Object { $_.Path; Join-Path $_.Path 'RevitModelMcp.dll' } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
                # After a failed installation there is nothing to uninstall.
                $neverInstalled = $null -eq $exitCode -and !@($state.Items | Where-Object Fingerprint).Count
                Result 0 'Uninstall' (($neverInstalled -or $exitCode -in 0, 3010) -and !$remaining.Count) "Exit $(if ($null -eq $exitCode) { 'none: the package is not installed' } else { $exitCode })$(if ($remaining.Count) { "; still installed: $($remaining -join ', ')" })"
            }
        }
        catch { Result 0 'Uninstall' $false $_.Exception.Message }
        try { Result 0 'Restore' $true (Restore-Workstation $false) }
        catch { Result 0 'Restore' $false $_.Exception.Message }
    }
    if ($running) { $running.Dispose() }
    $results | Export-Csv (Join-Path $runDirectory 'summary.csv') -NoTypeInformation -Encoding UTF8
    $results | Format-Table Year, Check, Result, Detail -AutoSize -Wrap | Out-String -Width 240 | Tee-Object (Join-Path $runDirectory 'summary.txt') | Write-Host
}
if ($results.Result -contains 'FAIL') { exit 1 }
