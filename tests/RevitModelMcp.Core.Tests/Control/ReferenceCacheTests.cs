using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class ReferenceCacheTests
{
    [Test]
    public async Task FileValueIsLoadedAgainOnlyAfterTheFileChanges()
    {
        var path = Path.GetTempFileName();
        try
        {
            var loads = 0;
            var cache = new FileStampCache<string>(file => { loads++; return File.ReadAllText(file); });
            var modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            async Task Expect(string text, int expectedLoads)
            {
                await Assert.That(cache.TryGet(path, out var value)).IsTrue();
                await Assert.That(value).IsEqualTo(text);
                await Assert.That(loads).IsEqualTo(expectedLoads);
            }
            void Write(string text, DateTime time) { File.WriteAllText(path, text); File.SetLastWriteTimeUtc(path, time); }

            Write("one", modified);
            await Expect("one", 1);
            await Expect("one", 1);
            Write("two", modified.AddSeconds(2));
            await Expect("two", 2);
            Write("three", modified.AddSeconds(2));
            await Expect("three", 3);
            File.Delete(path);
            await Assert.That(cache.TryGet(path, out _)).IsFalse();
        }
        finally { File.Delete(path); }
    }

    [Test]
    public async Task CompilerSeesAReferenceThatWasReplacedOnDisk()
    {
        var library = Path.Combine(Path.GetTempPath(), "model-mcp-reference-" + Guid.NewGuid().ToString("N") + ".dll");
        try
        {
            WriteLibrary(library, "First", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            await Assert.That(Uses(library, "First", out _)).IsTrue();
            await Assert.That(Uses(library, "First", out _)).IsTrue();
            await Assert.That(Uses(library, "Second", out var missing)).IsFalse();
            await Assert.That(missing).IsEqualTo("CS0117");

            WriteLibrary(library, "Second", new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
            await Assert.That(Uses(library, "Second", out _)).IsTrue();
            await Assert.That(Uses(library, "First", out var removed)).IsFalse();
            await Assert.That(removed).IsEqualTo("CS0117");
        }
        finally { File.Delete(library); }
    }

    [Test]
    public async Task DamagedReferenceIsReportedAsADiagnostic()
    {
        var library = Path.GetTempFileName();
        try
        {
            File.WriteAllText(library, "not an assembly");
            await Assert.That(Uses(library, "First", out var id)).IsFalse();
            await Assert.That(id).IsEqualTo("CS0009");
        }
        finally { File.Delete(library); }
    }

    private static void WriteLibrary(string path, string member, DateTime modified)
    {
        if (!Compile("public static class Library { public static int " + member + " => 1; }", "Library", [], out var assembly, out var error))
            throw new InvalidOperationException(error);
        File.WriteAllBytes(path, assembly);
        File.SetLastWriteTimeUtc(path, modified);
    }

    private static bool Uses(string library, string member, out string? error) =>
        Compile("public static class Script { public static object Execute() => Library." + member + "; }", "Uses", [library], out _, out error);

    private static bool Compile(string source, string name, string[] references, out byte[] assembly, out string? error)
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(File.Exists);
        var compiled = ScriptCompilerHost.Compile(source, name, "none", [.. platform, .. references], null, out assembly, out _, out var diagnostics, out _);
        error = diagnostics.FirstOrDefault().Id;
        return compiled;
    }
}
