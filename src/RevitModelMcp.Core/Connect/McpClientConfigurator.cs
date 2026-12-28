using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Connect;

/// <summary>Inspects, adds, updates and removes the server entry in AI app configuration files.</summary>
public sealed class McpClientConfigurator(Func<DateTime>? clock = null, McpServerSpec? spec = null)
{
    private readonly McpServerSpec _spec = spec ?? McpServerSpec.Uvx;
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.Now);

    /// <summary>Reads the current state of one app.</summary>
    public McpClientStatus Inspect(McpClientTarget target)
    {
        try
        {
            if (!Directory.Exists(target.InstallProbe)) return new McpClientStatus(target, McpClientState.NotInstalled);
            if (!File.Exists(target.ConfigPath)) return new McpClientStatus(target, McpClientState.NotConfigured);
            return InspectText(target, Read(target.ConfigPath).Text, _spec);
        }
        catch (Exception exception) when (IsFileError(exception) || exception is McpConfigException)
        {
            return new McpClientStatus(target, McpClientState.Unreadable, exception.Message);
        }
    }

    /// <summary>Adds the entry. Returns <c>Changed = false</c> when it is already there.</summary>
    /// <exception cref="McpConfigException">The app is missing, the file is unreadable or the write failed.</exception>
    public McpConfigChange Add(McpClientTarget target) => Apply(target, Mode.Add);

    /// <summary>
    ///     Replaces only the existing entry with the resolved server command, after a backup. Returns
    ///     <c>Changed = false</c> when there is no entry or it already starts the resolved command.
    /// </summary>
    /// <exception cref="McpConfigException">The app is missing, the file is unreadable or the write failed.</exception>
    public McpConfigChange Update(McpClientTarget target) => Apply(target, Mode.Update);

    /// <summary>Removes the entry. Returns <c>Changed = false</c> when it is not there.</summary>
    /// <exception cref="McpConfigException">The app is missing, the file is unreadable or the write failed.</exception>
    public McpConfigChange Remove(McpClientTarget target) => Apply(target, Mode.Remove);

    private enum Mode { Add, Update, Remove }

    private McpConfigChange Apply(McpClientTarget target, Mode mode)
    {
        try
        {
            if (!Directory.Exists(target.InstallProbe)) throw new McpConfigException(Loc.Source("{0} is not installed.", target.DisplayName));
            var exists = File.Exists(target.ConfigPath);
            if (!exists && mode != Mode.Add) return new McpConfigChange(false, null);
            var (text, hadBom) = exists ? Read(target.ConfigPath) : (string.Empty, false);
            if (target.Format == McpConfigFormat.OpenCode && JsonConfigEditor.HasComments(text) && WouldEdit(target, text, mode))
                throw new McpConfigException(mode == Mode.Remove
                    ? Loc.Source("{0} contains comments, so it is left untouched. Delete the \"{1}\" entry from \"{2}\" by hand.",
                        Path.GetFileName(target.ConfigPath), McpServerSpec.Name, target.RootKey)
                    : Loc.Source("{0} contains comments, so it is left untouched. Merge this into it by hand:\n{1}",
                        Path.GetFileName(target.ConfigPath), JsonConfigEditor.Snippet(target, _spec)));
            var updated = mode == Mode.Update ? Replace(target, text) : Edit(target, text, mode == Mode.Add);
            if (updated is null) return new McpConfigChange(false, null);
            var expected = mode == Mode.Remove ? McpClientState.NotConfigured : McpClientState.Configured;
            if (InspectText(target, updated, _spec).State != expected)
                throw new McpConfigException(Loc.Source("The edit did not produce a valid configuration, so nothing was written."));
            var backup = exists ? Backup(target.ConfigPath) : null;
            WriteAtomically(target.ConfigPath, updated, hadBom, exists);
            return new McpConfigChange(true, backup);
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            throw new McpConfigException(exception.Message);
        }
    }

    private bool WouldEdit(McpClientTarget target, string text, Mode mode)
    {
        var state = InspectText(target, text, _spec).State;
        return mode switch
        {
            Mode.Add => state == McpClientState.NotConfigured,
            Mode.Update => state == McpClientState.ConfiguredDifferentCommand,
            _ => state is McpClientState.Configured or McpClientState.ConfiguredDifferentCommand or McpClientState.RemoteServer
        };
    }

    private static McpClientStatus InspectText(McpClientTarget target, string text, McpServerSpec spec) =>
        target.Format == McpConfigFormat.Toml
            ? TomlConfigEditor.Inspect(target, text, spec)
            : JsonConfigEditor.Inspect(target, text, spec);

    // Remove then add touches nothing but our entry and keeps the user's own variables in it; null when there is none or it already matches.
    private string? Replace(McpClientTarget target, string text)
    {
        var status = InspectText(target, text, _spec);
        if (status.State == McpClientState.Unreadable) throw new McpConfigException(status.Detail ?? Loc.Source("The configuration cannot be read."));
        if (status.State != McpClientState.ConfiguredDifferentCommand) return null;
        var userEnv = target.Format == McpConfigFormat.Toml ? TomlConfigEditor.UserEnv(text) : JsonConfigEditor.UserEnv(target, text);
        var removed = Edit(target, text, add: false);
        return removed is null ? null
            : target.Format == McpConfigFormat.Toml ? TomlConfigEditor.Add(removed, _spec, userEnv)
            : JsonConfigEditor.Add(target, removed, _spec, userEnv);
    }

    private string? Edit(McpClientTarget target, string text, bool add) => target.Format switch
    {
        McpConfigFormat.Toml => add ? TomlConfigEditor.Add(text, _spec) : TomlConfigEditor.Remove(text),
        _ => add ? JsonConfigEditor.Add(target, text, _spec) : JsonConfigEditor.Remove(target, text)
    };

    private static bool IsFileError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException;

    /// <exception cref="McpConfigException">The file is not UTF-8, so writing it back would damage it.</exception>
    internal static (string Text, bool HasBom) Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        if (!StrictUtf8.TryDecode(bytes, out var text))
            throw new McpConfigException(Loc.Source("{0} is not UTF-8 text, so it is left untouched. Save it as UTF-8 and try again.", Path.GetFileName(path)));
        return (hasBom ? text.Substring(1) : text, hasBom);
    }

    /// <summary>The newest backup this class made of a settings file, or null when there is none or the folder cannot be read.</summary>
    public static McpConfigBackup? LatestBackup(McpClientTarget target)
    {
        var name = Path.GetFileName(target.ConfigPath);
        try
        {
            var folder = Path.GetDirectoryName(target.ConfigPath)!;
            if (!Directory.Exists(folder)) return null;
            return Directory.EnumerateFiles(folder, name + ".*.bak")
                .Select(path => (Path: path, Match: Regex.Match(Path.GetFileName(path), "^" + Regex.Escape(name) + @"\.(\d{8}-\d{6})(?:-(\d+))?\.bak$", RegexOptions.IgnoreCase)))
                .Where(file => file.Match.Success)
                .OrderByDescending(file => file.Match.Groups[1].Value, StringComparer.Ordinal)
                .ThenByDescending(file => file.Match.Groups[2].Success ? file.Match.Groups[2].Value.PadLeft(10, '0') : "", StringComparer.Ordinal)
                .Select(file => new McpConfigBackup(file.Path, file.Match.Groups[1].Value))
                .FirstOrDefault();
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            return null;
        }
    }

    private string Backup(string path)
    {
        var stamp = _clock().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var backup = $"{path}.{stamp}.bak";
        for (var counter = 2; File.Exists(backup); counter++) backup = $"{path}.{stamp}-{counter}.bak";
        File.Copy(path, backup);
        return backup;
    }

    private static void WriteAtomically(string path, string text, bool bom, bool exists)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var body = Utf8WithoutBom.GetBytes(text);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (bom) stream.Write([0xEF, 0xBB, 0xBF], 0, 3);
                stream.Write(body, 0, body.Length);
                stream.Flush(true);
            }
            if (exists) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
