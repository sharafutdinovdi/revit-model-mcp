using System.Diagnostics;
using global::Installer;
using TUnit.Core.Enums;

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

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ServerCheckPrintsTheReasonAndNeverStopsAProcess(bool showMessage)
    {
        var script = InstallerScripts.CheckServerInUseScript(showMessage);
        await Assert.That(script).Contains($"exit {InstallerScripts.ServerInUse}");
        await Assert.That(script).Contains("Write-Output ('Model MCP: ' + $reason");
        await Assert.That(script).Contains("Close Revit and the AI apps that use Model MCP (Claude, ChatGPT, Cursor and so on)");
        await Assert.That(script).Contains("The installed version was not changed.");
        await Assert.That(script).DoesNotContain("Stop-Process");
        await Assert.That(script).DoesNotContain("Kill");
        await Assert.That(script).DoesNotContain("taskkill");
        await Assert.That(script).DoesNotContain("Remove-Item");
    }

    [Test]
    public async Task OnlyTheFullUiServerCheckShowsAMessageBoxWithRetry()
    {
        var message = InstallerScripts.CheckServerInUseScript(true);
        await Assert.That(message).Contains("MessageBox]::Show(");
        await Assert.That(message).Contains("'RetryCancel'");
        await Assert.That(message).Contains($"if ($answer -ne 'Retry') {{ exit {InstallerScripts.ServerInUse} }}");
        await Assert.That(InstallerScripts.CheckServerInUseScript(false)).DoesNotContain("MessageBox");
        await Assert.That(InstallerScripts.ServerInUseMessageCondition).Contains("UILevel=5");
        await Assert.That(InstallerScripts.ServerInUseQuietCondition).Contains("UILevel<5");
    }

    [Test]
    [Arguments(InstallerScripts.ServerInUseMessageCondition)]
    [Arguments(InstallerScripts.ServerInUseQuietCondition)]
    public async Task ServerCheckCoversInstallAndRepairButNotUninstall(string condition)
    {
        await Assert.That(condition).Contains("NOT REMOVE~=\"ALL\"");
        await Assert.That(condition).DoesNotContain("Installed");
        await Assert.That(condition).Contains("RMM_DISABLE_CMD=\"\" OR RMM_DISABLE_CMD=\"#0\"");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ServerCheckPassesTheFolderAsACommentAndFitsTheCommandLine(bool showMessage)
    {
        const string folder = @"[LocalAppDataFolder]Programs\Model MCP\server";
        var arguments = InstallerScripts.CheckServerInUseArguments(showMessage, folder);
        await Assert.That(arguments).Contains($" #<{folder}>\" & ");
        await Assert.That(arguments).Contains(InstallerScripts.Encode(InstallerScripts.CheckServerInUseScript(showMessage)));
        // The folder and the Windows folder are the only properties Windows Installer may resolve.
        await Assert.That(arguments.Replace("[\\[]", string.Empty).Count(character => character == '[')).IsEqualTo(2);
        // A percent sign of its own could pair with one in the folder name.
        await Assert.That(arguments).DoesNotContain("%");
        // cmd.exe accepts 8191 characters; the rest is room for a folder of 260 characters and the resolved paths.
        await Assert.That(arguments.Length).IsLessThan(8191 - 400);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OnlyTheServerInUseCodeStopsTheInstall(bool showMessage)
    {
        var arguments = InstallerScripts.CheckServerInUseArguments(showMessage, @"C:\server");
        await Assert.That(arguments).EndsWith(" & (if errorlevel 23 if not errorlevel 24 exit 23) & exit 0\"");
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task ServerCheckBlocksOnlyAServerThatRunsFromTheTargetFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "O'Brien $HOME \u0418\u043c\u044f  x 100% & 50% ^(y)!");
        var target = Path.Combine(root, "Model MCP", "server");
        var other = Path.Combine(root, "Model MCP", "server-other");
        foreach (var folder in new[] { target, other })
        {
            Directory.CreateDirectory(folder);
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(folder, "revit-model-mcp.exe"));
        }

        try
        {
            using (var elsewhere = StartFakeServer(other))
            {
                try
                {
                    await Assert.That((await RunServerCheck(target)).ExitCode).IsEqualTo(0);
                    await Assert.That((await RunServerCheck(target, pathReadable: false)).ExitCode).IsEqualTo(0);

                    // No write access, as in Program Files without elevation: the server of another user must not block.
                    var server = Path.Combine(target, "revit-model-mcp.exe");
                    var icacls = Path.Combine(Environment.SystemDirectory, "icacls.exe");
                    await Assert.That((await Run(icacls, $"\"{server}\" /deny *S-1-1-0:(WD)")).ExitCode).IsEqualTo(0);
                    var (exitCode, output) = await RunServerCheck(target, pathReadable: false);
                    await Assert.That(exitCode).IsEqualTo(0);
                    await Assert.That(output).Contains("(UnauthorizedAccessException), so it is ignored.");
                    await Assert.That((await Run(icacls, $"\"{server}\" /remove:d *S-1-1-0")).ExitCode).IsEqualTo(0);
                }
                finally { Stop(elsewhere); }
            }

            using (var running = StartFakeServer(target))
            {
                try
                {
                    var (exitCode, output) = await RunServerCheck(target);
                    await Assert.That(exitCode).IsEqualTo(InstallerScripts.ServerInUse);
                    await Assert.That(output).Contains("Model MCP: the Model MCP server is running");
                    await Assert.That(running.HasExited).IsFalse();

                    // The path is not readable, so the sharing violation of the running executable decides.
                    (exitCode, output) = await RunServerCheck(target, pathReadable: false);
                    await Assert.That(exitCode).IsEqualTo(InstallerScripts.ServerInUse);
                    await Assert.That(output).Contains("belong to another signed-in user");

                    // A PowerShell that is missing or fails must not stop the install, even with the server running.
                    await Assert.That((await RunServerCheck(target, Path.Combine(root, "missing.exe"))).ExitCode).IsEqualTo(0);
                    // whoami.exe rejects the PowerShell arguments and returns 1.
                    var failing = Path.Combine(Environment.SystemDirectory, "whoami.exe");
                    await Assert.That((await Run(failing, "-NoProfile")).ExitCode).IsEqualTo(1);
                    await Assert.That((await RunServerCheck(target, failing)).ExitCode).IsEqualTo(0);
                }
                finally { Stop(running); }
            }

            await Assert.That((await RunServerCheck(target)).ExitCode).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(root)!, recursive: true);
        }
    }

    // cmd.exe waits for input while its standard input stays open, as the stdio server does.
    private static Process StartFakeServer(string folder) => Process.Start(
        new ProcessStartInfo(Path.Combine(folder, "revit-model-mcp.exe"), "/d /k")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;

    private static void Stop(Process process)
    {
        process.Kill();
        process.WaitForExit();
    }

    private static Task<(int ExitCode, string Output)> RunServerCheck(
        string folder, string? powerShell = null, bool pathReadable = true)
    {
        powerShell ??= Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        // Windows Installer turns [\[] into an opening bracket before it starts the command.
        var arguments = InstallerScripts.CheckServerInUseArguments(false, folder, powerShell).Replace("[\\[]", "[");
        if (!pathReadable)
        {
            // The same failure as for a process of another user.
            var script = InstallerScripts.CheckServerInUseScript(false);
            arguments = arguments.Replace(InstallerScripts.Encode(script),
                InstallerScripts.Encode(script.Replace("$process.MainModule.FileName", "throw 'Access is denied'")));
        }

        return Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments);
    }

    private static async Task<(int ExitCode, string Output)> Run(string program, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true
        })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output);
    }
}
