using System.Globalization;
using System.IO;
using System.Windows;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using RevitModelMcp.Activity;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Policy;

namespace RevitModelMcp.Catalogue;

internal static class PackCatalogueActions
{
    internal static string? InstallRefusal() => MutationRefusal("save-tool")
        ?? ConsentSession.Refusal("get-tool", true) ?? ConsentSession.ExecutionRefusal("save-tool", JobOrigin.Ribbon);

    internal static string? MutationRefusal(string command)
    {
        ActionCommandExecutor.ReadOnlyLock.Refresh();
        return ActionCommandExecutor.ReadOnlyMode ? PolicyProvider.ReadOnlyMessage : ConsentSession.Refusal(command, true);
    }

    internal static string? Install(UIApplication application, Window owner)
    {
        if (InstallRefusal() is string refusal) throw new InvalidOperationException(refusal);
#if STORE_CHANNEL
        if (application.Application.IsJournalPlaying())
            throw new InvalidOperationException(Loc.Source("Pack approval is unavailable during journal playback."));
#endif
        var picker = new OpenFileDialog { Filter = Loc.T("Model MCP pack") + " (*.mcptools.json)|*.mcptools.json" };
        if (picker.ShowDialog(owner) != true) return null;
        return Review(application, owner, Path.GetFileName(picker.FileName), () => ReadPackFile(picker.FileName));
    }

    /// <summary>Opens the review window for a pack that was downloaded from the catalog and verified. Nothing installs without approval.</summary>
    internal static string? ReviewDownloaded(UIApplication application, Window owner, string fileName, byte[] bytes)
    {
        if (InstallRefusal() is string refusal) throw new InvalidOperationException(refusal);
#if STORE_CHANNEL
        if (application.Application.IsJournalPlaying())
            throw new InvalidOperationException(Loc.Source("Pack approval is unavailable during journal playback."));
#endif
        return Review(application, owner, fileName, () => bytes);
    }

    /// <summary>Saves a verified download beside other exchange packs without replacing an existing file.</summary>
    internal static string SaveDownloaded(PackCatalogIndexEntry entry, byte[] bytes)
    {
        var root = Environment.GetEnvironmentVariable("REVIT_MCP_EXCHANGE_ROOT");
        var directory = string.IsNullOrWhiteSpace(root)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Model MCP", "Packs") : root!;
        Directory.CreateDirectory(directory);
        var stem = $"{entry.Id}-{entry.Version}".Replace('+', '_');
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var path = Path.Combine(directory, stem + (attempt == 0 ? "" : "-" + attempt.ToString(CultureInfo.InvariantCulture)) + ".mcptools.json");
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(bytes, 0, bytes.Length);
                return path;
            }
            catch (IOException) when (File.Exists(path)) { }
        }
        throw new IOException(Loc.Source("A free file name for the downloaded pack could not be found."));
    }

    private static byte[] ReadPackFile(string path)
    {
        using var stream = File.OpenRead(path);
        var length = stream.Length;
        if (length > ToolShare.MaxPackBytes) throw new ArgumentException(Loc.Source("The pack exceeds the 16 MB file limit."));
        var bytes = new byte[(int)length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var count = stream.Read(bytes, offset, bytes.Length - offset);
            if (count == 0) throw new IOException(Loc.Source("The pack changed while it was being read."));
            offset += count;
        }
        if (stream.ReadByte() != -1) throw new IOException(Loc.Source("The pack changed while it was being read."));
        return bytes;
    }

    private static string? Review(UIApplication application, Window owner, string fileName, Func<byte[]> load)
    {
        var lifecycle = CreateLifecycle(application, InstallRefusal);
        byte[] bytes;
        PackLifecyclePlan plan;
        try
        {
            if (InstallRefusal() is string beforeRead) throw new InvalidOperationException(beforeRead);
            bytes = load();
            plan = lifecycle.ReviewInstall(bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or FormatException or System.Runtime.Serialization.SerializationException)
        {
            var message = exception is IOException or UnauthorizedAccessException ? Loc.Source("The selected pack could not be read. Check the file and try again.") : exception.Message;
            var invalid = new PackReview("install", "invalid", [], [message], false, [], 0);
            new PackReviewWindow(invalid, fileName) { Owner = owner }.ShowDialog();
            return null;
        }
        var window = new PackReviewWindow(plan.Review, fileName,
            (allowDowngrade, replacements) => (plan = lifecycle.ReviewInstall(bytes, allowDowngrade, replacements)).Review,
            cancellationToken => ApplyAsync(lifecycle, plan, member => Compile(application, member), cancellationToken))
        { Owner = owner };
        return window.ShowDialog() == true ? window.Outcome : null;
    }

    internal static string? Remove(UIApplication application, Window owner, PackManifest manifest)
    {
        string? Refusal() => MutationRefusal("delete-tool");
        if (Refusal() is string refusal) throw new InvalidOperationException(refusal);
        var lifecycle = CreateLifecycle(application, Refusal);
        var plan = lifecycle.ReviewRemove(manifest.Id);
        var window = new PackReviewWindow(plan.Review, manifest.Name, apply: cancellationToken =>
            ApplyAsync(lifecycle, plan, _ => throw new InvalidOperationException(Loc.Source("Removing a pack cannot compile tools.")), cancellationToken))
        { Owner = owner };
        return window.ShowDialog() == true ? window.Outcome : null;
    }

    private static PackLifecycle CreateLifecycle(UIApplication application, Func<string?> refusal) =>
        new(MyTools.Store, Application.AddinVersion, int.Parse(application.Application.VersionNumber, CultureInfo.InvariantCulture), refusal);

    /// <summary>Applies the plan and returns the outcome in English, because it is also recorded in the activity log.</summary>
    private static async Task<string> ApplyAsync(PackLifecycle lifecycle, PackLifecyclePlan plan,
        Action<PackExchangeMember> compile, CancellationToken cancellationToken)
    {
        var receipt = await Task.Run(() => lifecycle.Apply(plan, compile, cancellationToken), cancellationToken);
        MyToolsRibbon.Refresh();
        var (id, version) = (receipt.Identity.Id, receipt.Identity.Version);
        var kept = string.Join(", ", receipt.RetainedLooseNames);
        var outcome = receipt.Operation switch
        {
            "remove" => kept.Length == 0
                ? Loc.Source("Pack removed: {0}.", id)
                : Loc.Source("Pack removed: {0}. Locally modified tools kept in My tools: {1}.", id, kept),
            "update" => kept.Length == 0
                ? Loc.Source("Pack updated: {0} {1}.", id, version)
                : Loc.Source("Pack updated: {0} {1}. Locally modified tools kept in My tools: {2}.", id, version, kept),
            _ => kept.Length == 0
                ? Loc.Source("Pack installed: {0} {1}.", id, version)
                : Loc.Source("Pack installed: {0} {1}. Locally modified tools kept in My tools: {2}.", id, version, kept)
        };
        ActivityRecorder.RecordSystemNotice(outcome);
        return outcome;
    }

    private static void Compile(UIApplication application, PackExchangeMember member)
    {
        var action = new ActionJobContract { Code = member.Code, TransactionMode = member.Transaction };
        var result = CodeExecution.Execute(application, null, null, action, new ActionCommandExecutor.ActionFailures(), "pack review", null, compileOnly: true);
        if (result.CodeError is null) return;
        var diagnostics = result.Diagnostics?.Select(diagnostic => Loc.Source("Line {0}, column {1}: {2}: {3}", diagnostic.Line, diagnostic.Column, diagnostic.Id, diagnostic.Message)) ?? [];
        throw new ArgumentException(Loc.Source("{0} does not work in this Revit version. No pack changes were applied.", member.Label),
            new InvalidOperationException($"{result.CodeError}\n" + string.Join("\n", diagnostics)));
    }
}
