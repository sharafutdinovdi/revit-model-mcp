namespace RevitModelMcp.Core.Export;

public static class NwcPathValidator
{
    private static string[] _trustedNetworkRoots = [];

    public static void ConfigureTrustedNetworkRoots(IEnumerable<string>? roots)
    {
        var normalizedRoots = (roots ?? []).Select(root =>
        {
            var normalized = root?.Replace('/', '\\').TrimEnd('\\');
            var parts = normalized?.Split(['\\'], StringSplitOptions.RemoveEmptyEntries);
            if (normalized is null || !normalized.StartsWith("\\\\", StringComparison.Ordinal) ||
                normalized.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
                normalized.StartsWith("\\\\.\\", StringComparison.Ordinal) ||
                parts is not { Length: 2 } || parts.Any(part => part is "." or ".." || part.Contains(':')))
                throw new ArgumentException("trustedNetworkRoots must contain UNC share roots such as \\\\server\\share.");
            return $"\\\\{parts[0]}\\{parts[1]}";
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        System.Threading.Volatile.Write(ref _trustedNetworkRoots, normalizedRoots);
    }

    public static void Validate(string path, IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        var normalized = EnsureAbsoluteNoTraversal(path, "path", trustedNetworkRoots);
        if (!normalized.EndsWith(".nwc", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("path must have the .nwc extension.");
        EnsureFileName(normalized, ".nwc", "path");
    }

    /// <summary>Validates a settings XML path: absolute, no traversal, trusted UNC share, .xml extension and a plain file name.</summary>
    public static string ValidateSettingsXml(string path, string label = "settings_xml", IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        var normalized = EnsureAbsoluteNoTraversal(path, label, trustedNetworkRoots);
        if (!normalized.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"{label} must have the .xml extension.");
        EnsureFileName(normalized, ".xml", label);
        return normalized;
    }

    /// <summary>Rejects a path whose file or any existing parent folder is a symbolic link, junction or other reparse point.</summary>
    public static void EnsureNoReparsePoint(string path, string label = "path")
    {
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException($"{label} must not use a symbolic link, junction or other reparse point.");
        }
    }

    private static void EnsureFileName(string normalized, string extension, string label)
    {
        var drive = normalized.Length >= 2 && normalized[1] == ':';
        var name = normalized.Substring(normalized.LastIndexOf('\\') + 1);
        if (name.Length <= extension.Length) throw new ArgumentException($"{label} must have a non-empty file name.");
        var stem = name.Substring(0, name.Length - extension.Length).Split('.')[0].ToUpperInvariant();
        if (IsReservedDeviceName(stem))
            throw new ArgumentException($"{label} contains an invalid file name.");
        if (normalized.Any(character => character < 32 || "<>\"|?*".Contains(character)))
            throw new ArgumentException($"{label} contains invalid characters.");
        if (normalized.Substring(drive ? 3 : 2).Contains(':'))
            throw new ArgumentException($"{label} contains invalid characters.");
        if (name.TrimEnd('.', ' ') != name) throw new ArgumentException($"{label} contains an invalid file name.");
    }

    public static bool IsReservedDeviceName(string stem) =>
        stem is "CON" or "PRN" or "AUX" or "NUL" ||
        stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
        stem[3] is >= '1' and <= '9';

    public static void EnsureSettingsXmlSize(long length)
    {
        if (length > 1024 * 1024)
            throw new ArgumentException("settings_xml exceeds the 1 MiB limit.");
    }

    /// <summary>Rejects empty, device and traversal paths, and UNC paths outside trusted shares. Returns the backslash-normalized path.</summary>
    public static string EnsureAbsoluteNoTraversal(string path, string label = "path", IReadOnlyCollection<string>? trustedNetworkRoots = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException($"{label} is required.");
        var normalized = path.Replace('/', '\\');
        if (normalized.StartsWith("\\\\?\\", StringComparison.Ordinal) || normalized.StartsWith("\\\\.\\", StringComparison.Ordinal))
            throw new ArgumentException("Device paths are not allowed.");
        var drive = normalized.Length >= 4 && char.IsLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\';
        var parts = normalized.Split(['\\'], StringSplitOptions.RemoveEmptyEntries);
        var unc = normalized.StartsWith("\\\\", StringComparison.Ordinal) && parts.Length >= 3;
        if (!drive && !unc) throw new ArgumentException($"{label} must be an absolute drive or UNC path.");
        if (normalized.Split('\\').Contains("..")) throw new ArgumentException($"{label} must not contain '..' segments.");
        if (unc)
        {
            var root = $"\\\\{parts[0]}\\{parts[1]}";
            var allowed = trustedNetworkRoots ?? System.Threading.Volatile.Read(ref _trustedNetworkRoots);
            if (!allowed.Any(item => string.Equals(item.Replace('/', '\\').TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"{label} is a network path. Add its share to trustedNetworkRoots in %LOCALAPPDATA%\\RevitModelMcp\\settings.json to allow it.");
        }
        return normalized;
    }
}
