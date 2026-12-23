using global::Installer;

namespace RevitModelMcp.Core.Tests.InstallerLogic;

public sealed class InstallerScriptsTests
{
    [Test]
    public async Task ReadOnlyClearRemovesBothInstallerOwnedValues()
    {
        var script = InstallerScripts.ClearMsiReadOnlyScript;
        await Assert.That(script).Contains(@"Software\Policies\RevitModelMcp");
        await Assert.That(script).Contains(@"Software\RevitModelMcp\MsiPolicy");
        await Assert.That(script).Contains("DeleteValue('ReadOnly'");
        await Assert.That(script).DoesNotContain("ExecuteCode");
    }

    [Test]
    public async Task ReadOnlyClearOpensTheNativeRegistryViewAndFailsLoudly()
    {
        var script = InstallerScripts.ClearMsiReadOnlyScript;
        await Assert.That(script).Contains("OpenBaseKey('LocalMachine', 'Registry64')");
        await Assert.That(script).Contains("$ErrorActionPreference = 'Stop'");
        await Assert.That(script).DoesNotContain("SilentlyContinue");
        await Assert.That(script).Contains("Model MCP: ");
        await Assert.That(script).Contains("exit 1");
    }

    [Test]
    public async Task ReadOnlyClearOnlyRunsOnMaintenanceForAValueTheInstallerOwns()
    {
        var condition = InstallerScripts.ClearMsiReadOnlyCondition;
        await Assert.That(condition).Contains("READONLY=\"0\"");
        await Assert.That(condition).Contains("RMM_REMEMBERED_READONLY<>\"\"");
        await Assert.That(condition).Contains("Installed");
        await Assert.That(condition).Contains("NOT REMOVE~=\"ALL\"");
    }

    [Test]
    [Arguments(InstallerScripts.FolderIsLink, "link or not a folder", "rd /s /q")]
    [Arguments(InstallerScripts.FolderWrongOwner, "owned by an account other than Administrators or SYSTEM", "takeown /a /f")]
    [Arguments(22, "could not be checked (error 22)", "run the installer again")]
    public async Task FolderRefusalNamesTheReasonAndTheRemedy(int exitCode, string reason, string remedy)
    {
        var text = InstallerScripts.FolderRefusal(exitCode);
        await Assert.That(text).IsNotNull();
        await Assert.That(text!).Contains(@"%ProgramData%\RevitModelMcp");
        await Assert.That(text).Contains(reason);
        await Assert.That(text).Contains(remedy);
    }

    private const string DefaultPrefix = "http://127.0.0.1:53110/";
    private const string PreviousPrefix = "http://127.0.0.1:53111/";
    private const string ExplicitPrefix = "http://127.0.0.1:53112/";

    [Test]
    [Arguments("fresh install", "", "", "", null, false)]
    [Arguments("fresh opt-in", "1", "", "", DefaultPrefix, true)]
    [Arguments("fresh opt-in with a prefix", "1", ExplicitPrefix, "", ExplicitPrefix, true)]
    [Arguments("silent upgrade", "", "", PreviousPrefix, PreviousPrefix, false)]
    [Arguments("upgrade that opts out", "0", "", PreviousPrefix, null, false)]
    [Arguments("upgrade with another prefix", "", ExplicitPrefix, PreviousPrefix, ExplicitPrefix, true)]
    [Arguments("upgrade that opts in again", "1", "", PreviousPrefix, PreviousPrefix, false)]
    [Arguments("upgrade without a reservation", "", "", "", null, false)]
    public async Task HttpReservationFollowsExplicitThenPreviousProperties(string scenario, string enabled, string prefix,
        string previous, string? reserved, bool failureStopsInstall)
    {
        var steps = InstallerScripts.HttpPropertySteps;
        foreach (var order in new[] { steps, Enumerable.Reverse(steps).ToArray() })
        {
            var properties = new Dictionary<string, string>
            {
                ["HTTP_ENABLED"] = enabled,
                ["HTTP_URL_PREFIX"] = prefix,
                ["HTTP_PREVIOUS_PREFIX"] = previous
            };
            foreach (var step in order)
                if (Holds(step.Condition, properties))
                    properties[step.Property] = step.Value.Replace("[HTTP_PREVIOUS_PREFIX]", previous);
            var installs = Holds(InstallerScripts.HttpInstallCondition, properties);
            if (installs) properties["HTTP_OWNED_PREFIX"] = properties["HTTP_URL_PREFIX"];

            await Assert.That(installs ? properties["HTTP_OWNED_PREFIX"] : null).IsEqualTo(reserved).Because(scenario);
            await Assert.That(Holds(InstallerScripts.RegisterHttpUrlAclCondition, properties)).IsEqualTo(failureStopsInstall);
            await Assert.That(Holds(InstallerScripts.RestoreHttpUrlAclCondition, properties))
                .IsEqualTo(reserved is not null && !failureStopsInstall);
        }
    }

    [Test]
    [Arguments("Installed", "1")]
    [Arguments("REMOVE", "ALL")]
    public async Task MaintenanceAndUninstallNeverReserveAnHttpPrefix(string property, string value)
    {
        var properties = new Dictionary<string, string>
        {
            ["HTTP_ENABLED"] = "1",
            ["HTTP_OWNED_PREFIX"] = PreviousPrefix,
            [property] = value
        };
        await Assert.That(Holds(InstallerScripts.RegisterHttpUrlAclCondition, properties)).IsFalse();
        await Assert.That(Holds(InstallerScripts.RestoreHttpUrlAclCondition, properties)).IsFalse();
    }

    /// <summary>Evaluates the part of the MSI condition syntax these conditions use: AND, NOT, =, ~= and &lt;&gt;.</summary>
    private static bool Holds(string condition, Dictionary<string, string> properties) =>
        condition.Split(" AND ").All(term =>
        {
            var negated = term.StartsWith("NOT ", StringComparison.Ordinal);
            var match = System.Text.RegularExpressions.Regex.Match(negated ? term[4..] : term,
                "^(?<left>\\w+)((?<operator>~=|=|<>)(?<right>\\w+|\"[^\"]*\"))?$");
            if (!match.Success) throw new ArgumentException($"Unsupported condition term: {term}");
            string Value(string operand) => operand.StartsWith('"')
                ? operand.Trim('"') : properties.GetValueOrDefault(operand, string.Empty);
            var left = Value(match.Groups["left"].Value);
            var right = Value(match.Groups["right"].Value);
            return negated != match.Groups["operator"].Value switch
            {
                "=" => left == right,
                "~=" => string.Equals(left, right, StringComparison.OrdinalIgnoreCase),
                "<>" => left != right,
                _ => left.Length > 0
            };
        });

    [Test]
    public async Task GoodFolderHasNoRefusal() =>
        await Assert.That(InstallerScripts.FolderRefusal(InstallerScripts.FolderOk)).IsNull();

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CheckScriptPrintsTheReasonAndExitsWithItsCode(bool showMessage)
    {
        var script = InstallerScripts.CheckProgramDataFolderScript(showMessage);
        await Assert.That(script).Contains($"exit {InstallerScripts.FolderIsLink}");
        await Assert.That(script).Contains($"exit {InstallerScripts.FolderWrongOwner}");
        await Assert.That(script).Contains($"exit {InstallerScripts.FolderUnchecked}");
        await Assert.That(script).Contains("Write-Output ('Model MCP: ' + $reason)");
        await Assert.That(script).Contains("link or not a folder");
        await Assert.That(script).Contains("owned by an account other than Administrators or SYSTEM");
        await Assert.That(script).Contains("takeown /a /f \"%ProgramData%\\RevitModelMcp\"");
        await Assert.That(script).Contains("ReparsePoint");
        await Assert.That(script).Contains("S-1-5-32-544");
        await Assert.That(script).Contains("S-1-5-18");
        await Assert.That(script).DoesNotContain("Set-Acl");
        await Assert.That(script).DoesNotContain("Remove-Item");
        await Assert.That(script).DoesNotContain("vbscript");
    }

    [Test]
    public async Task OnlyTheInteractiveCheckShowsAMessageBox()
    {
        await Assert.That(InstallerScripts.CheckProgramDataFolderScript(true)).Contains("MessageBox]::Show($reason");
        await Assert.That(InstallerScripts.CheckProgramDataFolderScript(false)).DoesNotContain("MessageBox");
    }

    [Test]
    public async Task CheckScriptSurvivesEncodingForTheCommandLine()
    {
        var script = InstallerScripts.CheckProgramDataFolderScript(false);
        var decoded = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(InstallerScripts.Encode(script)));
        await Assert.That(decoded).IsEqualTo(script);
    }

    [Test]
    public async Task UninstallCleanupKeepsAnythingTheInstallerDidNotWrite()
    {
        var script = InstallerScripts.RemoveProgramDataFolderScript;
        await Assert.That(script).Contains("'updateCheck', 'updateMode'");
        await Assert.That(script).Contains("[System.IO.Directory]::Delete($directory)");
        await Assert.That(script).Contains("ReparsePoint");
        await Assert.That(script).DoesNotContain("-Recurse");
        await Assert.That(script).DoesNotContain("policy.json");
    }
}
