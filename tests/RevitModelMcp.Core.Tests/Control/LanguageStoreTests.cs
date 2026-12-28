using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class LanguageStoreTests
{
    [Test]
    public async Task AMissingFileFollowsRevit()
    {
        var store = new LanguageStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "language.json"));
        await Assert.That(store.Load(out var diagnostic)).IsNull();
        await Assert.That(diagnostic).IsNull();
        await Assert.That(Path.GetDirectoryName(LanguageStore.DefaultPath)).IsEqualTo(Path.GetDirectoryName(ToolStore.DefaultDirectory));
    }

    [Test]
    public async Task TheChoiceIsSavedAndCanFollowRevitAgain()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "RevitModelMcp", "language.json");
            var store = new LanguageStore(path);
            store.Save("uk");
            await Assert.That(File.ReadAllText(path)).IsEqualTo("{\"language\":\"uk\"}");
            await Assert.That(store.Load(out _)).IsEqualTo("uk");
            await Assert.That(() => store.Save("tlh")).Throws<ArgumentException>();
            store.Save(null);
            await Assert.That(File.ReadAllText(path)).IsEqualTo("{\"language\":\"auto\"}");
            await Assert.That(store.Load(out var diagnostic)).IsNull();
            await Assert.That(diagnostic).IsNull();
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    [Arguments("")]
    [Arguments("{\"language\":")]
    [Arguments("{\"language\":\"tlh\"}")]
    public async Task ADamagedFileFollowsRevitAndIsReported(string content)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, content);
            await Assert.That(new LanguageStore(path).Load(out var diagnostic)).IsNull();
            await Assert.That(diagnostic).IsNotNull();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
