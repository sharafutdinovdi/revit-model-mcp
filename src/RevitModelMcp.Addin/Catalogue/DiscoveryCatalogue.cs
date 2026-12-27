using System.IO;
using System.Runtime.Serialization;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Catalogue;

[DataContract]
internal sealed class DiscoveryCatalogue
{
    internal const string CodeSet = "code";

    [DataContract]
    internal sealed class Toolset
    {
        [DataMember(Name = "name")] public string Name { get; private set; } = "";
        [DataMember(Name = "access")] public string Access { get; private set; } = "";
        [DataMember(Name = "tools")] public string[] Tools { get; private set; } = [];
        public bool IsReadOnly => Access == "read_only";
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
            CodeSet => "Run C#",
            _ => Name
        };
        public string Description => Name switch
        {
            "core" => "Connects to Revit. Runs your saved tools.",
            "read" => "Finds, counts and checks elements, warnings, links and schedules. Can save reports.",
            "actions" => "Moves, copies, deletes and changes elements.",
            "documents" => "Opens, saves, syncs and closes models.",
            "views-sheets" => "Creates views, sheets, tags and schedules.",
            "family" => "Loads, places, edits and checks families.",
            "links" => "Compares levels and grids with a link, matches yours to it, removes links.",
            "cad-mep" => "Links CAD files. Draws walls, ducts and pipes.",
            "export" => "Saves PDF, DWG, IFC, NWC and Excel files.",
            "batch" => "Opens many models in turn. Can edit, run C# code and save.",
            CodeSet => "Runs code written by the AI. It can change anything you can change.",
            _ => ""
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
