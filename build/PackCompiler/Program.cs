using System.Reflection;
using Microsoft.CodeAnalysis;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;

if (args.Length == 0)
{
    Console.Error.WriteLine("Specify a pack file or the shipped packs directory.");
    return 1;
}

try
{
    var configuration = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
    var directory = Path.Combine("src", "RevitModelMcp.Addin", "obj", configuration);
    var manifest = Directory.GetFiles(directory, "pack-compiler.references", SearchOption.AllDirectories).Single();
    var references = File.ReadLines(manifest).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();
    var files = args.SelectMany(path => Directory.Exists(path)
        ? Directory.EnumerateFiles(path, "*.mcptools.json", SearchOption.AllDirectories)
        : [path]).Order(StringComparer.Ordinal).ToArray();
    if (files.Length == 0) throw new InvalidDataException("No shipped packs were found.");

    var failed = false;
    var pinned = new HashSet<string>(StringComparer.Ordinal);
    foreach (var file in files)
    {
        var pack = ToolShare.ParsePack(File.ReadAllBytes(file));
        if (!FirstPartyPacks.Pins.TryGetValue(pack.Pack.Id, out var pins) || !pins.Contains(pack.Fingerprint, StringComparer.Ordinal))
            throw new InvalidDataException($"Unpinned shipped pack: {pack.Pack.Id} {pack.Fingerprint}.");
        if (!pinned.Add(pack.Pack.Id)) throw new InvalidDataException($"Duplicate shipped pack: {pack.Pack.Id}.");
        foreach (var tool in pack.Tools)
        {
            var submitted = ScriptCompilation.Create(CodeSource.BuildSource(tool.Code), "McpScript_" + tool.Name, references);
            var emitted = ScriptCompilation.Rewrite(submitted, tool.Transaction).Emit(Stream.Null);
            var refused = ScriptCompilation.Refusals(submitted);
            if (emitted.Success && refused.Count == 0) continue;
            failed = true;
            foreach (var diagnostic in ScriptCompilation.Errors(submitted, emitted).Concat(refused))
                Console.Error.WriteLine($"{configuration}: {pack.Pack.Id}/{tool.Name}: {diagnostic}");
        }
        Console.WriteLine($"{configuration}: verified pin {pack.Pack.Id} {pack.Fingerprint}; checked {pack.Tools.Length} scripts.");
    }
    if (args.Any(Directory.Exists) && !pinned.SetEquals(FirstPartyPacks.Pins.Keys))
        throw new InvalidDataException("The shipped pack identities differ from the release pins.");
    return failed ? 1 : 0;
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
