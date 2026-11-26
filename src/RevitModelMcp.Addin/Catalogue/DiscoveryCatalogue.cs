using System.IO;
using System.Runtime.Serialization;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Catalogue;

[DataContract]
internal sealed class DiscoveryCatalogue
{
    [DataContract]
    internal sealed class Toolset
    {
        [DataMember(Name = "name")] public string Name { get; private set; } = "";
        [DataMember(Name = "tools")] public string[] Tools { get; private set; } = [];
        public string Label => Name switch
        {
            "core" => "Connection, jobs and My tools",
            "read" => "Model review",
            "actions" => "Model editing",
            "documents" => "Documents",
            "views-sheets" => "Views and sheets",
            "family" => "Families",
            "links" => "Links",
            "cad-mep" => "CAD and MEP",
            "export" => "Export and reports",
            "batch" => "Batch processing",
            "code" => "Run C#",
            _ => Name
        };
    }

    [DataMember(Name = "sets")] public Toolset[] Sets { get; private set; } = [];
    [DataMember(Name = "presets")] public Toolset[] Presets { get; private set; } = [];
    [DataMember(Name = "controls")] public string[] Controls { get; private set; } = [];
    [DataMember(Name = "alwaysOn")] public string AlwaysOn { get; private set; } = "";

    internal static DiscoveryCatalogue Load()
    {
        using var stream = typeof(DiscoveryCatalogue).Assembly.GetManifestResourceStream("RevitModelMcp.Catalogue.Toolsets.json")
            ?? throw new InvalidOperationException("The built-in tool inventory is missing.");
        using var reader = new StreamReader(stream);
        return ToolJson.Deserialize<DiscoveryCatalogue>(reader.ReadToEnd());
    }

    internal HashSet<string> ResolveEnvironment(string? selector)
    {
        var tokens = (selector ?? "all").Split(',').Select(token => token.Trim().ToLowerInvariant()).Where(token => token.Length != 0).ToArray();
        if (tokens.Length == 0 || tokens.Contains("all")) return new HashSet<string>(Sets.Select(set => set.Name), StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal) { AlwaysOn };
        foreach (var token in tokens)
        {
            var preset = Presets.FirstOrDefault(candidate => candidate.Name == token);
            if (preset is not null) names.UnionWith(preset.Tools);
            else if (Sets.Any(set => set.Name == token)) names.Add(token);
            else throw new InvalidOperationException("REVIT_MCP_TOOLSETS contains an unknown set or preset.");
        }
        return names;
    }

    internal int CountTools(ISet<string> local, ISet<string> environment)
    {
        var visible = new HashSet<string>(Controls, StringComparer.Ordinal);
        foreach (var set in Sets)
            if (set.Name == AlwaysOn || local.Contains(set.Name) && environment.Contains(set.Name)) visible.UnionWith(set.Tools);
        return visible.Count;
    }
}
