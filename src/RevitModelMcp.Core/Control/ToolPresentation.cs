using System.Globalization;
using System.IO.Compression;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Control;

[DataContract]
public sealed record ToolPresentation
{
    [DataMember] public string Label { get; init; } = "";
    [DataMember] public bool Hidden { get; init; }
    [DataMember] public int Order { get; init; }
    [DataMember] public string LastArguments { get; init; } = "{}";
    [DataMember] public string SmallPng { get; init; } = "";
    [DataMember] public string LargePng { get; init; } = "";
    [DataMember] public string TransactionMode { get; init; } = "auto";
    [DataMember] public bool CompactRibbon { get; init; }
}

public sealed class ToolPresentationStore(string directory)
{
    public static ToolPresentation Defaults(string name, string? title)
    {
        ToolStore.ValidateName(name);
        var label = name.Replace('_', ' ');
        return new ToolPresentation
        {
            Label = title ?? char.ToUpperInvariant(label[0]) + label[1..]
        };
    }

    public ToolPresentation Get(string name, string? title)
    {
        using var storeLock = ToolStore.AcquirePresentationLock(directory);
        var fallback = Defaults(name, title);
        try
        {
            var path = Path.Combine(directory, name + ".json");
            if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return fallback;
            var presentation = ToolJson.Deserialize<ToolPresentation>(File.ReadAllText(path));
            if (presentation is null) return fallback;
            if (string.IsNullOrEmpty(presentation.TransactionMode))
                presentation = presentation with { TransactionMode = "auto" };
            Validate(presentation);
            return presentation;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SerializationException or XmlException or ArgumentException or FormatException)
        {
            return fallback;
        }
    }

    public void Save(string name, ToolPresentation presentation)
    {
        using var storeLock = ToolStore.AcquirePresentationLock(directory);
        ToolStore.ValidateName(name);
        Validate(presentation);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name + ".json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.UTF8.GetBytes(ToolJson.Serialize(presentation));
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public string? Delete(string name)
    {
        using var storeLock = ToolStore.AcquirePresentationLock(directory);
        ToolStore.ValidateName(name);
        try
        {
            var path = Path.Combine(directory, name + ".json");
            if (File.Exists(path)) File.Delete(path);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return "Some local presentation data could not be removed.";
        }
    }

    public bool Move(IReadOnlyCollection<string> names, string name, int direction, Func<string, string?> title)
    {
        using var storeLock = ToolStore.AcquirePresentationLock(directory);
        if (names is null) throw new ArgumentNullException(nameof(names));
        if (title is null) throw new ArgumentNullException(nameof(title));
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        ToolStore.ValidateName(name);
        var presentations = names.Distinct(StringComparer.Ordinal).ToDictionary(candidate => candidate,
            candidate => Get(candidate, title(candidate)), StringComparer.Ordinal);
        var ordered = presentations.Keys.OrderBy(candidate => presentations[candidate].Order)
            .ThenBy(candidate => candidate, StringComparer.Ordinal).ToList();
        var index = ordered.IndexOf(name);
        if (index < 0 || index + direction < 0 || index + direction >= ordered.Count) return false;
        var neighbor = ordered[index + direction];
        ordered[index + direction] = name;
        ordered[index] = neighbor;
        for (var position = 0; position < ordered.Count; position++)
        {
            var current = ordered[position];
            if (presentations[current].Order != position)
                Save(current, presentations[current] with { Order = position });
        }
        return true;
    }

    public static void Validate(ToolPresentation presentation)
    {
        if (presentation is null) throw new ArgumentNullException(nameof(presentation));
        PackCanonicalJson.ValidateDisplayText(presentation.Label);
        if (string.IsNullOrWhiteSpace(presentation.Label) || presentation.Label.Length > 80)
            throw new ArgumentException("Display label must contain 1 to 80 characters.");
        if (presentation.Label.Any(char.IsControl)) throw new ArgumentException("Display label cannot contain control characters.");
        if (presentation.TransactionMode is not ("auto" or "group")) throw new ArgumentException("Transaction mode must be auto or group.");
        if (presentation.LastArguments is null || Encoding.UTF8.GetByteCount(presentation.LastArguments) > 65536)
            throw new ArgumentException("Last arguments exceed 64 KB.");
        using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(presentation.LastArguments), XmlDictionaryReaderQuotas.Max);
        if ((string?)XElement.Load(reader).Attribute("type") != "object") throw new ArgumentException("Last arguments must be an object.");
        foreach (var png in new[] { presentation.SmallPng, presentation.LargePng })
        {
            if (png is null || png.Length > 400000) throw new ArgumentException("Stored icon is too large.");
            if (png.Length != 0) Convert.FromBase64String(png);
        }
    }

    private const int MaxPackIconBytes = 64 * 1024;
    private static readonly uint[] PngCrcTable = BuildCrcTable();

    internal static void ValidatePackPng(string png, int size)
    {
        if (png.Length == 0 || png.Length > ((MaxPackIconBytes + 2) / 3) * 4 || png.Length % 4 != 0)
            throw new ArgumentException("Pack icon must contain bounded canonical Base64.");
        var padding = png.EndsWith("==", StringComparison.Ordinal) ? 2 : png.EndsWith("=", StringComparison.Ordinal) ? 1 : 0;
        if (png.Length / 4 * 3 - padding > MaxPackIconBytes) throw new ArgumentException("Pack icon exceeds 64 KiB.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(png); }
        catch (FormatException exception) { throw new ArgumentException("Pack icon is not valid Base64.", exception); }
        if (Convert.ToBase64String(bytes) != png) throw new ArgumentException("Pack icon must use canonical Base64.");
        if (bytes.Length < 45 || U32(bytes, 0) != 0x89504E47 || U32(bytes, 4) != 0x0D0A1A0A ||
            U32(bytes, 8) != 13 || U32(bytes, 12) != 0x49484452 || U32(bytes, 16) != size || U32(bytes, 20) != size)
            throw new ArgumentException($"Pack icon must be a {size} by {size} PNG.");

        var depth = bytes[24];
        var colour = bytes[25];
        var channels = colour switch
        {
            0 when depth is 1 or 2 or 4 or 8 or 16 => 1,
            2 when depth is 8 or 16 => 3,
            3 when depth is 1 or 2 or 4 or 8 => 1,
            4 when depth is 8 or 16 => 2,
            6 when depth is 8 or 16 => 4,
            _ => throw InvalidPng()
        };
        if (bytes[26] != 0 || bytes[27] != 0 || bytes[28] > 1 || !HasValidCrc(bytes, 12, 17)) throw InvalidPng();

        using var data = new MemoryStream();
        var sawData = false;
        var closedData = false;
        var paletteEntries = 0;
        var sawTransparency = false;
        byte[]? metadata = null;
        var remainingMetadata = MaxPackIconBytes;
        for (var offset = 33; offset <= bytes.Length - 12;)
        {
            var count = U32(bytes, offset);
            if (count > bytes.Length - offset - 12) throw InvalidPng();
            var length = (int)count;
            var chunk = U32(bytes, offset + 4);
            for (var typeOffset = offset + 4; typeOffset < offset + 8; typeOffset++)
                if (bytes[typeOffset] is not (>= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z'))
                    throw InvalidPng();
            if ((bytes[offset + 6] & 32) != 0 || !HasValidCrc(bytes, offset + 4, length + 4)) throw InvalidPng();
            if (sawData && chunk != 0x49444154) closedData = true;
            var payload = offset + 8;
            switch (chunk)
            {
                case 0x504C5445: // PLTE
                    if (sawData || paletteEntries > 0 || sawTransparency || colour is 0 or 4 ||
                        length is < 3 or > 768 || length % 3 != 0 || colour == 3 && length / 3 > 1 << depth)
                        throw InvalidPng();
                    paletteEntries = length / 3;
                    break;
                case 0x49444154: // IDAT
                    if (closedData || colour == 3 && paletteEntries == 0) throw InvalidPng();
                    sawData = true;
                    data.Write(bytes, payload, length);
                    break;
                case 0x49454E44: // IEND
                    if (length != 0 || !sawData || offset + 12 != bytes.Length) throw InvalidPng();
                    ValidatePngImage(data.GetBuffer(), (int)data.Length, size, depth * channels, bytes[28] != 0);
                    return;
                case 0x74524E53: // tRNS
                    if (sawData || sawTransparency || !(colour == 0 && length == 2 || colour == 2 && length == 6 ||
                        colour == 3 && length > 0 && length <= paletteEntries)) throw InvalidPng();
                    sawTransparency = true;
                    break;
                case 0x69434350: // iCCP
                case 0x7A545874: // zTXt
                case 0x69545874: // iTXt
                    remainingMetadata -= ValidatePngMetadata(bytes, payload, length, chunk == 0x69545874,
                        ref metadata, remainingMetadata);
                    break;
                default:
                    if ((bytes[offset + 4] & 32) == 0) throw InvalidPng();
                    break;
            }
            offset += length + 12;
        }
        throw InvalidPng();
    }

    private static void ValidatePngImage(byte[] data, int length, int size, int bitsPerPixel, bool interlaced)
    {
        var rowSizes = new List<int>(size * 2);
        if (interlaced)
        {
            AddPass(0, 0, 8, 8);
            AddPass(4, 0, 8, 8);
            AddPass(0, 4, 4, 8);
            AddPass(2, 0, 4, 4);
            AddPass(0, 2, 2, 4);
            AddPass(1, 0, 2, 2);
            AddPass(0, 1, 1, 2);
        }
        else AddPass(0, 0, 1, 1);
        var pixels = new byte[rowSizes.Sum()];
        if (InflatePng(data, 0, length, pixels) != pixels.Length) throw InvalidPng();
        var offset = 0;
        foreach (var row in rowSizes)
        {
            if (pixels[offset] > 4) throw InvalidPng();
            offset += row;
        }

        void AddPass(int left, int top, int horizontalStep, int verticalStep)
        {
            var width = (size - left + horizontalStep - 1) / horizontalStep;
            var rowSize = 1 + (width * bitsPerPixel + 7) / 8;
            for (var line = top; line < size; line += verticalStep) rowSizes.Add(rowSize);
        }
    }

    private static int ValidatePngMetadata(byte[] data, int offset, int length, bool international, ref byte[]? buffer, int limit)
    {
        var end = offset + length;
        var keywordEnd = Array.IndexOf(data, (byte)0, offset, length);
        if (keywordEnd < 0 || keywordEnd - offset is < 1 or > 79 || keywordEnd + (international ? 2 : 1) >= end)
            throw InvalidPng();
        var start = keywordEnd + 1;
        if (international)
        {
            var flag = data[start++];
            if (flag > 1 || data[start++] != 0) throw InvalidPng();
            for (var separator = 0; separator < 2; separator++)
            {
                var next = Array.IndexOf(data, (byte)0, start, end - start);
                if (next < 0) throw InvalidPng();
                start = next + 1;
            }
            if (flag == 0) return 0;
        }
        else if (data[start++] != 0) throw InvalidPng();
        buffer ??= new byte[MaxPackIconBytes];
        return InflatePng(data, start, end - start, buffer, limit);
    }

    private static int InflatePng(byte[] data, int start, int count, byte[] output, int? limit = null)
    {
        if (count < 6 || (data[start] & 15) != 8 || data[start] >> 4 > 7 ||
            (data[start] * 256 + data[start + 1]) % 31 != 0 || (data[start + 1] & 32) != 0) throw InvalidPng();
        using var input = new MemoryStream(data, start + 2, count - 6);
        try
        {
            using var inflater = new DeflateStream(input, CompressionMode.Decompress);
            var length = 0;
            var capacity = limit ?? output.Length;
            while (length < capacity)
            {
                var read = inflater.Read(output, length, capacity - length);
                if (read == 0) break;
                length += read;
            }
            if (inflater.ReadByte() != -1) throw InvalidPng();
            var low = 1U;
            var high = 0U;
            for (var index = 0; index < length; index++)
            {
                low = (low + output[index]) % 65521;
                high = (high + low) % 65521;
            }
            if ((high << 16 | low) != U32(data, start + count - 4)) throw InvalidPng();
            return length;
        }
        catch (InvalidDataException exception) { throw new ArgumentException("Pack icon contains invalid PNG compression.", exception); }
    }

    private static ArgumentException InvalidPng() => new("Pack icon contains invalid PNG structure or data.");

    private static uint U32(byte[] bytes, int offset) =>
        (uint)bytes[offset] << 24 | (uint)bytes[offset + 1] << 16 | (uint)bytes[offset + 2] << 8 | bytes[offset + 3];

    private static bool HasValidCrc(byte[] bytes, int start, int length)
    {
        var crc = uint.MaxValue;
        var end = start + length;
        for (var index = start; index < end; index++) crc = PngCrcTable[(crc ^ bytes[index]) & 255] ^ crc >> 8;
        return ~crc == U32(bytes, end);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var index = 0; index < table.Length; index++)
        {
            var crc = (uint)index;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) == 0 ? crc >> 1 : crc >> 1 ^ 0xEDB88320;
            table[index] = crc;
        }
        return table;
    }
}

public static class ToolRibbonSlots
{
    public const int Capacity = 24;
    public const int PanelCapacity = 8;
    public const int MoreCapacity = 16;

    public const string FullBannerText = "Ribbon is full (24/24). Take a tool off the ribbon to make room for another.";
    public const string PanelFullText = "Panel is full (8/8). The More menu still has free slots.";
    public const string LimitMessage = "All 24 ribbon slots are full (8 on the panel, 16 in More). Take one off the ribbon first.";

    public static ToolRibbonSummary Summarize(IReadOnlyList<string> assignedSlots)
    {
        if (assignedSlots is null) throw new ArgumentNullException(nameof(assignedSlots));
        var total = Math.Min(assignedSlots.Count, Capacity);
        var panel = Math.Min(total, PanelCapacity);
        return new ToolRibbonSummary(panel, Math.Max(0, total - PanelCapacity), total, Capacity, PanelCapacity, MoreCapacity, total >= Capacity);
    }

    public static ToolRibbonPlacement PlacementFor(string name, IReadOnlyList<string> assignedSlots)
    {
        if (assignedSlots is null) throw new ArgumentNullException(nameof(assignedSlots));
        for (var index = 0; index < assignedSlots.Count && index < Capacity; index++)
        {
            if (!string.Equals(assignedSlots[index], name, StringComparison.OrdinalIgnoreCase)) continue;
            return index < PanelCapacity ? ToolRibbonPlacement.Panel : ToolRibbonPlacement.MoreMenu;
        }
        return ToolRibbonPlacement.ListOnly;
    }

    public static string PlacementLabel(ToolRibbonPlacement placement) => placement switch
    {
        ToolRibbonPlacement.Panel => "Panel",
        ToolRibbonPlacement.MoreMenu => "More menu",
        _ => "List only"
    };

    public static string HeaderText(ToolRibbonSummary summary)
    {
        if (summary is null) throw new ArgumentNullException(nameof(summary));
        return $"{summary.TotalCount} of {summary.Capacity} on ribbon ({summary.PanelCount}/{summary.PanelCapacity} panel, {summary.MoreCount}/{summary.MoreCapacity} in More)";
    }

    public static string? CapacityNotice(ToolRibbonSummary summary)
    {
        if (summary is null) throw new ArgumentNullException(nameof(summary));
        if (summary.IsFull) return FullBannerText;
        return summary.PanelCount >= summary.PanelCapacity ? PanelFullText : null;
    }

    public static string MoreButtonText(int moreCount) => moreCount > 0 ? $"More (+{moreCount})" : "More";

    public static string ImportOverflowNotice(int listOnlyCount) => listOnlyCount == 1
        ? "1 imported tool was saved as List only because all 24 ribbon slots are full."
        : $"{listOnlyCount} imported tools were saved as List only because all 24 ribbon slots are full.";

    public static IReadOnlyList<string> Assign(IEnumerable<string> names, Func<string, ToolPresentation> presentation)
    {
        if (names is null) throw new ArgumentNullException(nameof(names));
        if (presentation is null) throw new ArgumentNullException(nameof(presentation));
        return names.Distinct(StringComparer.Ordinal).Select(name => (Name: name, Presentation: presentation(name)))
            .Where(tool => !tool.Presentation.Hidden)
            .OrderBy(tool => tool.Presentation.Order).ThenBy(tool => tool.Name, StringComparer.Ordinal)
            .Take(Capacity).Select(tool => tool.Name).ToArray();
    }
}

public enum ToolRibbonPlacement { Panel, MoreMenu, ListOnly }

public sealed record ToolRibbonSummary(int PanelCount, int MoreCount, int TotalCount, int Capacity, int PanelCapacity, int MoreCapacity, bool IsFull);

public sealed record ToolParameterField(string Name, string Label, string Type, string Description, bool Required,
    IReadOnlyList<object> Choices, string? Minimum, string? Maximum, int? MaxLength);

public sealed class ToolParameterForm
{
    private readonly string _schema;
    public IReadOnlyList<ToolParameterField> Fields { get; }

    public ToolParameterForm(string schema)
    {
        ToolArguments.ValidateSchema(schema);
        _schema = schema;
        using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(schema), XmlDictionaryReaderQuotas.Max);
        var root = XElement.Load(reader);
        var required = root.Element("required")?.Elements().Select(item => item.Value).ToArray() ?? [];
        Fields = root.Element("properties")?.Elements().Select(property => new ToolParameterField(
            (string?)property.Attribute("item") ?? property.Name.LocalName,
            property.Element("title")?.Value.Trim() ?? (string?)property.Attribute("item") ?? property.Name.LocalName,
            property.Element("type")!.Value,
            property.Element("description")?.Value ?? "",
            required.Contains((string?)property.Attribute("item") ?? property.Name.LocalName),
            property.Element("enum")?.Elements().Select(Value).ToArray() ?? [],
            property.Element("minimum")?.Value,
            property.Element("maximum")?.Value,
            property.Element("maxLength") is XElement maximumLength ? (int?)Math.Min(int.MaxValue, double.Parse(maximumLength.Value, CultureInfo.InvariantCulture)) : null)).ToArray() ?? [];
    }

    private static object Value(XElement element) => (string?)element.Attribute("type") switch
    {
        "boolean" => element.Value == "true",
        "number" => decimal.TryParse(element.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number.ToString("G29", CultureInfo.InvariantCulture)
            : double.Parse(element.Value, NumberStyles.Float, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture),
        _ => element.Value
    };

    public string Validate(IReadOnlyDictionary<string, string?> values)
    {
        if (values is null) throw new ArgumentNullException(nameof(values));
        var arguments = new Dictionary<string, object>();
        foreach (var pair in values)
        {
            var field = Fields.FirstOrDefault(candidate => candidate.Name == pair.Key)
                ?? throw new ArgumentException($"args.{pair.Key}: unknown parameter.");
            if (pair.Value is null || field.Choices.Count == 0 && string.IsNullOrWhiteSpace(pair.Value)) continue;
            object value;
            if (field.Type == "string") value = pair.Value;
            else if (field.Type == "boolean" && bool.TryParse(pair.Value, out var boolean)) value = boolean;
            else if (field.Type == "integer" && long.TryParse(pair.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) value = integer;
            else if (field.Type == "number" && double.TryParse(pair.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && !double.IsNaN(number) && !double.IsInfinity(number)) value = number;
            else throw new ArgumentException($"args.{field.Label}: expected {field.Type}.");
            arguments.Add(pair.Key, value);
        }
        var json = CodeResultLimiter.ToJson(arguments);
        ToolArguments.Validate(_schema, json, useFieldLabels: true);
        return json;
    }
}

public sealed class ToolRibbonSession
{
    private readonly HashSet<(string ApprovalBinding, string Transaction)> _confirmed = [];
    public bool RequiresReview(string approvalBinding, string transaction) => !_confirmed.Contains((approvalBinding, transaction));
    public void Confirm(string approvalBinding, string transaction) => _confirmed.Add((approvalBinding, transaction));
    public static string? Refusal(bool locked, string lockMessage, string? policyRefusal) => locked ? lockMessage : policyRefusal;
}
