using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Control;

/// <summary>Curated usage facts from api-usage.json. Members use the simple "Type.Member" form, or "Type" for the type and its constructors.</summary>
[DataContract]
public sealed record ApiUsageRule
{
    [DataMember(Name = "members")] public string[] Members { get; init; } = [];

    /// <summary>Limits the rule to overloads that take this parameter type.</summary>
    [DataMember(Name = "parameterType", EmitDefaultValue = false)] public string? ParameterType { get; init; }

    [DataMember(Name = "transactionRequirements", EmitDefaultValue = false)] public List<string>? TransactionRequirements { get; init; }
    [DataMember(Name = "transactionNote", EmitDefaultValue = false)] public string? TransactionNote { get; init; }
    [DataMember(Name = "usageExamples", EmitDefaultValue = false)] public List<ApiUsageExample>? UsageExamples { get; init; }
    [DataMember(Name = "minRevitYear", EmitDefaultValue = false)] public int? MinRevitYear { get; init; }
    [DataMember(Name = "maxRevitYear", EmitDefaultValue = false)] public int? MaxRevitYear { get; init; }

    public bool AppliesTo(int? revitYear) =>
        revitYear is not int year || (MinRevitYear is null || year >= MinRevitYear) && (MaxRevitYear is null || year <= MaxRevitYear);
}

/// <summary>Transaction requirements and examples for high-impact members. A member without a rule gets no hint.</summary>
public static class ApiUsage
{
    private const string ResourceName = "RevitModelMcp.Core.Control.api-usage.json";

    public static IReadOnlyList<ApiUsageRule> All { get; } = Load();

    private static readonly ILookup<string, ApiUsageRule> ByMember = All
        .SelectMany(rule => rule.Members.Select(member => (Member: member, Rule: rule)))
        .ToLookup(item => item.Member, item => item.Rule, StringComparer.Ordinal);

    private static ApiUsageRule[] Load()
    {
        using var resource = typeof(ApiUsage).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The API usage resource is missing.");
        return (ApiUsageRule[])new DataContractJsonSerializer(typeof(ApiUsageRule[])).ReadObject(resource)!;
    }

    public static ApiUsageRule? ForType(string typeName, int? revitYear = null) =>
        ByMember[typeName].FirstOrDefault(rule => rule.AppliesTo(revitYear));

    /// <summary>Returns the rule for one overload, looking at the type first and then at the declaring type.</summary>
    public static ApiUsageRule? ForMember(Type type, MemberInfo member, int? revitYear = null)
    {
        if (member is ConstructorInfo) return ForType(type.Name, revitYear);
        return Find(type) ?? (member.DeclaringType is { } owner && owner != type ? Find(owner) : null);

        ApiUsageRule? Find(Type candidate) => ByMember[candidate.Name + "." + member.Name].FirstOrDefault(rule =>
            rule.AppliesTo(revitYear) && (rule.ParameterType is null ||
                member is MethodBase method && method.GetParameters().Any(parameter => parameter.ParameterType.Name == rule.ParameterType)));
    }
}
