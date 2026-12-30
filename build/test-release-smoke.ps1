# Stops a release check before each of its changes and tests that the next start puts everything back.
# Revit, Windows Installer, netsh, the registry and the scheduler are replaced, so nothing on this computer changes.
[CmdletBinding()]
param([string]$Script = (Join-Path $PSScriptRoot 'release-smoke.ps1'), [string]$Folder, [int]$StopAt, [ValidateSet('', 'Started', 'Unregistered', 'Registered')][string]$StopInstall = '')
$ErrorActionPreference = 'Stop'
$child = !!$Folder
if (!$child) { $Folder = Join-Path ([IO.Path]::GetTempPath()) ('release-smoke-' + [guid]::NewGuid().ToString('N')) }
$world = @{ Step = 0; InstallCode = 0; UninstallCode = 0; Suspended = $false; Installer = $null; FailCopy = $false; FailTask = $false; Documents = Join-Path $Folder 'user/documents' }
$previous = $env:LOCALAPPDATA, $env:APPDATA
$env:LOCALAPPDATA = Join-Path $Folder 'user/local'
$env:APPDATA = Join-Path $Folder 'user/roaming'
$products = Join-Path $Folder 'products.txt'
$reservations = Join-Path $Folder 'reservations.txt'
$package = Join-Path $Folder 'RevitModelMcp-1.0.0-SingleUser.msi'
$checkedProduct = '{11111111-1111-1111-1111-111111111111}'
$otherProduct = '{22222222-2222-2222-2222-222222222222}'
$addins = Join-Path $env:APPDATA 'Autodesk/Revit/Addins'
$data = Join-Path $env:LOCALAPPDATA 'RevitModelMcp'
$program = Join-Path $env:LOCALAPPDATA 'Programs/Model MCP/server/server.exe'
# The part that starts Revit needs the Windows account name.
$startsRevit = $env:OS -eq 'Windows_NT' -or $Script -ne (Join-Path $PSScriptRoot 'release-smoke.ps1')

function Step { $world.Step++; if ($StopAt -and $world.Step -eq $StopAt) { [Environment]::Exit(9) } }
function Remove-Item { Step; Microsoft.PowerShell.Management\Remove-Item @args }
function New-Item { Step; Microsoft.PowerShell.Management\New-Item @args }
function Test-Path {
    if ("$args" -like '*Revit.exe*') { return $startsRevit }
    # These checks come right before a rename and before the journal is replaced.
    if ("$args" -like '*InProgress') { return $world.Suspended }
    if ($args -contains 'Container' -or "$args" -like '*state.json') { Step }
    Microsoft.PowerShell.Management\Test-Path @args
}
function Copy-Item { if ($world.FailCopy) { throw 'The disk is full.' }; Microsoft.PowerShell.Management\Copy-Item @args }
function Get-CimInstance { if ($world.Installer) { $world.Installer } }
function Get-Process { if ($args[0] -ne 'Revit') { Microsoft.PowerShell.Management\Get-Process @args } }
function Get-ItemProperty {
    if ("$args" -like '*User Shell Folders*') { return [pscustomobject]@{ Personal = $world.Documents } }
    Get-Content $products | Where-Object { $_ } | ForEach-Object { [pscustomobject]@{ DisplayName = 'Model MCP'; PSChildName = $_ } }
}
function New-Object {
    if ($args -contains 'WindowsInstaller.Installer') { return [TestInstaller]::new() }
    Microsoft.PowerShell.Utility\New-Object @args
}
function Install-Files([string]$Text) {
    foreach ($year in 2022..2027) {
        [void][IO.Directory]::CreateDirectory("$addins/$year/RevitModelMcp")
        Set-Content "$addins/$year/RevitModelMcp/RevitModelMcp.dll" $Text
        Step
        Set-Content "$addins/$year/RevitModelMcp.addin" $Text
    }
    [void][IO.Directory]::CreateDirectory((Split-Path $program))
    Set-Content $program $Text
}
function Start-Process {
    param($FilePath, $ArgumentList, [switch]$PassThru, [switch]$Wait)
    Step
    $code = 0
    if ($StopInstall -eq 'Started') { [Environment]::Exit(9) }
    if ($ArgumentList -like '/i*' -and $world.InstallCode) { $code = $world.InstallCode }
    elseif ($ArgumentList -like '/i*') {
        Install-Files 'checked package'
        if ($StopInstall -eq 'Unregistered') { [Environment]::Exit(9) }
        Add-Content $products $checkedProduct
        if ($StopInstall -eq 'Registered') { [Environment]::Exit(9) }
    }
    elseif ($world.UninstallCode) { $code = $world.UninstallCode }
    else {
        if ($ArgumentList -notlike "/x $checkedProduct *") { throw "Wrong product: $ArgumentList" }
        foreach ($year in 2022..2027) { foreach ($name in 'RevitModelMcp/RevitModelMcp.dll', 'RevitModelMcp.addin') { [IO.File]::Delete("$addins/$year/$name") } }
        Step
        [IO.File]::Delete($program)
        Set-Content $products @(Get-Content $products | Where-Object { $_ -ne $checkedProduct })
    }
    Step
    [pscustomobject]@{ ExitCode = $code }
}
function netsh {
    Step
    $url = ($args | Where-Object { $_ -like 'url=*' }).Substring(4)
    $lines = @(Get-Content $reservations | Where-Object { $_ })
    if ($args[1] -eq 'show') { $lines | Where-Object { $_ -like "$url *" } }
    elseif ($args[1] -eq 'add') { Add-Content $reservations "$url $(($args | Where-Object { $_ -like 'user=*' }).Substring(5))" }
    else { Set-Content $reservations @($lines | Where-Object { $_ -notlike "$url *" }) }
    $global:LASTEXITCODE = 0
}
function icacls { Step; $global:LASTEXITCODE = 0 }
function New-ScheduledTaskAction { 'action' }
function New-ScheduledTaskPrincipal { 'principal' }
function Register-ScheduledTask { Step }
function Unregister-ScheduledTask {
    Step
    if ($world.FailTask) { throw 'The scheduler is not available.' }
    Write-Error -Message 'No task with this name.' -Category ObjectNotFound -ErrorAction $(if ($args -contains 'Stop') { 'Stop' } else { 'SilentlyContinue' })
}
function Stop-ScheduledTask { }
# Revit "starts", uses the data of the check, turns read-only on and records it as the driver does, and fails.
function Start-ScheduledTask { foreach ($name in 'RevitModelMcp', 'RevitModelMcp-release-check') { Set-Content (Join-Path $env:LOCALAPPDATA "$name/read-only") 'chat' }; [void][IO.Directory]::CreateDirectory((Join-Path $data 'tools-v2')); throw 'Revit is not started in this test.' }

function Invoke-Smoke {
    $table = if ($args.Count) { & $Script -Restore -OutputDirectory (Join-Path $Folder 'reports') 6>&1 | Out-String }
    else { & $Script -Msi $package -Years 2026 -ModelDirectory (Join-Path $Folder 'models') -OutputDirectory (Join-Path $Folder 'reports') 6>&1 | Out-String }
    # The table can break a long detail into lines; the CSV has it whole.
    $summary = Get-ChildItem (Join-Path $Folder 'reports') -Filter summary.csv -Recurse | Sort-Object LastWriteTime | Select-Object -Last 1
    "$table`n$(Get-Content -LiteralPath $summary.FullName -Raw)"
}
function Reset-User {
    if ([IO.Directory]::Exists($Folder)) { [IO.Directory]::Delete($Folder, $true) }
    foreach ($directory in "$data/tools", "$addins/2024/RevitModelMcp", "$addins/2026/RevitModelMcp", (Split-Path $program), "$Folder/user/documents/RevitModelMcp/Logs", "$Folder/models/2026") { [void][IO.Directory]::CreateDirectory($directory) }
    foreach ($file in "$data/settings.json", "$data/tools/mine.json", "$addins/2024/RevitModelMcp.addin", "$addins/2024/RevitModelMcp/mine.dll",
        "$addins/2026/RevitModelMcp.addin", "$addins/2026/RevitModelMcp/RevitModelMcp.dll", "$addins/2026/Other.addin", $program, "$Folder/user/documents/RevitModelMcp/Logs/old.log",
        "$Folder/models/2026/model.rvt", $package) { Set-Content $file "user $file" }
    Set-Content $products ''
    Set-Content $reservations 'http://127.0.0.1:1/ someone'
}
# Every folder and file of the user, with the content.
function Get-Snapshot {
    $lines = Get-ChildItem (Join-Path $Folder 'user') -Recurse -Force | ForEach-Object { "$($_.FullName)|$(if (!$_.PSIsContainer) { Get-Content -LiteralPath $_.FullName -Raw })" }
    (@($lines) + @(Get-Content $products, $reservations | Where-Object { $_ }) | Sort-Object) -join "`n"
}
function Assert-Same([string]$Case, [string]$Expected, [string]$Output) {
    $actual = Get-Snapshot
    if ($actual -cne $Expected) {
        $difference = Compare-Object ($Expected -split "`n") ($actual -split "`n") | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }
        throw "$Case changed the files of the user:`n$($difference -join "`n")`n$Output"
    }
}
function Assert([bool]$Condition, [string]$Text) { if (!$Condition) { throw $Text } }

Add-Type -TypeDefinition @"
public class TestInstaller {
    public TestInstaller OpenDatabase(string path, int mode) { return this; }
    public TestInstaller OpenView(string query) { return this; }
    public void Execute() { }
    public TestInstaller Fetch() { return this; }
    [System.Runtime.CompilerServices.IndexerName("StringData")] public string this[int field] { get { return "$checkedProduct"; } }
    public void Close() { }
}
"@

if ($child) { [void](Invoke-Smoke); [Environment]::Exit(0) }
try {
    Reset-User
    $before = Get-Snapshot
    $output = Invoke-Smoke
    Assert ($output -match 'Uninstall PASS' -and $output -match 'Restore\s+PASS') "The complete run did not clean up: $output"
    Assert-Same 'A complete run' $before $output
    $steps = $world.Step
    Write-Output 'PASS: a complete run leaves everything as before.'

    $shell = (Microsoft.PowerShell.Management\Get-Process -Id $PID).Path
    foreach ($stop in 1..$steps) {
        Reset-User
        & $shell -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Script $Script -Folder $Folder -StopAt $stop | Out-Null
        Assert ($LASTEXITCODE -eq 9) "The check was not stopped at step $stop of ${steps}: exit $LASTEXITCODE."
        $output = Invoke-Smoke restore
        Assert ($output -match 'Recovery PASS') "Restoring after stop $stop failed: $output"
        # Files that the stopped check left half written are renamed, not deleted.
        $kept = @(Get-ChildItem (Join-Path $Folder 'user') -Recurse -Force -Filter '*.release-check-kept-*' | Sort-Object { $_.FullName.Length } -Descending)
        foreach ($item in $kept) {
            Microsoft.PowerShell.Management\Remove-Item -LiteralPath $item.FullName -Recurse -Force
            $parent = Split-Path $item.FullName
            if (!@(Get-ChildItem $parent -Force).Count) { Microsoft.PowerShell.Management\Remove-Item -LiteralPath $parent -Force }
        }
        Assert-Same "Stop $stop of $steps" $before $output
    }
    Write-Output "PASS: a check stopped before any of its $steps changes is undone by the next start."

    Reset-User
    $world.UninstallCode = 1618
    $output = Invoke-Smoke
    Assert ($output -match 'Uninstall FAIL' -and $output -match 'Restore\s+FAIL') "A failed uninstall was accepted: $output"
    Assert ((Get-Content "$data/settings.json") -like 'user *') 'A failed uninstall kept the settings away from the user.'
    Set-Content "$data/settings.json" 'changed later'
    $world.UninstallCode = 0
    $output = Invoke-Smoke restore
    Assert ((Get-Content "$data/settings.json") -eq 'changed later') 'The second restore replaced settings that were already back.'
    Set-Content "$data/settings.json" "user $data/settings.json"
    Assert-Same 'A failed uninstall' $before $output
    Write-Output 'PASS: a failed step is repeated alone.'

    Reset-User
    & $shell -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Script $Script -Folder $Folder -StopInstall Unregistered | Out-Null
    Assert ($LASTEXITCODE -eq 9) 'The check was not stopped during the installation.'
    $world.Suspended = $true
    $output = Invoke-Smoke restore
    Assert ($output -match 'unfinished installation') "An unfinished installation was accepted: $output"
    Assert (!(Test-Path "$data/settings.json")) 'The settings of the user returned during an unfinished installation.'
    Assert (Test-Path "$Folder/user/documents/RevitModelMcp/Logs/old.log") 'An unfinished installation kept the logs away from the user.'
    Assert ((Get-Content "$addins/2026/RevitModelMcp.addin") -eq 'checked package') 'The add-in of the user returned during an unfinished installation.'
    $world.Suspended = $false
    $output = Invoke-Smoke restore
    Assert ($output -match 'Recovery PASS' -and (Get-Content "$addins/2026/RevitModelMcp.addin") -like 'user *' -and (Get-Content "$data/settings.json") -like 'user *') "The add-in or the settings of the user are not back: $output"
    Write-Output 'PASS: add-ins and settings return only after an unfinished installation is gone.'

    Reset-User
    & $shell -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Script $Script -Folder $Folder -StopInstall Started | Out-Null
    Assert ($LASTEXITCODE -eq 9) 'The check was not stopped at the start of the installer.'
    foreach ($installer in [pscustomobject]@{ CommandLine = "msiexec.exe /i `"$package`" /qn"; SessionId = 1 }, [pscustomobject]@{ CommandLine = $null; SessionId = 1 }) {
        $world.Installer = $installer
        $output = Invoke-Smoke restore
        Assert ($output -match 'still running' -and $output -match 'Not back yet: settings, tools and read-only state; add-ins and programs\.' -and $output -match 'After the installer ends, run the script with -Restore again') "A running installer was not reported clearly: $output"
        Assert (!(Test-Path "$addins/2026/RevitModelMcp.addin")) 'The add-in of the user returned while the installer was running.'
        Assert (!(Test-Path "$data/settings.json")) 'The settings of the user returned while the installer was running.'
    }
    # The installer finishes after the refusal. The installer of another program does not matter.
    Install-Files 'checked package'
    Set-Content "$data/settings.json" 'written by the installer'
    Add-Content $products $checkedProduct
    $world.Installer = [pscustomobject]@{ CommandLine = 'msiexec.exe /i other.msi'; SessionId = 1 }
    # The restore uses the paths in the journal, so it does not need the Documents folder of today.
    $world.Documents = $null
    $output = Invoke-Smoke restore
    $world.Installer = $null
    $world.Documents = Join-Path $Folder 'user/documents'
    # The settings of the installer are renamed, because after a stop they can also be from the user.
    Get-ChildItem (Split-Path $data) -Filter 'RevitModelMcp.release-check-kept-*' | Microsoft.PowerShell.Management\Remove-Item -Recurse -Force
    Assert-Same 'An installer that ended after the check stopped' $before $output
    Write-Output 'PASS: add-ins and settings return only after the started installer ends.'

    Reset-User
    $world.InstallCode = 1603
    $output = Invoke-Smoke
    $world.InstallCode = 0
    Assert ($output -match 'MSI install failed: 1603' -and $output -match 'Uninstall PASS') "A failed installation was reported wrongly: $output"
    Assert-Same 'A failed installation' $before $output
    Write-Output 'PASS: a failed installation needs no uninstall.'

    foreach ($folderCreated in $true, $false) {
        Reset-User
        [IO.Directory]::Delete($data, $true)
        & $shell -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Script $Script -Folder $Folder -StopInstall Registered | Out-Null
        Set-Content "$data/read-only" 'ribbon'
        $world.FailCopy = $true
        $output = Invoke-Smoke restore
        $world.FailCopy = $false
        Assert ($output -match 'The disk is full' -and !(Test-Path "$data/read-only")) "The lock copy was not interrupted: $output"
        if (!$folderCreated) { [IO.Directory]::Delete($data) }
        $output = Invoke-Smoke restore
        Assert ($output -match 'Recovery PASS' -and (Get-Content "$data/read-only") -eq 'ribbon') "Read-only was lost after an interrupted copy: $output"
    }
    Write-Output 'PASS: an interrupted copy of the read-only lock is finished by the next restore.'

    if ($startsRevit) {
        Reset-User
        $world.FailTask = $true
        $output = Invoke-Smoke
        $world.FailTask = $false
        Assert ($output -match 'Restore\s+FAIL' -and $output -match 'scheduler is not available') "A task that stayed was not reported: $output"
        $output = Invoke-Smoke restore
        Assert-Same 'A failed task removal' $before $output
        Write-Output 'PASS: a scheduled task that could not be deleted is deleted by the next restore.'
    }

    Reset-User
    $other = [IO.File]::Open("$data-release-check.lock", 'Create', 'ReadWrite', 'None')
    $output = Invoke-Smoke
    $other.Dispose()
    [IO.File]::Delete("$data-release-check.lock")
    Assert ($output -match 'Another release check is running') "Two checks ran at the same time: $output"
    Assert-Same 'A second check' $before $output
    foreach ($place in "$Folder/user/documents/RevitModelMcp/Logs/reports", $data, "$data-release-check/reports") {
        $message = try { & $Script -Msi $package -ModelDirectory (Join-Path $Folder 'models') -OutputDirectory $place 6>&1 | Out-String } catch { $_.Exception.Message }
        Assert ($message -like 'Choose an -OutputDirectory outside *') "A report folder that the check moves was accepted: $message"
        Assert-Same 'A refused report folder' $before $message
    }
    Write-Output 'PASS: a second check and a report inside a moved folder are refused.'

    Reset-User
    Set-Content "$data/read-only" 'ribbon'
    $locked = Get-Snapshot
    $output = Invoke-Smoke
    Assert ($output -match 'Read-only is on') "The check started while read-only was on: $output"
    Assert-Same 'A start with read-only on' $locked $output
    Write-Output 'PASS: the check does not start while read-only is on.'

    Reset-User
    & $shell -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Script $Script -Folder $Folder -StopInstall Registered | Out-Null
    Assert ($LASTEXITCODE -eq 9) 'The check was not stopped after the installation.'
    Install-Files 'installed by the user later'
    Set-Content $products $otherProduct
    Set-Content "$data/read-only" 'ribbon'
    $output = Invoke-Smoke restore
    Assert ((Get-Content $products) -eq $otherProduct) 'The product of the user was removed.'
    Assert ((Get-Content "$addins/2026/RevitModelMcp/RevitModelMcp.dll") -eq 'installed by the user later') 'The later installation of the user was replaced.'
    Assert ((Get-Content "$data/read-only") -eq 'ribbon') 'Read-only that the user turned on was turned off.'
    Assert (Test-Path "$data/tools/mine.json") 'The tools of the user are not back.'
    Assert (@(Get-ChildItem "$addins/2026" -Filter 'RevitModelMcp.addin.release-check-kept-*').Count -eq 1) 'The earlier add-in of the user was deleted.'
    Write-Output 'PASS: a later installation and read-only lock of the user stay.'
}
finally {
    $env:LOCALAPPDATA, $env:APPDATA = $previous
    if ([IO.Directory]::Exists($Folder)) { [IO.Directory]::Delete($Folder, $true) }
}
# The checks that were stopped on purpose leave their own exit code behind.
exit 0
