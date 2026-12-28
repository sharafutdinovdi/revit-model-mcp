[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$runner = Join-Path $PSScriptRoot 'run-addin-tests.ps1'
$temporary = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
$previousProgramFiles = $env:ProgramFiles
$previousModel = $env:RMM_TEST_MODEL
$previousExitCode = $global:LASTEXITCODE
$cases = @([regex]::Match((Get-Content -LiteralPath $runner -Raw), '(?s)\$expectedTests = @\((.*?)\r?\n\)').Groups[1].Value -split '\r?\n' | Where-Object { $_ } | ForEach-Object { $_.Trim().Trim("'") })
if ($cases.Count -lt 58) { throw 'The list of expected tests was not found.' }
$state = @{ Rows = @(); ExitCode = 0; Arguments = @(); Model = $null }
# One passed row for each expected test, as the test host writes it.
function New-Rows { @($cases | ForEach-Object { @{ Name = $_; Outcome = 'Passed'; Reason = '' } }) }

function Get-CimInstance { return $null }
function dotnet {
    $state.Arguments = @($args)
    $state.Model = $env:RMM_TEST_MODEL
    $directory = $args[[Array]::IndexOf($args, '--results-directory') + 1]
    $filename = $args[[Array]::IndexOf($args, '--report-trx-filename') + 1]
    $results = -join @($state.Rows | ForEach-Object {
            $attributes = "executionId='$([Guid]::NewGuid())' testId='$([Guid]::NewGuid())' testName='$($_.Name)' computerName='PC' duration='00:00:01.0000000' outcome='$($_.Outcome)'"
            if ($_.Reason) { "<UnitTestResult $attributes><Output><DebugTrace>Skipped: $($_.Reason)</DebugTrace></Output></UnitTestResult>" } else { "<UnitTestResult $attributes />" }
        })
    $passed = @($state.Rows | Where-Object { $_.Outcome -eq 'Passed' }).Count
    $failed = @($state.Rows | Where-Object { $_.Outcome -eq 'Failed' }).Count
    $skipped = $state.Rows.Count - $passed - $failed
    Set-Content -LiteralPath (Join-Path $directory $filename) -Encoding UTF8 -Value "<?xml version='1.0' encoding='utf-8'?><TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><Results>$results</Results><ResultSummary outcome='Completed'><Counters total='$($state.Rows.Count)' executed='$($passed + $failed)' passed='$passed' failed='$failed' notExecuted='$skipped' /></ResultSummary></TestRun>"
    $global:LASTEXITCODE = $state.ExitCode
}

try {
    $env:ProgramFiles = Join-Path $temporary 'ProgramFiles'
    $installation = Join-Path $env:ProgramFiles 'Autodesk\Revit 2026'
    New-Item -ItemType Directory -Path $installation -Force | Out-Null
    $model = Join-Path $temporary 'sample.rvt'
    Set-Content -LiteralPath $model -Value ''
    $env:RMM_TEST_MODEL = $model
    $output = Join-Path $temporary 'results'

    $state.Rows = New-Rows
    foreach ($version in @('8.0.0', '10.0.0')) {
        Set-Content -LiteralPath (Join-Path $installation 'RevitAPI.runtimeconfig.json') -Value "{`"runtimeOptions`":{`"frameworks`":[{`"name`":`"Microsoft.NETCore.App`",`"version`":`"$version`"}]}}"
        & $runner -Year 2026 -OutputDirectory $output | Out-Null
        if ($state.Arguments -notcontains "-p:RevitTestRuntimeVersion=$version") { throw "Runtime $version was not selected." }
        if ($state.Model -ne $model) { throw 'The model environment was not passed to the test host.' }
        Write-Output "PASS: installed .NET $version selects the matching test host runtime."
    }

    $scopeBox = 'PlanCaptureDetachesScopeBoxAndPreservesSourceAsync'
    $scopeBoxReason = 'The model needs a door on a level whose first floor plan has a scope box.'
    $far = 'ShowFarWallFromScheduleCompletesWithinThirtySecondsAsync(False, True)'
    function New-Skip([string]$Name, [string]$Reason) { @(New-Rows | Where-Object { $_.Name -ne $Name }) + @{ Name = $Name; Outcome = 'NotExecuted'; Reason = $Reason } }

    $state.Rows = New-Skip $scopeBox $scopeBoxReason
    & $runner -Year 2022 -OutputDirectory $output | Out-Null
    Write-Output 'PASS: an allowed skip passes the runner.'

    foreach ($case in @(
            @{ Detail = 'no test ran'; Rows = @(); Message = '* ran 0 times*' },
            @{ Detail = 'one test is missing'; Rows = @(New-Rows | Where-Object { $_.Name -ne $far }); Message = "*$far ran 0 times*" },
            @{ Detail = 'one test is missing and another ran twice'; Rows = @(New-Rows | Where-Object { $_.Name -ne $far }) + @{ Name = $scopeBox; Outcome = 'Passed' }; Message = "*$far ran 0 times*" },
            @{ Detail = 'a test is not in the list'; Rows = @(New-Rows) + @{ Name = 'NewTestAsync'; Outcome = 'Passed' }; Message = '*NewTestAsync is not in the list*' },
            @{ Detail = 'a listed test is skipped in another year'; Rows = New-Skip $scopeBox $scopeBoxReason; Message = "*$scopeBox is NotExecuted: *$scopeBoxReason*" },
            @{ Detail = 'a listed test is skipped for another reason'; Year = 2022; Rows = New-Skip $scopeBox 'Set RMM_TEST_MODEL'; Message = "*$scopeBox is NotExecuted: *Set RMM_TEST_MODEL*" },
            @{ Detail = 'another test is skipped'; Year = 2022; Rows = New-Skip $far $scopeBoxReason; Message = "*$far is NotExecuted: *" },
            @{ Detail = 'the test host fails'; ExitCode = 1; Rows = @(New-Rows); Message = 'Revit 2026 tests failed (exit 1).*' })) {
        $state.Rows = @($case.Rows)
        $state.ExitCode = [int]$case.ExitCode
        $year = if ($case.Year) { $case.Year } else { 2026 }
        $failure = $null
        try { & $runner -Year $year -OutputDirectory $output | Out-Null } catch { $failure = $_.Exception.Message }
        if (!$failure -or $failure -notlike $case.Message) { throw "Expected a failure because $($case.Detail), got: $failure" }
        Write-Output "PASS: the runner fails when $($case.Detail)."
    }
    if ($env:RMM_TEST_MODEL -ne $model) { throw 'The runner did not restore the model environment.' }
}
finally {
    $env:ProgramFiles = $previousProgramFiles
    $env:RMM_TEST_MODEL = $previousModel
    Remove-Item -LiteralPath $temporary -Recurse -Force -ErrorAction SilentlyContinue
    $global:LASTEXITCODE = $previousExitCode
}
