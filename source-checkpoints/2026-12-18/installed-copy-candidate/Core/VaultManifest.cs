using System.Security.Cryptography;
using System.Text.Json;

namespace WinVal.Shared;

public sealed record VaultManifestEntry(string RelativePath, long Size, DateTimeOffset ModifiedUtc, string Sha256);

/// <summary>A content-integrity snapshot, not proof of vault identity or authenticated metadata.</summary>
public static class VaultManifest
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static VaultManifestEntry[] Capture(string folder, CancellationToken cancellationToken = default)
    {
        string root = Absolute(folder);
        CheckDirectoryChain(root);
        var files = new List<VaultManifestEntry>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            NoLinks(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((NoLinks(path) & FileAttributes.Directory) != 0)
                {
                    pending.Push(path);
                    continue;
                }
                var before = new FileInfo(path);
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                DateTime modified = before.LastWriteTimeUtc;
                long size = file.Length;
                byte[] hash = HashFile(file, cancellationToken);
                if (file.Length != size || File.GetLastWriteTimeUtc(path) != modified)
                    throw new IOException("A file changed while creating the manifest.");
                files.Add(new(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'),
                    size, new DateTimeOffset(modified), Convert.ToHexString(hash).ToLowerInvariant()));
            }
        }
        return Validate(files);
    }

    public static bool Verify(string folder, IEnumerable<VaultManifestEntry> expected,
        CancellationToken cancellationToken = default) =>
        Capture(folder, cancellationToken).SequenceEqual(Validate(expected));

    public static VaultManifestEntry[] Read(string manifestPath)
    {
        string path = Absolute(manifestPath);
        CheckDirectoryChain(Path.GetDirectoryName(path) ?? throw InvalidManifest());
        NoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 3 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw InvalidManifest();
        var entries = new List<VaultManifestEntry>();
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) throw InvalidManifest();
            int fields = 0;
            string? relativePath = null;
            string? hash = null;
            long size = -1;
            DateTimeOffset modified = default;
            foreach (var prop in entry.EnumerateObject())
            {
                int field;
                switch (prop.Name)
                {
                    case "relativePath" when prop.Value.ValueKind == JsonValueKind.String:
                        field = 1; relativePath = prop.Value.GetString(); break;
                    case "size" when prop.Value.ValueKind == JsonValueKind.Number
                                     && prop.Value.TryGetInt64(out size):
                        field = 2; break;
                    case "modifiedUtc" when prop.Value.ValueKind == JsonValueKind.String
                                            && prop.Value.TryGetDateTimeOffset(out modified):
                        field = 4; break;
                    case "sha256" when prop.Value.ValueKind == JsonValueKind.String:
                        field = 8; hash = prop.Value.GetString(); break;
                    default: throw InvalidManifest();
                }
                if ((fields & field) != 0) throw InvalidManifest();
                fields |= field;
            }
            if (fields != 15 || relativePath is null || hash is null) throw InvalidManifest();
            entries.Add(new(relativePath, size, modified, hash));
        }
        return Validate(entries);
    }

    public static void WriteAtomic(string manifestPath, IEnumerable<VaultManifestEntry> entries)
    {
        string path = Absolute(manifestPath);
        string parent = Path.GetDirectoryName(path) ?? throw InvalidManifest();
        CheckDirectoryChain(parent);
        VaultManifestEntry[] verified = Validate(entries);
        string temp = Path.Combine(parent, ".prifol-manifest-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool ownsTemp = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
                writer.WriteStartArray();
                foreach (var entry in verified)
                {
                    writer.WriteStartObject();
                    writer.WriteString("relativePath", entry.RelativePath);
                    writer.WriteNumber("size", entry.Size);
                    writer.WriteString("modifiedUtc", entry.ModifiedUtc.UtcDateTime);
                    writer.WriteString("sha256", entry.Sha256);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.Flush();
                stream.Flush(true);
            }
            CheckDirectoryChain(parent);
            NoLinks(temp);
            if (Path.Exists(path) || new FileInfo(path).LinkTarget is not null) NoLinks(path);
            File.Move(temp, path, overwrite: true); // Same-directory replacement of one file.
            ownsTemp = false;
        }
        finally
        {
            if (ownsTemp)
            {
                try { CheckDirectoryChain(parent); File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static VaultManifestEntry[] Validate(IEnumerable<VaultManifestEntry> entries)
    {
        var seen = new HashSet<string>(Paths);
        var verified = new List<VaultManifestEntry>();
        foreach (var entry in entries)
        {
            if (entry.RelativePath is null || entry.RelativePath.IndexOfAny(['\\', ':', '\0']) >= 0 ||
                entry.RelativePath.Split('/').Any(s => s.Length == 0 || s is "." or "..") ||
                !seen.Add(entry.RelativePath) || entry.Size < 0 || entry.ModifiedUtc.Offset != TimeSpan.Zero ||
                entry.Sha256 is null || entry.Sha256.Length != 64 || !entry.Sha256.All(Uri.IsHexDigit))
                throw InvalidManifest();
            verified.Add(entry with { Sha256 = entry.Sha256.ToLowerInvariant() });
        }
        return verified.OrderBy(e => e.RelativePath, StringComparer.Ordinal).ToArray();
    }

    private static byte[] HashFile(Stream stream, CancellationToken cancellationToken)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        int count;
        while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            digest.AppendData(buffer, 0, count);
        }
        return digest.GetHashAndReset();
    }

    private static string Absolute(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("Choose an absolute path.");
        return Path.GetFullPath(path);
    }

    private static void CheckDirectoryChain(string directory)
    {
        for (DirectoryInfo? item = new(directory); item is not null; item = item.Parent)
        {
            if (!item.Exists) throw new DirectoryNotFoundException("The selected folder is unavailable.");
            NoLinks(item.FullName);
        }
    }

    private static FileAttributes NoLinks(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Linked folders and files are not allowed in this operation.");
        return attributes;
    }

    private static InvalidDataException InvalidManifest() => new("Invalid vault manifest.");
}
