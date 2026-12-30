using System.Text.Json;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ToolsetSettingsStoreTests
{
    [Test]
    public async Task MissingFileEnablesEveryKnownToolsetWithoutDiagnostic()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "toolsets.json");
        var store = new ToolsetSettingsStore(path);

        await Assert.That(string.Join(",", store.Load(out var diagnostic)))
            .IsEqualTo("core,read,actions,documents,views-sheets,family,links,cad-mep,export,batch,code");
        await Assert.That(diagnostic).IsNull();
        await Assert.That(Path.GetDirectoryName(ToolsetSettingsStore.DefaultPath))
            .IsEqualTo(Path.GetDirectoryName(ToolStore.DefaultDirectory));
    }

    [Test]
    public async Task SaveReplacesTheFileAndPreservesAnExplicitlyEmptySelection()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "toolsets.json");
            var store = new ToolsetSettingsStore(path);
            store.Save(["export", "read", "read"]);
            await Assert.That(string.Join(",", new ToolsetSettingsStore(path).Load(out var diagnostic)))
                .IsEqualTo("read,export");
            await Assert.That(diagnostic).IsNull();

            await Assert.That(() => store.Save(["read", "preset:audit"])).Throws<ArgumentException>();
            await Assert.That(File.ReadAllText(path)).IsEqualTo("[\"read\",\"export\"]");

            store.Save([]);
            await Assert.That(store.Load(out diagnostic)).IsEmpty();
            await Assert.That(diagnostic).IsNull();
            await Assert.That(string.Join(",", directory.GetFiles().Select(file => file.Name)))
                .IsEqualTo("toolsets.json");
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task FileWithByteOrderMarkKeepsTheSelection()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "toolsets.json");
            File.WriteAllText(path, "[\"read\"]", new System.Text.UTF8Encoding(true));

            await Assert.That(string.Join(",", new ToolsetSettingsStore(path).Load(out var diagnostic))).IsEqualTo("read");
            await Assert.That(diagnostic).IsNull();
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    [Arguments("")]
    [Arguments("[")]
    [Arguments("{}")]
    [Arguments("null")]
    [Arguments("[true]")]
    [Arguments("[\"read\",\"unknown\"]")]
    public async Task InvalidFileReportsDiagnosticAndEnablesEveryKnownToolset(string content)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "toolsets.json");
            File.WriteAllText(path, content);
            var store = new ToolsetSettingsStore(path);

            await Assert.That(string.Join(",", store.Load(out var diagnostic)))
                .IsEqualTo(string.Join(",", ToolsetSettingsStore.KnownNames));
            await Assert.That(diagnostic).IsNotNull();
            await Assert.That(diagnostic!).Contains("all toolsets are enabled");
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task CoordinatorPresetPersistsAsOneSelectionAndManualChangesRemainCustom()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "toolsets.json");
            var store = new ToolsetSettingsStore(path);
            var presets = ToolsetSettingsStore.Presets;
            await Assert.That(presets.Count).IsEqualTo(8);
            var coordinator = presets.Single(preset => preset.Label == "BIM coordinator");
            store.Save(coordinator.Sets!);
            var saved = new ToolsetSettingsStore(path).Load(out var diagnostic);
            await Assert.That(string.Join(",", saved)).IsEqualTo("core,read,documents,links,export,batch");
            await Assert.That(diagnostic).IsNull();

            store.Save(saved.Append("code"));
            var custom = new HashSet<string>(store.Load(out _), StringComparer.Ordinal);
            await Assert.That(presets.Any(preset => custom.SetEquals(preset.Sets ?? ToolsetSettingsStore.KnownNames))).IsFalse();
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task PingSerializesAnEmptySelectionWithoutChangingPong()
    {
        var response = ReadCommandResponseFactory.Ping(0);
        response.EnabledToolsets = [];

        using var json = JsonDocument.Parse(CommandResponseJsonSerializer.Serialize(response));
        await Assert.That(json.RootElement.GetProperty("enabledToolsets").GetArrayLength()).IsEqualTo(0);
        await Assert.That(json.RootElement.GetProperty("data").GetString()).IsEqualTo("pong");
    }
}
