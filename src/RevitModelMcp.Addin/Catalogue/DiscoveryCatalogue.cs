using System.IO;
using System.Runtime.Serialization;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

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
        [DataMember(Name = "tools")] public string[] Tools { get; internal set; } = [];
        public bool IsReadOnly => Access == "read_only";
        public string Label => Name switch
        {
            "core" => Loc.T("Connection and saved tools"),
            "read" => Loc.T("Model review"),
            "actions" => Loc.T("Model editing"),
            "documents" => Loc.T("Documents"),
            "views-sheets" => Loc.T("Views and sheets"),
            "family" => Loc.T("Families"),
            "links" => Loc.T("Links"),
            "cad-mep" => Loc.T("CAD and MEP"),
            "export" => Loc.T("Export and reports"),
            "batch" => Loc.T("Batch processing"),
            CodeSet => Loc.T("Run AI-written code"),
            _ => Name
        };
        public string Description => Name switch
        {
            "core" => Loc.T("Connects to Revit. Runs, saves and deletes your tools."),
            "read" => Loc.T("Finds, counts and checks elements, warnings, links and schedules. Can save reports."),
            "actions" => Loc.T("Moves, copies, deletes and changes elements."),
            "documents" => Loc.T("Opens, saves, syncs and closes models."),
            "views-sheets" => Loc.T("Creates views, sheets, tags and schedules."),
            "family" => Loc.T("Loads, places, edits and checks families."),
            "links" => Loc.T("Compares levels and grids with a link, matches yours to it, removes links."),
            "cad-mep" => Loc.T("Links CAD files. Draws walls, ducts and pipes."),
            "export" => Loc.T("Saves PDF, DWG, IFC, NWC and Excel files."),
            "batch" => Loc.T("Opens many models in turn. Can edit, run C# code and save."),
            CodeSet => Loc.T("Code can change your model and files and use the network. When this is off, saved tools and Batch processing can still run code."),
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
            ?? throw new InvalidOperationException(Loc.Source("The built-in tool inventory is missing."));
        using var reader = new StreamReader(stream);
        var catalogue = ToolJson.Deserialize<DiscoveryCatalogue>(reader.ReadToEnd());
#if STORE_CHANNEL
        // The inventory lists the tools of the regular server. The store server has no online catalog tool.
        const string catalogTool = "revit_catalog_packs";
        foreach (var set in catalogue.Sets) set.Tools = set.Tools.Where(tool => tool != catalogTool).ToArray();
        catalogue.Controls = catalogue.Controls.Where(tool => tool != catalogTool).ToArray();
#endif
        return catalogue;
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
            else throw new InvalidOperationException(Loc.Source("REVIT_MCP_TOOLSETS contains an unknown set or preset."));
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
