[CmdletBinding()]
param(
    [ValidateRange(2022, 2027)][int]$Year = 2027,
    [string]$Model = $env:RMM_TEST_MODEL,
    [string]$OutputDirectory = 'C:\Projects\rmm-test\out\tests'
)
$ErrorActionPreference = 'Stop'
# Every test case of the project, one name for each [Arguments] row. Add new cases here.
$expectedTests = @(
    'ShowFarWallFromScheduleCompletesWithinThirtySecondsAsync(False, False)'
    'ShowFarWallFromScheduleCompletesWithinThirtySecondsAsync(True, False)'
    'ShowFarWallFromScheduleCompletesWithinThirtySecondsAsync(False, True)'
    'ShowFarWallFromScheduleCompletesWithinThirtySecondsAsync(True, True)'
    'CatalogLimitAndNameFilterAsync'
    'AggregateMatchesCollectorAsync'
    'QueryPagesHaveNoOverlapAsync'
    'QueryPastEndIsEmptyAsync'
    'QueryParameterFilterMatchesApiAsync'
    'MissingElementReportsSkippedReadAsync'
    'ElementDetailsMatchInstanceAndTypeAsync'
    'WarningGroupsMatchApiAsync'
    'HealthCountsMatchApiAsync'
    'FillCheckAccountsForEveryWallAsync'
    'FamilyAuditDetailAsync(summary)'
    'FamilyAuditDetailAsync(full)'
    'ApiLookupUsesInstalledRevitAssemblyAsync'
    'ListViewsMatchesNonTemplateViewsAsync'
    'ReadersRecoverAfterAnotherDocumentClosesAsync'
    'ClosedFamilyDocumentsDoNotPoisonDocumentIdentityAsync'
    'PlanCaptureDetachesScopeBoxAndPreservesSourceAsync'
    'CreateViewKeepsDefaultTemplateControlledDisplaySettingsAsync'
    'CreateViewAppliesScaleNotControlledByTemplateAsync'
    'ActionCommitsOneNamedEntryAndRollsBackAsync(set-parameter)'
    'ActionCommitsOneNamedEntryAndRollsBackAsync(move)'
    'ActionCommitsOneNamedEntryAndRollsBackAsync(copy)'
    'ActionCommitsOneNamedEntryAndRollsBackAsync(delete)'
    'DeletePreviewOfLevelWithWallsMatchesDeletionAsync'
    'DeleteConfirmationFromOneModelIsRefusedInAnotherAsync'
    'CodeExecution_FullClassUsesHostContextAsync(auto)'
    'CodeExecution_FullClassUsesHostContextAsync(group)'
    'CodeExecution_ProtectsBothDocumentsWithoutConstructorTrackingAsync(group, True, False)'
    'CodeExecution_ProtectsBothDocumentsWithoutConstructorTrackingAsync(group, False, True)'
    'CodeExecution_ProtectsBothDocumentsWithoutConstructorTrackingAsync(group, False, False)'
    'CodeExecution_ProtectsBothDocumentsWithoutConstructorTrackingAsync(auto, True, False)'
    'CodeExecution_ProtectsBothDocumentsWithoutConstructorTrackingAsync(auto, False, True)'
    'CodeExecution_ProtectsBothDocumentsWithoutConstructorTrackingAsync(auto, False, False)'
    'CodeGroup_EditFamilyLoadFamilyUsesConflictOptionsAndHonorsDryRunAsync(True)'
    'CodeGroup_EditFamilyLoadFamilyUsesConflictOptionsAndHonorsDryRunAsync(False)'
    'CodeRollback_ClosesDocumentsCreatedDuringTheCallAsync(True, False)'
    'CodeRollback_ClosesDocumentsCreatedDuringTheCallAsync(False, True)'
    'CodeExecution_RefusesBeforeRunningWhenAnotherDocumentHasAnOpenTransactionAsync(auto, True)'
    'CodeExecution_RefusesBeforeRunningWhenAnotherDocumentHasAnOpenTransactionAsync(auto, False)'
    'CodeExecution_RefusesBeforeRunningWhenAnotherDocumentHasAnOpenTransactionAsync(group, True)'
    'CodeExecution_RefusesBeforeRunningWhenAnotherDocumentHasAnOpenTransactionAsync(group, False)'
    'CodeExecution_TimeLimitStopsEndlessLoopAndRollsBackAsync(auto)'
    'CodeExecution_TimeLimitStopsEndlessLoopAndRollsBackAsync(group)'
    'NewDocumentActivationFailureAccountsForReplacementDocumentAsync(False)'
    'NewDocumentActivationFailureAccountsForReplacementDocumentAsync(True)'
    'NewDocumentSaveFailurePreservesExistingDocumentsAsync(False)'
    'NewDocumentSaveFailurePreservesExistingDocumentsAsync(True)'
    'FamilyEditFailureReportsDocumentClosureAsync(edit)'
    'FamilyEditFailureReportsDocumentClosureAsync(load)'
    'FamilyEditFailureReportsDocumentClosureAsync(closure)'
    'FamilyEditKeepsPreExistingFamilyDocumentOpenAsync'
    'SaveReminder_CancelsQueuedOrRunningJobAndReportsWithoutSaving(False)'
    'SaveReminder_CancelsQueuedOrRunningJobAndReportsWithoutSaving(True)'
    'UpdateSettingsAreReadWithAndWithoutByteOrderMarkAsync(False)'
    'UpdateSettingsAreReadWithAndWithoutByteOrderMarkAsync(True)'
    'SaveReminder_WithoutPendingJobDoesNotAnswer'
)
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
    $trx = New-Object Xml.XmlDocument
    $trx.Load((Resolve-Path -LiteralPath $report).Path)
    $counters = $trx.TestRun.ResultSummary.Counters
    $counters | Format-List
    if ($testExitCode -ne 0) { throw "Revit $Year tests failed (exit $testExitCode). See $report." }
    $rows = @($trx.TestRun.Results.UnitTestResult | Where-Object { $_ })
    $problems = @()
    foreach ($test in $expectedTests) {
        $count = @($rows | Where-Object { $_.testName -ceq $test }).Count
        if ($count -ne 1) { $problems += "$test ran $count times, expected once" }
    }
    foreach ($row in $rows) {
        if ($row.testName -cnotin $expectedTests) { $problems += "$($row.testName) is not in the list of expected tests" }
        if ($row.outcome -eq 'Passed') { continue }
        $reason = if ($row.Output) { $row.Output.InnerText.Trim() } else { 'no reason given' }
        $name = $row.testName -replace '\(.*$', ''
        $allowed = @($allowedSkips | Where-Object { $row.outcome -eq 'NotExecuted' -and $Year -in $_.Years -and $_.Test -eq $name -and $reason.Contains($_.Reason) }).Count
        if ($allowed) { Write-Host "Skipped (allowed): $($row.testName): $reason" }
        else { $problems += "$($row.testName) is $($row.outcome): $reason" }
    }
    if ([int]$counters.failed -ne 0 -or [int]$counters.total -ne $rows.Count) { $problems += "The counters show $($counters.failed) failed and $($counters.total) in total for $($rows.Count) results" }
    if ($problems.Count) { throw "Revit $Year did not pass every expected test:`n$($problems -join "`n")`nSee $report." }
}
finally { $env:RMM_TEST_MODEL = $previousModel }
