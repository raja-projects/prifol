using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using WinVal.Shared;

namespace WinVal.VaultOnly;

public sealed record UninstallExportReceipt(string ExportPath, int Files);
public sealed class IncompleteUninstallExportException(string stagingPath, Exception cause)
    : IOException("Export not verified. A private staging folder may contain partial plaintext; uninstall must not proceed.", cause)
{
    public string StagingPath { get; } = stagingPath;
}

/// <summary>Exports one flat, ordinary folder. Never uninstall, overwrite, or remove anything.</summary>
public static class VerifiedUninstallExport
{
    // The caller must hold the WinVal operation lock and supply a user-controlled existing
    // destination parent on a separate, local NTFS volume, with no untrusted directory writers.
    // The lease must attest the mounted encrypted volume, not a drive letter alone.
    // This legacy export helper is flat-only; current uninstall uses the recursive UninstallTree.
    public static UninstallExportReceipt Export(IVerifiedVaultLease lease, string folder, string destination,
        IEnumerable<VaultManifestEntry> expected, CancellationToken cancel = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        CheckName(folder);
        if (!Path.IsPathFullyQualified(destination)) throw new IOException("Choose an absolute export path.");
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string parent = Path.GetDirectoryName(destination) ?? throw new IOException("Choose a new folder.");
        CheckName(Path.GetFileName(destination));
        lease.Recheck();
        string sourceVolume = Path.GetPathRoot(lease.Root)!;
        string destinationVolume = Path.GetPathRoot(destination)!;
        if (sourceVolume.Length != 3 || destinationVolume.Length != 3 ||
            string.Equals(sourceVolume, destinationVolume, StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(destinationVolume).DriveType != DriveType.Fixed ||
            !string.Equals(new DriveInfo(destinationVolume).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a separate local NTFS export volume.");

        using var parentPins = new Pins();
        foreach (var directory in Parents(parent)) parentPins.Add(OpenDirectory(directory, strict: false));
        RejectExisting(destination);
        string source = Path.Combine(lease.Root, folder);
        using var sourcePin = OpenDirectory(source, strict: true);
        using var parentProbe = OpenDirectory(parent, strict: false);
        if (Info(sourcePin).Serial == Info(parentProbe).Serial)
            throw new IOException("Source and export must be on separate volumes.");
        var entries = expected.OrderBy(x => x.RelativePath, StringComparer.Ordinal).ToArray();
        if (entries.Length == 0 || entries.Length > 4096)
            throw new IOException("The exporter requires a non-empty folder of at most 4096 ordinary files.");
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            CheckName(entry.RelativePath);
            if (!unique.Add(entry.RelativePath) || entry.Size < 0 || entry.ModifiedUtc.Offset != TimeSpan.Zero ||
                entry.Sha256 is null || entry.Sha256.Length != 64 || !entry.Sha256.All(Uri.IsHexDigit))
                throw new IOException("Invalid export manifest.");
        }

        using var sources = new Pins();
        var opened = new List<FileStream>(entries.Length);
        CheckNames(source, entries);
        foreach (var entry in entries)
        {
            cancel.ThrowIfCancellationRequested();
            var input = OpenFile(Path.Combine(source, entry.RelativePath));
            sources.Add(input);
            opened.Add(input);
            if (input.Length != entry.Size || !Digest(input, cancel).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase) ||
                Modified(input.SafeFileHandle) != entry.ModifiedUtc.UtcDateTime)
                throw new IOException("The stored manifest did not match a source file.");
            input.Position = 0;
        }

        string stage = Path.Combine(parent, ".winval-export-incomplete-" + Guid.NewGuid().ToString("N"));
        // CreateDirectoryW is exclusive; managed Directory.CreateDirectory silently accepts an existing path.
        MakeDirectory(stage);
        try
        {
            string files = Path.Combine(stage, "files");
            using (var stagePin = OpenDirectory(stage, strict: true))
            {
                MakeDirectory(files);
                using var filesPin = OpenDirectory(files, strict: true);
                for (int i = 0; i < entries.Length; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    var entry = entries[i];
                    string target = Path.Combine(files, entry.RelativePath);
                    using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        byte[] buffer = new byte[128 * 1024];
                        int count;
                        while ((count = opened[i].Read(buffer)) != 0)
                        {
                            cancel.ThrowIfCancellationRequested();
                            output.Write(buffer, 0, count);
                        }
                        output.Flush(true);
                    }
                    File.SetLastWriteTimeUtc(target, entry.ModifiedUtc.UtcDateTime);
                }

                string path = Path.Combine(stage, "manifest.json");
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
                    writer.WriteStartArray();
                    foreach (var entry in entries)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("relativePath", entry.RelativePath);
                        writer.WriteNumber("size", entry.Size);
                        writer.WriteString("modifiedUtc", entry.ModifiedUtc.UtcDateTime);
                        writer.WriteString("sha256", entry.Sha256.ToLowerInvariant());
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.Flush();
                    stream.Flush(true);
                }
                PublishVerifiedStage(stage, entries,
                    () => { CheckNames(source, entries); lease.Recheck(); },
                    () =>
                    {
                        filesPin.Dispose();
                        stagePin.Dispose();
                        // Same parent, no COPY_ALLOWED or REPLACE_EXISTING. A late collision fails closed.
                        if (!MoveFileExW(stage, destination, 8))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                    }, cancel);
            }
            return new(destination, entries.Length);
        }
        catch (Exception ex)
        {
            // Intentionally retain unpublished partial data for explicit handling. No automatic deletion.
            throw new IncompleteUninstallExportException(stage, ex);
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> to a new folder, keeping every relative path.
    /// Returns only after the destination matches a fresh manifest. Never deletes the source.
    /// </summary>
    public static UninstallExportReceipt ExportDirectory(string source, string destination)
    {
        if (!Path.IsPathFullyQualified(source) || !Path.IsPathFullyQualified(destination))
            throw new IOException("Choose absolute export paths.");
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (SamePath(source, destination) || LivesInside(source, destination) || LivesInside(destination, source))
            throw new IOException("The export folder must be a new folder outside the source.");
        VaultManifestEntry[] expected = VaultManifest.Capture(source);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The destination already exists.");
        bool created = false;
        try
        {
            Directory.CreateDirectory(destination);
            created = true;
            foreach (var entry in expected)
            {
                string relative = LocalRelative(entry.RelativePath);
                string from = Path.Combine(source, relative);
                string to = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(from, to, overwrite: false);
                File.SetLastWriteTimeUtc(to, entry.ModifiedUtc.UtcDateTime);
            }
            if (!VaultManifest.Verify(destination, expected) || !VaultManifest.Verify(source, expected))
                throw new IOException("Export verification failed. Nothing was removed.");
            return new(destination, expected.Length);
        }
        catch (Exception ex) when (created && ex is not IncompleteUninstallExportException)
        {
            try { Directory.Delete(destination, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>True when <paramref name="candidate"/> is the install root or a path inside it.</summary>
    public static bool LivesInsideInstallRoot(string installRoot, string candidate)
    {
        if (!Path.IsPathFullyQualified(installRoot) || !Path.IsPathFullyQualified(candidate))
            throw new IOException("Choose absolute paths.");
        return LivesInside(Path.GetFullPath(installRoot), Path.GetFullPath(candidate));
    }

    private static bool LivesInside(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        string relative = Path.GetRelativePath(root, path);
        if (relative == ".") return true;
        if (Path.IsPathRooted(relative)) return false;
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string LocalRelative(string relative)
    {
        if (relative.Contains('\\', StringComparison.Ordinal) ||
            relative.Split('/').Any(s => s.Length == 0 || s is "." or ".."))
            throw new IOException("Invalid export path.");
        return relative.Replace('/', Path.DirectorySeparatorChar);
    }

    // Shared final gate; publisher must be a no-replace same-parent rename.
    // Remaining TOCTOU protection relies on the private destination contract.
    internal static void PublishVerifiedStage(string stage, VaultManifestEntry[] expected,
        Action recheckSource, Action publish, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        recheckSource();
        string[] names = Directory.EnumerateFileSystemEntries(stage).Take(3)
            .Select(path => Path.GetFileName(path)!).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (!names.SequenceEqual(new[] { "files", "manifest.json" }))
            throw new IOException("The staging folder contains unexpected or missing entries.");
        string files = Path.Combine(stage, "files");
        CheckNames(files, expected);
        var roundTripped = VaultManifest.Read(Path.Combine(stage, "manifest.json"));
        if (!roundTripped.SequenceEqual(expected.Select(x => x with { Sha256 = x.Sha256.ToLowerInvariant() })) ||
            !VaultManifest.Verify(files, roundTripped, cancellationToken))
            throw new IOException("The staged tree or manifest did not verify.");
        cancellationToken.ThrowIfCancellationRequested();
        publish();
    }

    private static IEnumerable<string> Parents(string directory)
    {
        var path = new Stack<string>();
        for (DirectoryInfo? p = new(directory); p is not null; p = p.Parent) path.Push(p.FullName);
        return path;
    }

    private static void CheckNames(string source, VaultManifestEntry[] expected)
    {
        var actual = Directory.EnumerateFileSystemEntries(source).Take(expected.Length + 1)
            .Select(path => Path.GetFileName(path)!).OrderBy(x => x, StringComparer.Ordinal);
        if (!actual.SequenceEqual(expected.Select(x => x.RelativePath)))
            throw new IOException("The source contains entries not covered by the manifest, or entries are missing.");
    }

    internal static void CheckName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 160 || name[0] == ' ' || name.EndsWith(' ') || name.EndsWith('.') ||
            name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c)) ||
            System.Text.RegularExpressions.Regex.IsMatch(name.Split('.')[0].TrimEnd(),
                @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]|CONIN\$|CONOUT\$)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new IOException("Unsupported export path segment.");
    }

    private static void RejectExisting(string path)
    {
        try { File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        throw new IOException("The destination already exists.");
    }

    private static void MakeDirectory(string path)
    {
        if (!CreateDirectoryW(path, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static SafeFileHandle OpenDirectory(string path, bool strict) => Open(path, true, strict);
    private static FileStream OpenFile(string path)
    {
        var h = Open(path, false, true);
        try { return new FileStream(h, FileAccess.Read); }
        catch { h.Dispose(); throw; }
    }

    private static SafeFileHandle Open(string path, bool directory, bool strict)
    {
        var handle = CreateFileW(path, directory ? 0x80u : 0x80000000u, directory ? 3u : 1u, IntPtr.Zero, 3,
            0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }
        try
        {
            var info = Info(handle);
            const uint dir = 0x10, reparse = 0x400, ordinary = 0x20 | 0x80 | 0x2000;
            if ((info.Attributes & reparse) != 0 || ((info.Attributes & dir) != 0) != directory ||
                (strict && (info.Attributes & ~(ordinary | (directory ? dir : 0))) != 0) ||
                (!directory && info.Links != 1))
                throw new IOException("Unsupported linked or special filesystem entry.");
            if (strict) CheckStreams(handle, directory);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static DateTime Modified(SafeFileHandle handle)
    {
        var i = Info(handle);
        return DateTime.FromFileTimeUtc(((long)i.ModifiedHigh << 32) | i.ModifiedLow);
    }

    private static NativeInfo Info(SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var value) ? value : throw new Win32Exception(Marshal.GetLastWin32Error());

    private static void CheckStreams(SafeFileHandle h, bool directory)
    {
        byte[] bytes = new byte[16384];
        if (!GetFileInformationByHandleEx(h, 7, bytes, (uint)bytes.Length))
        {
            int error = Marshal.GetLastWin32Error();
            if (directory && error == 38) return;
            throw new Win32Exception(error);
        }
        int next = BitConverter.ToInt32(bytes, 0), count = BitConverter.ToInt32(bytes, 4);
        if (directory ? next != 0 || count != 0 :
            next != 0 || count <= 0 || count > 512 || count % 2 != 0 ||
            Encoding.Unicode.GetString(bytes, 24, count) != "::$DATA")
            throw new IOException("Alternate data streams are unsupported.");
    }

    private static string Digest(Stream input, CancellationToken cancel)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            cancel.ThrowIfCancellationRequested();
            digest.AppendData(buffer, 0, count);
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    private sealed class Pins : IDisposable
    {
        private readonly Stack<IDisposable> list = new();
        public void Add(IDisposable item) => list.Push(item);
        public void Dispose() { while (list.TryPop(out var item)) item.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInfo
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, ModifiedLow, ModifiedHigh;
        public uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool MoveFileExW(string from, string to, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out NativeInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int cls, [Out] byte[] info, uint bytes);
}
