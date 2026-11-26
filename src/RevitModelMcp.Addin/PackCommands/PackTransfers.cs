using System.IO;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.PackCommands;

[DataContract]
internal sealed record PackStageRequest(
    [property: DataMember(Name = "transferId", IsRequired = true)] string TransferId,
    [property: DataMember(Name = "inputName", EmitDefaultValue = false)] string? InputName,
    [property: DataMember(Name = "name", IsRequired = true)] string Name,
    [property: DataMember(Name = "sha256", IsRequired = true)] string Sha256,
    [property: DataMember(Name = "bytes", IsRequired = true)] long Bytes,
    [property: DataMember(Name = "offset", IsRequired = true)] long Offset,
    [property: DataMember(Name = "data", IsRequired = true)] string Data);

[DataContract]
internal sealed record PackFetchRequest(
    [property: DataMember(Name = "artifactId", IsRequired = true)] string ArtifactId,
    [property: DataMember(Name = "offset", IsRequired = true)] long Offset);

[DataContract]
internal sealed record PackTransferResponse(
    [property: DataMember(Name = "status", IsRequired = true)] string Status,
    [property: DataMember(Name = "artifact", EmitDefaultValue = false)] PackArtifact? Artifact = null,
    [property: DataMember(Name = "data", EmitDefaultValue = false)] string? Data = null);

internal sealed record PackTransferInput(string Sha256, string? Extension, string? InputName = null);

internal sealed class PackTransfers : IDisposable
{
    private const int ChunkBytes = 128 * 1024;
    private const long StorageBudget = 512_000_000;
    private readonly object _sync = new();
    private readonly Dictionary<string, Transfer> _transfers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ArtifactFile> _artifacts = new(StringComparer.Ordinal);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ModelMcp-{Guid.NewGuid():N}");
    private long _bytes;

    internal string Grant(PackBridgeScope scope, IReadOnlyList<PackTransferInput> inputs, long maximumBytes, Func<string?> refusal)
    {
        if (inputs.Count is < 1 or > 32 || maximumBytes is < 1 or > 50_000_000) throw new ArgumentException("Invalid pack transfer bounds.");
        if (inputs.Any(input => !IsDigest(input.Sha256))) throw new ArgumentException("A SHA-256 digest must contain 64 lowercase hexadecimal characters.");
        lock (_sync)
        {
            Sweep();
            if (_transfers.Count >= 100) throw new InvalidOperationException("Too many pack transfers are active.");
            var id = Guid.NewGuid().ToString("N");
            _transfers.Add(id, new(scope, inputs, maximumBytes, refusal, DateTimeOffset.UtcNow.AddMinutes(10)));
            return id;
        }
    }

    internal PackTransferResponse Stage(PackBridgeScope scope, PackStageRequest request)
    {
        lock (_sync)
        {
            Sweep();
            if (!_transfers.TryGetValue(request.TransferId, out var transfer) || transfer.Scope != scope)
                throw new InvalidOperationException("The transfer expired or is not available to this client.");
            if (transfer.Refusal() is string refusal) throw new InvalidOperationException(refusal);
            var input = transfer.Inputs.FirstOrDefault(item => item.Sha256 == request.Sha256 && item.InputName == request.InputName);
            if (request.Bytes > 16 * 1024 * 1024 && input?.Extension is null)
                throw new InvalidDataException("A pack file exceeds 16 MiB.");
            if (input is null || !SafeName(request.Name) || (input.Extension is null
                    ? !request.Name.EndsWith(".mcptools.json", StringComparison.OrdinalIgnoreCase)
                    : !request.Name.EndsWith(input.Extension, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The staged file does not match the reviewed name and digest.");
            if (request.Bytes < 0 || request.Bytes > transfer.Maximum || request.Data.Length > (ChunkBytes + 2) / 3 * 4)
                throw new InvalidDataException("The staged file exceeds the transfer limit.");
            var chunk = Convert.FromBase64String(request.Data);
            if (chunk.Length > ChunkBytes || request.Offset < 0 || request.Offset > request.Bytes - chunk.Length ||
                chunk.Length == 0 && request.Bytes != 0 || Convert.ToBase64String(chunk) != request.Data)
                throw new InvalidDataException("Invalid pack transfer chunk.");
            if (!transfer.Files.TryGetValue(input, out var file))
            {
                if (request.Offset != 0 || request.Bytes > transfer.Maximum - transfer.Bytes || request.Bytes > StorageBudget - _bytes)
                    throw new InvalidDataException("Invalid starting offset or transfer storage limit exceeded.");
                var artifact = new PackArtifact(Guid.NewGuid().ToString("N"), request.Name, request.Sha256, request.Bytes);
                file = new ArtifactFile(scope, artifact, NewPath(artifact.ArtifactId), transfer.Deadline);
                using (new FileStream(file.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                transfer.Files.Add(input, file);
                transfer.Bytes += request.Bytes;
                _bytes += request.Bytes;
            }
            if (file.Complete || file.Metadata.Name != request.Name || file.Metadata.Bytes != request.Bytes || file.Written != request.Offset)
                throw new InvalidDataException("The chunk does not continue the same reviewed transfer.");
            using (var stream = OpenSafe(file.Path, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                if (stream.Length != request.Offset) throw new InvalidDataException("The staged file changed during transfer.");
                stream.Position = request.Offset;
                stream.Write(chunk, 0, chunk.Length);
                if (request.Offset + chunk.Length == request.Bytes) stream.Flush(flushToDisk: true);
            }
            file.Written += chunk.Length;
            if (file.Written < request.Bytes) return new("staging");
            using (OpenVerified(file)) { }
            file.Complete = true;
            _artifacts.Add(file.Metadata.ArtifactId, file);
            return new("staged", file.Metadata);
        }
    }

    internal PackTransferResponse Fetch(PackBridgeScope scope, PackFetchRequest request)
    {
        lock (_sync)
        {
            Sweep();
            if (!_artifacts.TryGetValue(request.ArtifactId, out var file) || file.Scope != scope || !file.Downloadable)
                throw new InvalidOperationException("The artifact expired or is not available to this client.");
            if (request.Offset < 0 || request.Offset > file.Metadata.Bytes) throw new ArgumentException("Invalid artifact offset.");
            using var stream = OpenSafe(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != file.Metadata.Bytes) throw new InvalidDataException("The managed artifact changed.");
            stream.Position = request.Offset;
            var buffer = new byte[(int)Math.Min(ChunkBytes, file.Metadata.Bytes - request.Offset)];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = stream.Read(buffer, count, buffer.Length - count);
                if (read == 0) throw new EndOfStreamException("The managed artifact ended unexpectedly.");
                count += read;
            }
            return new("ok", file.Metadata, Convert.ToBase64String(buffer));
        }
    }

    internal Stream OpenInput(PackBridgeScope scope, PackArtifact artifact, string? transferId = null)
    {
        lock (_sync)
        {
            Sweep();
            if (!_artifacts.TryGetValue(artifact.ArtifactId, out var file) || file.Scope != scope || file.Downloadable || file.Metadata != artifact ||
                transferId is not null && (!_transfers.TryGetValue(transferId, out var transfer) || !transfer.Files.ContainsValue(file)))
                throw new InvalidOperationException("The staged input does not belong to this request.");
            return OpenVerified(file);
        }
    }

    internal PackArtifact Publish(PackBridgeScope scope, string name, Stream source, long maxBytes)
    {
        if (!SafeName(name) || maxBytes < 1 || maxBytes > 100_000_000) throw new ArgumentException("Invalid managed artifact name or limit.");
        lock (_sync)
        {
            Sweep();
            var id = Guid.NewGuid().ToString("N");
            var path = NewPath(id);
            try
            {
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[ChunkBytes];
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        if (output.Length + read > Math.Min(maxBytes, StorageBudget - _bytes))
                            throw new InvalidDataException("The managed artifact exceeds the publication limit.");
                        output.Write(buffer, 0, read);
                    }
                    output.Flush(flushToDisk: true);
                }
                using var verify = OpenSafe(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var artifact = new PackArtifact(id, name, Hash(verify), verify.Length);
                _artifacts.Add(id, new(scope, artifact, path, DateTimeOffset.UtcNow.AddHours(24)) { Complete = true, Downloadable = true });
                _bytes += artifact.Bytes;
                return artifact;
            }
            catch
            {
                File.Delete(path);
                throw;
            }
        }
    }

    private string NewPath(string id)
    {
        Directory.CreateDirectory(_root);
        if ((File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The artifact directory is not available.");
        return Path.Combine(_root, id);
    }

    private FileStream OpenSafe(string path, FileMode mode, FileAccess access, FileShare share)
    {
        if ((File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new IOException("The managed artifact is not a regular file.");
        return new FileStream(path, mode, access, share);
    }

    private FileStream OpenVerified(ArtifactFile file)
    {
        var stream = OpenSafe(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length != file.Metadata.Bytes || Hash(stream) != file.Metadata.Sha256)
                throw new InvalidDataException("The staged file digest does not match.");
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static string Hash(Stream source)
    {
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(source)).Replace("-", "").ToLowerInvariant();
    }

    internal static bool IsDigest(string digest) => digest.Length == 64 && digest.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool SafeName(string name)
    {
        if (name.Length is < 1 or > 180 || name is "." or ".." || name.Trim() != name || name.EndsWith(".", StringComparison.Ordinal) ||
            name.Any(character => char.IsControl(character) || "<>:\"/\\|?*".IndexOf(character) >= 0)) return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
               !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                 char.IsDigit(stem[3]));
    }

    private void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in _transfers.Where(item => item.Value.Deadline <= now).ToArray())
        {
            foreach (var file in entry.Value.Files.Values) Remove(file);
            _transfers.Remove(entry.Key);
        }
        foreach (var file in _artifacts.Values.Where(file => file.Downloadable && file.Deadline <= now).ToArray()) Remove(file);
    }

    private void Remove(ArtifactFile file)
    {
        if (Directory.Exists(_root) && (File.GetAttributes(_root) & FileAttributes.ReparsePoint) == 0)
            File.Delete(file.Path);
        _artifacts.Remove(file.Metadata.ArtifactId);
        _bytes -= file.Metadata.Bytes;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var file in _transfers.Values.SelectMany(transfer => transfer.Files.Values)) Remove(file);
            foreach (var file in _artifacts.Values.ToArray()) Remove(file);
            _transfers.Clear();
            if (Directory.Exists(_root) && (File.GetAttributes(_root) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(_root, recursive: false);
        }
    }

    private sealed record Transfer(PackBridgeScope Scope, IReadOnlyList<PackTransferInput> Inputs, long Maximum,
        Func<string?> Refusal, DateTimeOffset Deadline)
    {
        internal Dictionary<PackTransferInput, ArtifactFile> Files { get; } = new();
        internal long Bytes { get; set; }
    }

    private sealed record ArtifactFile(PackBridgeScope Scope, PackArtifact Metadata, string Path, DateTimeOffset Deadline)
    {
        internal bool Downloadable { get; init; }
        internal bool Complete { get; set; }
        internal long Written { get; set; }
    }
}
