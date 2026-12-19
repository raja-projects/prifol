using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using WinVal.Shared;

namespace WinVal.VaultOnly;

/// <summary>Verified, no-overwrite uninstall export. The source is not removed by export.</summary>
public static class UninstallTree
{
    public sealed record FileProof(long Bytes, long ModifiedUtcTicks, string Sha256);
    public sealed record TreeProof(string[] Directories, VaultManifestEntry[] Files)
    {
        public long Bytes => Files.Sum(f => f.Size);
    }

    public static bool ExplicitlyDeleteContainer(string? answer) =>
        string.Equals(answer?.Trim(), "delete", StringComparison.OrdinalIgnoreCase);

    public static void RequirePrivateLocalParent(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("Choose an existing absolute local export folder.");
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (OperatingSystem.IsWindows() &&
            (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Choose a fixed local NTFS export folder, not a network or removable drive.");
        CheckParents(path);
        if (!OperatingSystem.IsWindows()) return;
        foreach (string variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            string? cloud = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrEmpty(cloud) && Path.IsPathFullyQualified(cloud) &&
                VerifiedUninstallExport.LivesInsideInstallRoot(cloud, path))
                throw new IOException("Choose a private folder outside OneDrive.");
        }
        for (DirectoryInfo? d = new(path); d is not null; d = d.Parent)
            if (d.Name.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a private folder outside OneDrive.");
    }

    public static TreeProof Export(string source, string destination, Func<string, FileAttributes, bool>? exclude = null,
        Action? checkSource = null)
    {
        checkSource?.Invoke();
        string parent = Path.GetDirectoryName(destination) ?? throw new IOException("Choose a new export destination.");
        using var exportParent = PinPrivateLocalFolder(parent);
        using var sourceRoot = OperatingSystem.IsWindows() ? PinParents(source) : null;
        if (VerifiedUninstallExport.LivesInsideInstallRoot(source, destination) ||
            VerifiedUninstallExport.LivesInsideInstallRoot(destination, source))
            throw new IOException("The export destination must be separate from the source.");
        var expected = Capture(source, exclude);
        CreateNewDirectory(destination);
        using var exportRoot = PinPrivateLocalFolder(destination);
        foreach (string relative in expected.Directories)
            CreateNewDirectory(Path.Combine(destination, Local(relative)));
        foreach (var entry in expected.Files)
        {
            checkSource?.Invoke();
            RequirePrivateLocalParent(parent);
            string from = Path.Combine(source, Local(entry.RelativePath));
            string to = Path.Combine(destination, Local(entry.RelativePath));
            using var fromParents = OperatingSystem.IsWindows() ? PinParents(Path.GetDirectoryName(from)!) : null;
            using var toParents = PinPrivateLocalFolder(Path.GetDirectoryName(to)!);
            CheckParents(Path.GetDirectoryName(from)!);
            CheckRegular(from);
            using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            File.SetLastWriteTimeUtc(to, entry.ModifiedUtc.UtcDateTime);
        }
        checkSource?.Invoke();
        RequirePrivateLocalParent(parent);
        RequireMatch(expected, Capture(source, exclude));
        RequireMatch(expected, Capture(destination));
        return expected;
    }

    public static void VerifyExport(string destination, TreeProof expected)
    {
        using var hold = PinPrivateLocalFolder(destination);
        RequireMatch(expected, Capture(destination));
    }

    public static void VerifySource(string source, TreeProof expected, Func<string, FileAttributes, bool>? exclude = null) =>
        RequireMatch(expected, Capture(source, exclude));

    public static void RemoveVerifiedInstallation(string source, string verifiedDestination, TreeProof expected)
    {
        VerifySource(source, expected);
        using var hold = PinPrivateLocalFolder(verifiedDestination);
        VerifyExport(verifiedDestination, expected);
        // Never recursively remove unknown paths; a late additional entry prevents directory removal.
        foreach (var e in expected.Files)
        {
            var proof = new FileProof(e.Size, e.ModifiedUtc.UtcDateTime.Ticks, e.Sha256);
            string relative = Local(e.RelativePath);
            string target = Path.Combine(verifiedDestination, relative);
            using var targetParents = PinPrivateLocalFolder(Path.GetDirectoryName(target)!);
            if (ReadFile(target) != proof)
                throw new IOException("The exported file changed before removal. Remaining originals were retained.");
            DeleteExactFile(Path.Combine(source, relative), proof);
        }
        foreach (string relative in expected.Directories.Reverse())
            RemoveEmptyDirectory(Path.Combine(source, Local(relative)));
        RemoveEmptyDirectory(source);
    }

    public static string MoveKeptContainer(string file, string destination, FileProof expected)
    {
        string parent = Path.GetDirectoryName(destination) ?? throw new IOException("Choose a new container path.");
        RequirePrivateLocalParent(parent);
        if (!string.Equals(Path.GetPathRoot(file), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Keeping the container requires a destination on the same volume.");
        // Hold the exact source while verifying and doing an atomic, no-overwrite same-volume rename.
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var sourcePaths = PinParents(Path.GetDirectoryName(file)!);
        using var destinationPaths = PinParents(parent);
        using var handle = Open(file, 0x80010080, 0, false);
        using var stream = new FileStream(handle, FileAccess.Read);
        CheckStreams(handle, false);
        var current = Proof(stream, HandleModified(handle));
        if (current != expected) throw new IOException("The container changed before it could be kept.");
        byte[] name = System.Text.Encoding.Unicode.GetBytes(destination + "\0");
        int lengthOffset = IntPtr.Size == 8 ? 16 : 8;
        int nameOffset = lengthOffset + sizeof(int);
        byte[] rename = new byte[nameOffset + name.Length];
        BitConverter.GetBytes(name.Length - sizeof(char)).CopyTo(rename, lengthOffset);
        name.CopyTo(rename, nameOffset);
        if (!SetFileInformationByHandle(handle, 3, rename, (uint)rename.Length))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        stream.Dispose();
        if (ReadFile(destination) != expected)
            throw new IOException("The container was relocated but could not be reverified: " + destination);
        return destination;
    }

    public static void CheckContainerPath(string file)
    {
        CheckParents(Path.GetDirectoryName(file)!);
        CheckRegular(file);
    }

    public static FileProof ReadFile(string file)
    {
        CheckParents(Path.GetDirectoryName(file)!);
        CheckRegular(file);
        long modified = File.GetLastWriteTimeUtc(file).Ticks;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = Proof(stream, modified);
        if (File.GetLastWriteTimeUtc(file).Ticks != modified)
            throw new IOException("A file changed during verification.");
        return result;
    }

    public static void DeleteExactFile(string file, FileProof expected)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var parents = PinParents(Path.GetDirectoryName(file)!);
        CheckRegular(file);
        using var handle = Open(file, 0x80010080, 0, false);
        using var stream = new FileStream(handle, FileAccess.Read);
        CheckStreams(handle, false);
        if (Proof(stream, HandleModified(handle)) != expected)
            throw new IOException("A file changed before removal. The file was kept.");
        Disposition(handle);
    }

    public static IDisposable? PinPrivateLocalFolder(string path)
    {
        RequirePrivateLocalParent(path);
        if (!OperatingSystem.IsWindows()) return null;
        var hold = PinParents(path);
        try
        {
            RequirePrivateLocalParent(path);
            return hold;
        }
        catch { hold.Dispose(); throw; }
    }

    public static void CreateNewDirectory(string path)
    {
        RequireLength(path);
        string parent = Path.GetDirectoryName(path)!;
        using var hold = PinPrivateLocalFolder(parent);
        if (OperatingSystem.IsWindows())
        {
            if (!CreateDirectoryW(path, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        else
        {
            if (Path.Exists(path) || new DirectoryInfo(path).LinkTarget is not null)
                throw new IOException("The export destination already exists.");
            Directory.CreateDirectory(path);
        }
    }

    private static TreeProof Capture(string root, Func<string, FileAttributes, bool>? exclude = null)
    {
        CheckParents(root);
        var directories = new List<string>();
        var files = new List<VaultManifestEntry>();
        void Walk(string directory)
        {
            CheckParents(directory);
            CheckStreams(directory, true);
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                string relative = Path.GetRelativePath(root, entry).Replace(Path.DirectorySeparatorChar, '/');
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked or redirected files and folders are not supported for uninstall export.");
                if (exclude?.Invoke(relative, attributes) == true) continue;
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    directories.Add(relative);
                    Walk(entry);
                }
                else
                {
                    var p = ReadFile(entry);
                    files.Add(new(relative, p.Bytes, new DateTimeOffset(p.ModifiedUtcTicks, TimeSpan.Zero), p.Sha256));
                }
            }
        }
        Walk(root);
        return new(directories.Order(StringComparer.Ordinal).ToArray(), files.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToArray());
    }

    private static void RequireMatch(TreeProof expected, TreeProof actual)
    {
        if (expected.Files.Length != actual.Files.Length || expected.Bytes != actual.Bytes ||
            !expected.Files.SequenceEqual(actual.Files) || !expected.Directories.SequenceEqual(actual.Directories))
            throw new IOException("Export verification failed: file count, bytes, SHA-256, or folder list did not match.");
    }

    private static string Local(string relative) => relative.Replace('/', Path.DirectorySeparatorChar);

    private static FileProof Proof(FileStream stream, long modified)
    {
        long length = stream.Length;
        string sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (stream.Length != length) throw new IOException("A file changed during verification.");
        return new(length, modified, sha);
    }

    private static void CheckParents(string path)
    {
        RequireLength(path);
        for (DirectoryInfo? dir = new(path); dir is not null; dir = dir.Parent)
            if ((File.GetAttributes(dir.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("A required folder is missing or redirected.");
    }

    private static void CheckRegular(string path)
    {
        RequireLength(path);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("An exact ordinary file is required.");
        CheckStreams(path, false);
    }

    private static void CheckStreams(string path, bool directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var handle = Open(path, 0x80, 3, directory);
        CheckStreams(handle, directory);
    }

    private static void CheckStreams(SafeFileHandle handle, bool directory)
    {
        byte[] info = new byte[16384];
        if (!GetFileInformationByHandleEx(handle, 7, info, (uint)info.Length))
        {
            int code = Marshal.GetLastWin32Error();
            if (directory && code == 38) return;
            throw new Win32Exception(code);
        }
        int size = BitConverter.ToInt32(info, 4);
        if (directory && size == 0 && BitConverter.ToInt32(info, 0) == 0) return;
        if (directory || size <= 0 || size > 512 || size % 2 != 0 || BitConverter.ToInt32(info, 0) != 0 ||
            System.Text.Encoding.Unicode.GetString(info, 24, size) != "::$DATA")
            throw new IOException("Files or folders with additional data streams were not removed.");
    }

    private static void RequireLength(string path)
    {
        if (OperatingSystem.IsWindows() && path.Length >= 260)
            throw new IOException("Choose a Windows path under 260 characters.");
    }

    private static SafeFileHandle Open(string path, uint access, uint share, bool directory)
    {
        RequireLength(path);
        var h = CreateFileW(path, access, share, IntPtr.Zero, 3, directory ? 0x02200000u : 0x00200000u, IntPtr.Zero);
        try
        {
            if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var info = Info(h);
            if ((info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory)
                throw new IOException("A required path is not an ordinary file or folder.");
            return h;
        }
        catch { h.Dispose(); throw; }
    }

    private static NativeInfo Info(SafeFileHandle h)
    {
        if (!GetFileInformationByHandle(h, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return info;
    }

    private static long HandleModified(SafeFileHandle handle)
    {
        var info = Info(handle);
        return DateTime.FromFileTimeUtc((long)(((ulong)info.ModifiedHigh << 32) | info.ModifiedLow)).Ticks;
    }

    private static void RemoveEmptyDirectory(string path)
    {
        using var parents = PinParents(Path.GetDirectoryName(path)!);
        using var directory = Open(path, 0x10080, 3, true);
        if (Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException("Unverified files remain; WinVal kept the folder.");
        Disposition(directory);
    }

    private static void Disposition(SafeFileHandle handle)
    {
        if (!SetFileInformationByHandle(handle, 4, [1], 1))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static Pins PinParents(string folder)
    {
        var result = new Pins();
        var paths = new Stack<string>();
        for (DirectoryInfo? d = new(folder); d is not null; d = d.Parent) paths.Push(d.FullName);
        try
        {
            foreach (var path in paths) result.Handles.Push(Open(path, 0x80, 3, true));
            return result;
        }
        catch { result.Dispose(); throw; }
    }
    private sealed class Pins : IDisposable
    {
        public Stack<SafeFileHandle> Handles { get; } = new();
        public void Dispose() { while (Handles.TryPop(out var handle)) handle.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInfo
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, ModifiedLow, ModifiedHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint create, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out NativeInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int kind, [Out] byte[] info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle h, int kind, byte[] info, uint size);
}
