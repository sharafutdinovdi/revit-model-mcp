using System.Collections.ObjectModel;
using System.Runtime.Serialization.Json;

namespace RevitModelMcp.Core.Tools;

public static class FirstPartyPacks
{
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Pins { get; } = LoadPins();

    /// <summary>True only when the release pins this exact pack content under this id.</summary>
    internal static bool IsPinned(PackIdentity identity, IReadOnlyDictionary<string, IReadOnlyList<string>>? pins = null) =>
        (pins ?? Pins).TryGetValue(identity.Id, out var fingerprints) && fingerprints.Contains(identity.Fingerprint, StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> LoadPins()
    {
        const string resourceName = "RevitModelMcp.Core.Tools.first-party-pins.json";
        using var resource = typeof(FirstPartyPacks).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("The first-party pack fingerprint resource is missing.");
        var serializer = new DataContractJsonSerializer(typeof(Dictionary<string, string[]>),
            new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
        var loaded = (Dictionary<string, string[]>)serializer.ReadObject(resource)!;
        var pins = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var pair in loaded)
        {
            if (!pair.Key.StartsWith("modelmcp.", StringComparison.Ordinal) || pair.Value is not { Length: > 0 } ||
                pair.Value.Any(hash => hash is not { Length: 64 } || hash.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))))
                throw new InvalidOperationException("The first-party pack fingerprint resource is invalid.");
            pins.Add(pair.Key, Array.AsReadOnly(pair.Value));
        }
        return new ReadOnlyDictionary<string, IReadOnlyList<string>>(pins);
    }
}
