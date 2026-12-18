using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using WinVal.Shared;

namespace WinVal.VaultOnly;

public interface IFlatCopyChecks
{
    uint VolumeSerial(string path);
    long Available(string root);
    void CheckOrdinaryFile(FileStream file);
    void CheckOrdinaryFolder(string path);
}

public sealed class LocalVerifiedCopy(IVerifiedVaultLease lease, IFlatCopyChecks checks)
{
    // The older copy-only probe keeps its narrow legacy contract. Add Folder uses the recursive move boundary.
    private const int LegacyProbeLimit = 64;
    public int CopyRetainingSource(string source)
    {
        string target = Preflight(source);
        var before = VaultManifest.Capture(source);
        lease.Recheck();
        string copied = VerifiedFolderCopy.Copy(source, target, targetValidation: lease.Recheck);
        lease.Recheck();
        InspectFlat(copied);
        InspectFlat(source);
        if (!VaultManifest.Verify(copied, before) || !VaultManifest.Verify(source, before))
            throw new IOException("Copy could not be fully verified. Original source retained.");
        lease.Recheck();
        return before.Length;
    }

    public string Preflight(string source)
    {
        if (!Path.IsPathFullyQualified(source)) throw new IOException("A fully qualified folder is required.");
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        string name = Path.GetFileName(source);
        if (!VerifiedFlatFolderMove.IsOrdinaryName(name) || !EligibleAbsolutePath(source))
            throw new IOException("The selected folder name or path is not supported.");
        if (name.Equals("movejournal.json", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("events.jsonl", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The selected name is reserved.");
        lease.Recheck();
        string root = lease.Root;
        var sourceRoot = Path.GetPathRoot(source);
        if (sourceRoot is null || string.Equals(sourceRoot, root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a folder outside the mounted vault.");
        uint sourceSerial = checks.VolumeSerial(sourceRoot), targetSerial = checks.VolumeSerial(root);
        if (sourceSerial == 0 || targetSerial == 0 || sourceSerial == targetSerial)
            throw new IOException("The source and target were not verified as different volumes.");
        string destination = Path.Combine(root, name);
        if (File.Exists(destination) || Directory.Exists(destination) || new FileInfo(destination).LinkTarget is not null)
            throw new IOException("The destination already exists; nothing was overwritten.");
        long bytes = InspectFlat(source);
        if (checks.Available(root) < checked(bytes + 1_048_576))
            throw new IOException("The vault does not have enough verified free space.");
        lease.Recheck();
        return destination;
    }

    private long InspectFlat(string path)
    {
        for (DirectoryInfo? d = new(path); d is not null; d = d.Parent)
            if (!d.Exists || (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked or unavailable folders are not supported.");
        checks.CheckOrdinaryFolder(path);
        var files = Directory.EnumerateFileSystemEntries(path).Take(LegacyProbeLimit + 1).ToArray();
        if (files.Length < 1 || files.Length > LegacyProbeLimit)
            throw new IOException("Choose a flat folder with 1 to 64 ordinary files.");
        long bytes = 0;
        foreach (var f in files)
        {
            if (!EligibleAbsolutePath(f) || !VerifiedFlatFolderMove.IsOrdinaryName(Path.GetFileName(f)) ||
                (File.GetAttributes(f) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Nested folders, links, or unsupported names are refused.");
            // Denies concurrent writes and detects a file currently held by an incompatible application.
            using var file = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read);
            checks.CheckOrdinaryFile(file);
            bytes = checked(bytes + file.Length);
        }
        return bytes;
    }

    public static bool EligibleAbsolutePath(string path) => path.Length < 260 &&
        (OperatingSystem.IsWindows() ? StatusProof.Normalize(path) == path : Path.IsPathFullyQualified(path));
}

public sealed class WindowsOrdinaryNtfsChecks : IFlatCopyChecks
{
    public uint VolumeSerial(string path)
    {
        var drive = new DriveInfo(path);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
            throw new IOException("Only ordinary local NTFS drives are supported.");
        using var handle = OpenDirectory(path);
        // Root attributes may be Hidden/System; this branch reads only serial, not child eligibility.
        return Info(handle).Serial;
    }

    public long Available(string root) => new DriveInfo(root).AvailableFreeSpace;

    public void CheckOrdinaryFolder(string path)
    {
        using var handle = OpenDirectory(path);
        var info = Info(handle);
        const uint ordinaryDirectory = 0x10 | 0x20 | 0x80 | 0x2000;
        if ((info.Attributes & 0x10) == 0 || (info.Attributes & ~ordinaryDirectory) != 0)
            throw new IOException("Unsupported folder attributes.");
        CheckStreams(handle, true);
    }

    public void CheckOrdinaryFile(FileStream stream)
    {
        var handle = stream.SafeFileHandle; var info = Info(handle);
        const uint ordinaryFile = 0x20 | 0x80 | 0x2000;
        if (info.Links != 1 || (info.Attributes & ~ordinaryFile) != 0)
            throw new IOException("Files with hard links or unsupported attributes are refused.");
        CheckStreams(handle, false);
    }

    private static void CheckStreams(SafeFileHandle h, bool directory)
    {
        var buffer = new byte[16384];
        if (!GetFileInformationByHandleEx(h, 7, buffer, (uint)buffer.Length))
        {
            if (directory && Marshal.GetLastWin32Error() == 38) return;
            throw new IOException("Windows could not verify the data-stream list.");
        }
        int next = BitConverter.ToInt32(buffer, 0), n = BitConverter.ToInt32(buffer, 4);
        if (directory && next == 0 && n == 0) return;
        if (directory || next != 0 || n <= 0 || n > 512 || n % 2 != 0 ||
            System.Text.Encoding.Unicode.GetString(buffer, 24, n) != "::$DATA")
            throw new IOException("Non-default data streams are not supported.");
    }

    private static SafeFileHandle OpenDirectory(string path)
    {
        var h = CreateFileW(path, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); throw new IOException("Windows could not verify the directory."); }
        return h;
    }

    private static NativeInfo Info(SafeFileHandle h)
    {
        if (!GetFileInformationByHandle(h, out var info)) throw new IOException("Windows could not read verified file properties.");
        return info;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct NativeInfo
    {
        public uint Attributes;
        public ulong Created, Accessed, Modified;
        public uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out NativeInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, [Out] byte[] buffer, uint size);
}
