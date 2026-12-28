[CmdletBinding()]
param(
    [ValidateRange(2022, 2027)][int]$Year = 2027,
    [string]$Model = $env:RMM_TEST_MODEL,
    [string]$OutputDirectory = 'C:\Projects\rmm-test\out\tests'
)
$ErrorActionPreference = 'Stop'
# Every test case of the project, with each [Arguments] row counted. Raise it when you add a case.
$expectedTests = 58
# A skipped test fails the run unless its name, year and reason are listed here.
$allowedSkips = @(
    @{
        Test = 'PlanCaptureDetachesScopeBoxAndPreservesSourceAsync'
        Years = 2022, 2023
        Reason = 'The model needs a door on a level whose first floor plan has a scope box.'
    }
)
if (Get-CimInstance Win32_Process -Filter "Name='Revit.exe'") {
    throw 'A Revit process is already running. Close it before starting this isolated test run.'
}
if (!$Model) { $Model = "C:\Projects\rmm-test\$Year\Snowdon Towers Sample Architectural.rvt" }
if (!(Test-Path -LiteralPath $Model -PathType Leaf)) { throw "Test model not found: $Model" }
$repository = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repository 'tests\RevitModelMcp.Addin.Tests\RevitModelMcp.Addin.Tests.csproj'
$configuration = 'Release.R' + ($Year - 2000)
$runtimeArguments = @()
if ($Year -ge 2025) {
    $runtimeConfig = Join-Path $env:ProgramFiles "Autodesk\Revit $Year\RevitAPI.runtimeconfig.json"
    if (!(Test-Path -LiteralPath $runtimeConfig -PathType Leaf)) {
        throw "Installed Revit runtime configuration not found: $runtimeConfig"
    }
    $revitRuntime = Get-Content -Raw -LiteralPath $runtimeConfig | ConvertFrom-Json
    $framework = @($revitRuntime.runtimeOptions.frameworks) |
        Where-Object { $_.name -eq 'Microsoft.NETCore.App' } | Select-Object -First 1
    if (!$framework.version) { throw "No Microsoft.NETCore.App runtime specified in $runtimeConfig" }
    $runtimeArguments = @("-p:RevitTestRuntimeVersion=$($framework.version)")
    Write-Host "Running Revit $Year tests with .NET $($framework.version)."
}
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
$previousModel = $env:RMM_TEST_MODEL
try {
    $report = Join-Path $OutputDirectory "addin-$Year.trx"
    if (Test-Path -LiteralPath $report) { Remove-Item -LiteralPath $report }
    $env:RMM_TEST_MODEL = (Resolve-Path -LiteralPath $Model).Path
    & dotnet run --project $project -c $configuration -p:RunRevitTests=true `
        -p:DeployAddin=false -p:PublishAddin=false -p:IsRepackable=false -p:LaunchRevit=false @runtimeArguments `
        -- --report-trx --report-trx-filename "addin-$Year.trx" --results-directory $OutputDirectory
    $testExitCode = $LASTEXITCODE
    if (!(Test-Path $report)) { throw "No TRX report was written: $report" }
    [xml]$trx = Get-Content -Raw $report
    $counters = $trx.TestRun.ResultSummary.Counters
    $counters | Format-List
    if ($testExitCode -ne 0) { throw "Revit $Year tests failed (exit $testExitCode). See $report." }
    $yearSkips = @($allowedSkips | Where-Object { $Year -in $_.Years })
    $refusedSkips = @()
    foreach ($result in @($trx.TestRun.Results.UnitTestResult | Where-Object { $_.outcome -eq 'NotExecuted' })) {
        $reason = if ($result.Output) { $result.Output.InnerText.Trim() } else { 'no reason given' }
        $name = $result.testName -replace '\(.*$', ''
        $allowed = @($yearSkips | Where-Object { $_.Test -eq $name -and $reason.Contains($_.Reason) })
        Write-Host "Skipped$(if ($allowed.Count) { ' (allowed)' }): $($result.testName): $reason"
        if (!$allowed.Count) { $refusedSkips += "$($result.testName): $reason" }
    }
    if ($refusedSkips.Count) {
        throw "Revit $Year skipped $($refusedSkips.Count) tests that must run:`n$($refusedSkips -join "`n")`nSee $report."
    }
    $minimumPassed = $expectedTests - $yearSkips.Count
    if ([int]$counters.failed -ne 0 -or [int]$counters.total -lt $expectedTests -or [int]$counters.passed -lt $minimumPassed) {
        throw "Revit $Year needs $expectedTests tests, at least $minimumPassed passed and none failed. The report has $($counters.total) tests, $($counters.passed) passed and $($counters.failed) failed. See $report."
    }
}
finally { $env:RMM_TEST_MODEL = $previousModel }
