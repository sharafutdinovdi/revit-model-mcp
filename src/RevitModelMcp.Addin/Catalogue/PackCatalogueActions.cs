using System.Globalization;
using System.IO;
using System.Windows;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using RevitModelMcp.Activity;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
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
            throw new InvalidOperationException("Pack approval is unavailable during journal playback.");
#endif
        var picker = new OpenFileDialog { Filter = "Model MCP pack (*.mcptools.json)|*.mcptools.json" };
        if (picker.ShowDialog(owner) != true) return null;
        return Review(application, owner, Path.GetFileName(picker.FileName), () => ReadPackFile(picker.FileName));
    }

    /// <summary>Opens the review window for a pack that was downloaded from the catalog and verified. Nothing installs without approval.</summary>
    internal static string? ReviewDownloaded(UIApplication application, Window owner, string fileName, byte[] bytes)
    {
        if (InstallRefusal() is string refusal) throw new InvalidOperationException(refusal);
#if STORE_CHANNEL
        if (application.Application.IsJournalPlaying())
            throw new InvalidOperationException("Pack approval is unavailable during journal playback.");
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
        throw new IOException("A free file name for the downloaded pack could not be found.");
    }

    private static byte[] ReadPackFile(string path)
    {
        using var stream = File.OpenRead(path);
        var length = stream.Length;
        if (length > ToolShare.MaxPackBytes) throw new ArgumentException("The pack exceeds the 16 MB file limit.");
        var bytes = new byte[(int)length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var count = stream.Read(bytes, offset, bytes.Length - offset);
            if (count == 0) throw new IOException("The pack changed while it was being read.");
            offset += count;
        }
        if (stream.ReadByte() != -1) throw new IOException("The pack changed while it was being read.");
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
            var message = exception is IOException or UnauthorizedAccessException ? "The selected pack could not be read. Check the file and try again." : exception.Message;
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
            ApplyAsync(lifecycle, plan, _ => throw new InvalidOperationException("Removing a pack cannot compile tools."), cancellationToken))
        { Owner = owner };
        return window.ShowDialog() == true ? window.Outcome : null;
    }

    private static PackLifecycle CreateLifecycle(UIApplication application, Func<string?> refusal) =>
        new(MyTools.Store, Application.AddinVersion, int.Parse(application.Application.VersionNumber, CultureInfo.InvariantCulture), refusal);

    private static async Task<string> ApplyAsync(PackLifecycle lifecycle, PackLifecyclePlan plan,
        Action<PackExchangeMember> compile, CancellationToken cancellationToken)
    {
        var receipt = await Task.Run(() => lifecycle.Apply(plan, compile, cancellationToken), cancellationToken);
        MyToolsRibbon.Refresh();
        var outcome = receipt.Operation switch
        {
            "remove" => $"Pack removed: {receipt.Identity.Id}.",
            "update" => $"Pack updated: {receipt.Identity.Id} {receipt.Identity.Version}.",
            _ => $"Pack installed: {receipt.Identity.Id} {receipt.Identity.Version}."
        };
        if (receipt.RetainedLooseNames.Length > 0) outcome += " Locally modified tools kept in My tools: " + string.Join(", ", receipt.RetainedLooseNames) + ".";
        if (!string.IsNullOrEmpty(receipt.RibbonRefresh)) outcome += " " + receipt.RibbonRefresh;
        ActivityRecorder.RecordSystemNotice(outcome);
        return outcome;
    }

    private static void Compile(UIApplication application, PackExchangeMember member)
    {
        var action = new ActionJobContract { Code = member.Code, TransactionMode = member.Transaction };
        var result = CodeExecution.Execute(application, null, null, action, new ActionCommandExecutor.ActionFailures(), "pack review", null, compileOnly: true);
        if (result.CodeError is null) return;
        var diagnostics = result.Diagnostics?.Select(diagnostic => $"Line {diagnostic.Line}, column {diagnostic.Column}: {diagnostic.Id}: {diagnostic.Message}") ?? [];
        throw new ArgumentException($"{member.Label} could not be compiled. No pack changes were applied.\n{result.CodeError}\n" + string.Join("\n", diagnostics));
    }
}
