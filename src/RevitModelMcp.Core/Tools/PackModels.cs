using System.Runtime.Serialization;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Tools;

[DataContract]
internal sealed record PackManifest
{
    [DataMember(Name = "id")] public string Id { get; init; } = "";
    [DataMember(Name = "name")] public string Name { get; init; } = "";
    [DataMember(Name = "version")] public string Version { get; init; } = "";
    [DataMember(Name = "publisher")] public string Publisher { get; init; } = "";
    [DataMember(Name = "description", EmitDefaultValue = false)] public string? Description { get; init; }
    [DataMember(Name = "homepage", EmitDefaultValue = false)] public string? Homepage { get; init; }
    [DataMember(Name = "support", EmitDefaultValue = false)] public string? Support { get; init; }
    [DataMember(Name = "icon", EmitDefaultValue = false)] public string? Icon { get; init; }

    internal void Validate()
    {
        ValidateText(Id, 80);
        ValidateText(Name, 160);
        ValidateText(Version, 80);
        ValidateText(Publisher, 160);
        if (Description is not null) ValidateText(Description, 4000);
        if (Homepage is not null) ValidateText(Homepage, 2048);
        if (Support is not null) ValidateText(Support, 2048);
        if (Icon is not null) ValidateText(Icon, 65536);
    }

    internal static void ValidateText(string text, int limit)
    {
        ToolDefinition.RejectFormat(text);
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit || text.Any(char.IsControl))
            throw new ArgumentException($"Pack metadata must contain 1 to {limit} printable characters.");
    }
}

[DataContract]
internal sealed record ToolFormBlock
{
    [DataMember(Name = "kind")] public string Kind { get; init; } = "";
    [DataMember(Name = "name")] public string Name { get; init; } = "";
    [DataMember(Name = "label")] public string Label { get; init; } = "";
    [DataMember(Name = "extensions", EmitDefaultValue = false)] public string[]? Extensions { get; init; }
    [DataMember(Name = "direction", EmitDefaultValue = false)] public string? Direction { get; init; }
    [DataMember(Name = "category", EmitDefaultValue = false)] public string? Category { get; init; }
    [DataMember(Name = "choices", EmitDefaultValue = false)] public string[]? Choices { get; init; }
    [DataMember(Name = "default", EmitDefaultValue = false)] public object? Default { get; init; }
    [DataMember(Name = "preview", EmitDefaultValue = false)] public bool? Preview { get; init; }

    internal static void Validate(ToolFormBlock[]? blocks)
    {
        if (blocks is null) return;
        if (blocks.Length > 32) throw new ArgumentException("A tool form can contain at most 32 blocks.");
        foreach (var block in blocks)
        {
            if (block is null || block.Kind is not ("file" or "elements" or "options" or "preview"))
                throw new ArgumentException("Unknown tool form block kind.");
            PackManifest.ValidateText(block.Name, 100);
            PackManifest.ValidateText(block.Label, 160);
            if (block.Direction is not (null or "in" or "out"))
                throw new ArgumentException("File direction must be in or out.");
            if (block.Category is not null) PackManifest.ValidateText(block.Category, 160);
            if (block.Default is string value) PackManifest.ValidateText(value, 160);
            else if (block.Default is not (null or bool)) throw new ArgumentException("Form defaults must be text or boolean.");
            ValidateEntries(block.Extensions);
            ValidateEntries(block.Choices);
        }

        static void ValidateEntries(string[]? entries)
        {
            if (entries is null) return;
            if (entries.Length > 32) throw new ArgumentException("A form field can contain at most 32 choices or extensions.");
            foreach (var entry in entries) PackManifest.ValidateText(entry, 160);
        }
    }
}
