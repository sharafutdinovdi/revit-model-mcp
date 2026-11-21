using System.Runtime.Serialization;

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
}
