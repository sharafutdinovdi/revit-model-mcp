using System.Text;

namespace Installer;

/// <summary>
///     Script text the installers run: the MultiUser maintenance and uninstall paths of the policy values and of
///     %ProgramData%\RevitModelMcp, and the running server check of both packages. It has no WixSharp dependency so
///     the Core tests can compile and check it.
/// </summary>
static class InstallerScripts
{
    /// <summary>PowerShell exit codes of <see cref="CheckProgramDataFolderScript"/>.</summary>
    public const int FolderOk = 0, FolderIsLink = 20, FolderWrongOwner = 21, FolderUnchecked = 22;

    const string UncheckedPrefix = @"%ProgramData%\RevitModelMcp could not be checked (";
    const string UncheckedSuffix = "). Make sure the folder is readable by Administrators and run the installer again.";

    /// <summary>
    ///     Removes the ReadOnly value the installer wrote (policy key and its own marker). It runs only when
    ///     READONLY=0 is given on a maintenance run and the marker says the installer owns the value, so a value that
    ///     Group Policy or Intune set is never touched. An upgrade drops the value with the old component instead.
    /// </summary>
    public const string ClearMsiReadOnlyScript =
        "$ErrorActionPreference = 'Stop'; " +
        "try { $hklm = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64'); " +
        "foreach ($subKey in 'Software\\Policies\\RevitModelMcp', 'Software\\RevitModelMcp\\MsiPolicy') { " +
        "$key = $hklm.OpenSubKey($subKey, $true); " +
        "if ($key) { try { $key.DeleteValue('ReadOnly', $false) } finally { $key.Dispose() } } } } " +
        "catch { Write-Output ('Model MCP: could not clear the ReadOnly policy value: ' + $_.Exception.Message); exit 1 }; ";

    /// <summary>The MSI condition of the ReadOnly clearing action: maintenance or repair, READONLY=0, value owned by the installer.</summary>
    public const string ClearMsiReadOnlyCondition =
        "READONLY=\"0\" AND RMM_REMEMBERED_READONLY<>\"\" AND Installed AND NOT REMOVE~=\"ALL\"";

    /// <summary>
    ///     Uninstall cleanup: deletes settings.json only when it holds nothing but the keys the installer writes
    ///     (updateCheck, updateMode), then deletes the folder only when it is empty. policy.json, logs or any other
    ///     file keeps the folder. Never recursive, never through a link.
    /// </summary>
    public const string RemoveProgramDataFolderScript =
        "$ErrorActionPreference = 'SilentlyContinue'; " +
        "$directory = Join-Path $env:ProgramData 'RevitModelMcp'; " +
        "$item = Get-Item -LiteralPath $directory -Force; " +
        "if ($item -and $item.PSIsContainer -and -not ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) { " +
        "$path = Join-Path $directory 'settings.json'; " +
        "if (Test-Path -LiteralPath $path -PathType Leaf) { " +
        "$settings = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json; " +
        "if ($settings) { $foreign = @($settings.PSObject.Properties.Name | Where-Object { $_ -notin 'updateCheck', 'updateMode' }); " +
        "if ($foreign.Count -eq 0) { Remove-Item -LiteralPath $path -Force } } }; " +
        "if (-not @(Get-ChildItem -LiteralPath $directory -Force).Count) { [System.IO.Directory]::Delete($directory) } " +
        "}; exit 0";

    static string Quoted(string text) => "'" + text.Replace("'", "''") + "'";

    public static string Encode(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    /// <summary>The reason shown for a folder check exit code, or null when the folder is fine.</summary>
    public static string? FolderRefusal(int exitCode) => exitCode switch
    {
        FolderOk => null,
        FolderIsLink =>
            @"%ProgramData%\RevitModelMcp is a link or not a folder, so the installer will not write policy and settings into it. " +
            @"Delete it (rd /s /q ""%ProgramData%\RevitModelMcp"") and run the installer again.",
        FolderWrongOwner =>
            @"%ProgramData%\RevitModelMcp is owned by an account other than Administrators or SYSTEM, so the installer will not write policy and settings into it. " +
            @"Run this in an elevated prompt: takeown /a /f ""%ProgramData%\RevitModelMcp"" (or delete the folder), then run the installer again.",
        _ => UncheckedPrefix + "error " + exitCode + UncheckedSuffix
    };

    /// <summary>
    ///     Check only, no change: the same test the elevated ensure script applies. A good or missing folder exits 0.
    ///     A refusal prints "Model MCP: &lt;reason&gt;" and exits with its own code (20 link, 21 wrong owner, 22 not checkable),
    ///     so WixQuietExec copies the sentence to the MSI log. With <paramref name="showMessage"/> the same text also goes
    ///     to a message box, for the interactive install that runs in the user's session.
    /// </summary>
    public static string CheckProgramDataFolderScript(bool showMessage)
    {
        string Refuse(string reasonExpression, int exitCode) =>
            $"$reason = {reasonExpression}; Write-Output ('Model MCP: ' + $reason); " +
            (showMessage
                ? "Add-Type -AssemblyName System.Windows.Forms; [void][System.Windows.Forms.MessageBox]::Show($reason, 'Model MCP installer', 'OK', 'Error'); "
                : string.Empty) +
            $"exit {exitCode}";
        return
            "$ErrorActionPreference = 'Stop'; " +
            "try { " +
            "$directory = Join-Path $env:ProgramData 'RevitModelMcp'; " +
            "$admins = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'; " +
            "$system = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'; " +
            "if (-not (Test-Path -LiteralPath $directory)) { exit 0 }; " +
            "$item = Get-Item -LiteralPath $directory -Force; " +
            "if (-not $item.PSIsContainer -or ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) { " +
            Refuse(Quoted(FolderRefusal(FolderIsLink)!), FolderIsLink) + " }; " +
            "$owner = (Get-Acl -LiteralPath $directory).GetOwner([System.Security.Principal.SecurityIdentifier]); " +
            "if ($owner.Value -ne $admins.Value -and $owner.Value -ne $system.Value) { " +
            Refuse(Quoted(FolderRefusal(FolderWrongOwner)!), FolderWrongOwner) + " }; " +
            "exit 0 " +
            "} catch { " +
            Refuse($"{Quoted(UncheckedPrefix)} + $_.Exception.GetType().Name + {Quoted(UncheckedSuffix)}", FolderUnchecked) + " }";
    }

    /// <summary>PowerShell exit code of <see cref="CheckServerInUseScript"/> when the server to replace is running.</summary>
    public const int ServerInUse = 23;

    /// <summary>Property with the "Prevent access to the command prompt" policy value. It is empty or #0 when cmd.exe is allowed.</summary>
    public const string CommandPromptPolicyProperty = "RMM_DISABLE_CMD";

    /// <summary>
    ///     Install, upgrade and repair. Uninstall keeps the standard Windows Installer handling of files in use.
    ///     Where policy disables cmd.exe the check is skipped: it would wait for a key press that never comes.
    /// </summary>
    const string ServerCheckApplies =
        "NOT REMOVE~=\"ALL\" AND (" + CommandPromptPolicyProperty + "=\"\" OR " + CommandPromptPolicyProperty + "=\"#0\")";

    /// <summary>The MSI conditions of the two variants. They never overlap, and only full UI (level 5) can show a message box.</summary>
    public const string ServerInUseMessageCondition = "UILevel=5 AND " + ServerCheckApplies;
    public const string ServerInUseQuietCondition = "UILevel<5 AND " + ServerCheckApplies;

    const string ServerInUseReason =
        "the Model MCP server is running from the folder this installer updates, so its files are in use. " +
        "Close Revit and the AI apps that use Model MCP (Claude, ChatGPT, Cursor and so on), then run the installer again. " +
        "The installed version was not changed.";

    const string ServerInUseMessage =
        "Close Revit and the AI apps that use Model MCP (Claude, ChatGPT, Cursor and so on).\n\n" +
        "They keep the Model MCP server running, so the installer cannot replace its files. " +
        "Quit the apps completely: some stay in the notification area after you close the window.\n\n" +
        "Then click Retry. Click Cancel to stop the installation and keep the installed version.";

    const string ServerInUseOtherUser =
        " The server may run as administrator or belong to another signed-in user. Close it there.";

    /// <summary>
    ///     Check only, no change: is a revit-model-mcp.exe running from the target server folder? The folder comes from
    ///     the command line that <see cref="CheckServerInUseArguments"/> builds. A free folder exits 0, a busy one prints
    ///     "Model MCP: &lt;reason&gt;" for the MSI log and exits 23. With <paramref name="showMessage"/> a message box asks
    ///     to close the apps: Retry checks again, Cancel exits 23.
    ///     <para>
    ///         A server whose path is readable counts only when it runs from the target folder. When the path is not
    ///         readable (another user, or a process with higher rights), the target executable decides: Windows refuses to
    ///         open a running executable for writing and reports a sharing or lock violation, which counts as in use. Any other
    ///         error, such as no write access to Program Files without elevation, proves nothing: a line goes to the log and
    ///         the process is ignored.
    ///     </para>
    ///     A check that fails by itself never blocks the install: Windows Installer still has its own files in use step.
    /// </summary>
    public static string CheckServerInUseScript(bool showMessage) =>
        "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; " +
        "try { " +
        $"if ($env:{CommandLineVariable} -notmatch '#<([^<>]+)>') {{ throw 'The server folder is missing.' }}; " +
        "$separator = [System.IO.Path]::DirectorySeparatorChar; " +
        "$folder = [System.IO.Path]::GetFullPath($Matches[1]).TrimEnd($separator) + $separator; " +
        "$server = $folder + 'revit-model-mcp.exe'; " +
        "while ($true) { " +
        "$busy = @(); $unknown = $false; " +
        "if (Test-Path -LiteralPath $server) { " +
        "foreach ($process in @(Get-Process -Name 'revit-model-mcp' -ErrorAction SilentlyContinue)) { " +
        "$path = $null; try { $path = $process.MainModule.FileName } catch { }; " +
        "if ($path) { " +
        "$path = [System.IO.Path]::GetFullPath(($path -replace '^\\\\\\\\\\?\\\\', '')); " +
        "if ($path.StartsWith($folder, [System.StringComparison]::OrdinalIgnoreCase)) { $busy += $process.Id } " +
        "} elseif (Get-Process -Id $process.Id -ErrorAction SilentlyContinue) { " +
        "try { [System.IO.File]::Open($server, 'Open', 'Write', 'ReadWrite, Delete').Dispose() } " +
        // ERROR_SHARING_VIOLATION (32) and ERROR_LOCK_VIOLATION (33). PowerShell wraps the exception of a .NET call.
        "catch { $failure = $_.Exception.GetBaseException(); " +
        "if ($failure.HResult -in -2147024864, -2147024863) { $busy += $process.Id; $unknown = $true } " +
        "else { Write-Output ('Model MCP: could not check server process ' + $process.Id + ' (' + $failure.GetType().Name + '), so it is ignored.') } } " +
        "} } }; " +
        "if (-not $busy.Count) { exit 0 }; " +
        $"$reason = {Quoted(ServerInUseReason)}; $note = if ($unknown) {{ {Quoted(ServerInUseOtherUser)} }}; " +
        "Write-Output ('Model MCP: ' + $reason + $note + ' Process: ' + ($busy -join ', ')); " +
        (showMessage
            ? "Add-Type -AssemblyName System.Windows.Forms; " +
              "$owner = New-Object System.Windows.Forms.Form; $owner.TopMost = $true; " +
              $"$answer = [System.Windows.Forms.MessageBox]::Show($owner, {Quoted(ServerInUseMessage)} + $note, 'Model MCP installer', 'RetryCancel', 'Warning'); " +
              "$owner.Dispose(); " +
              $"if ($answer -ne 'Retry') {{ exit {ServerInUse} }} "
            : $"exit {ServerInUse} ") +
        "} } catch { " +
        "Write-Output ('Model MCP: could not check whether the server is running (' + $_.Exception.GetType().Name + '). The installation continues.'); " +
        "exit 0 }";

    const string CommandLineVariable = "RMM_INSTALLER_COMMAND";

    const string PowerShellPath = @"[WindowsFolder]System32\WindowsPowerShell\v1.0\powershell.exe";

    /// <summary>
    ///     cmd.exe arguments, as Windows Installer formatted text, that run the check for <paramref name="serverFolder"/>,
    ///     a path with a directory property. cmd.exe returns 23 only when PowerShell returned exactly 23, and 0 otherwise,
    ///     so a missing, blocked or constrained PowerShell never stops the install. The parentheses keep the last exit
    ///     out of the if body.
    ///     <para>
    ///         An encoded command takes no arguments, and a folder name can hold an apostrophe or a dollar sign, so the
    ///         path is never parsed as script: it sits in a trailing comment, between two characters no Windows path can
    ///         contain, and the check reads it from the raw command line. The quotes around it also stop cmd.exe from
    ///         reading &amp;, ^ and parentheses, and /v:off does the same for an exclamation mark. Only a folder name with
    ///         an existing variable between two percent signs, such as %TEMP%, would change, and then the check finds no server.
    ///     </para>
    /// </summary>
    public static string CheckServerInUseArguments(bool showMessage, string serverFolder, string powerShell = PowerShellPath) =>
        $"/d /v:off /s /c \"\"{powerShell}\" " +
        // No brackets of its own: the command is formatted text twice, in the MSI table and again in WixQuietExec.
        $"-NoProfile -NonInteractive -Command \"$env:{CommandLineVariable} = ('System.Environment' -as 'type')::CommandLine; " +
        $"& $PSHOME\\powershell.exe -NoProfile -NonInteractive -EncodedCommand {Encode(CheckServerInUseScript(showMessage))}; " +
        $"exit $LASTEXITCODE #<{serverFolder}>\" & (if errorlevel {ServerInUse} if not errorlevel {ServerInUse + 1} exit {ServerInUse}) & exit 0\"";
}
