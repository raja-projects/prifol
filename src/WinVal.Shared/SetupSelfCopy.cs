using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WinVal.Shared;

public static class SetupSelfCopy
{
    public const string InstalledName = "WinVal.Setup.exe";
    public const string OwnedShimText = "@echo off\r\n\"%LOCALAPPDATA%\\WinVal\\wv.exe\" %*\r\n";
    private const string TempPrefix = "WinVal-Uninstall-";
    private const string CleanupVariable = "WINVAL_OWNED_UNINSTALL_IMAGE";
    private const string PingVariable = "WINVAL_OWNED_UNINSTALL_DELAY";
    public sealed record ImageProof(long Bytes, string Sha256);

    public static string NewTempPath(string directory) =>
        Path.Combine(Path.GetFullPath(directory), TempPrefix + Guid.NewGuid().ToString("N") + ".exe");

    public static bool IsExactTempImage(string path, string directory)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(directory) ||
            !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                StringComparison.OrdinalIgnoreCase)) return false;
        string name = Path.GetFileName(path);
        return name.StartsWith(TempPrefix, StringComparison.Ordinal) && name.EndsWith(".exe", StringComparison.Ordinal) &&
            Guid.TryParseExact(name[TempPrefix.Length..^4], "N", out Guid id) && id != Guid.Empty &&
            name == TempPrefix + id.ToString("N") + ".exe";
    }

    public static bool IsOwnedShim(ReadOnlySpan<byte> bytes, string localAppData, string installedCli) =>
        !string.IsNullOrWhiteSpace(localAppData) && Path.IsPathFullyQualified(localAppData) &&
        Path.IsPathFullyQualified(installedCli) &&
        string.Equals(Path.GetFullPath(Path.Combine(localAppData, "WinVal", "wv.exe")), Path.GetFullPath(installedCli),
            StringComparison.OrdinalIgnoreCase) &&
        bytes.SequenceEqual(Encoding.UTF8.GetBytes(OwnedShimText));

    public static ImageProof ReadImage(string path)
    {
        RequireOrdinary(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Hash(input);
    }

    // Hash the native handle we actually keep open. Denying both write and delete sharing
    // pins this exact ordinary image from readback through the caller's Process.Start.
    public static IDisposable HoldVerifiedLaunchImage(string path, ImageProof expected)
    {
        RequireOrdinary(path);
        FileStream locked;
        if (OperatingSystem.IsWindows())
        {
            var h = CreateFileW(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                h.Dispose();
                throw new Win32Exception(error);
            }
            try
            {
                if (!GetFileInformationByHandle(h, out var info))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if ((info.Attributes & (0x10u | 0x40u | 0x400u)) != 0 || info.Links != 1)
                    throw new IOException("The launch image is redirected, multiply linked, or not a regular file.");
                var native = new StringBuilder(1024);
                uint size = GetFinalPathNameByHandleW(h, native, 1024, 8);
                string name = native.ToString();
                if (size is 0 or >= 1024 || !name.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                    !string.Equals(name[4..], path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The held launch image is not the exact private temp path.");
                locked = new FileStream(h, FileAccess.Read);
            }
            catch { h.Dispose(); throw; }
        }
        else locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (Hash(locked) != expected)
                throw new IOException("The held launch image did not match the verified length and SHA-256.");
            return locked;
        }
        catch { locked.Dispose(); throw; }
    }

    public static ImageProof CopyCreateNew(string source, string destination)
    {
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            throw new IOException("A setup image cannot copy onto itself.");
        RequireOrdinary(source);
        RequireOrdinaryParents(Path.GetDirectoryName(destination) ?? throw new IOException("The setup copy has no parent."));
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        ImageProof expected = Hash(input);
        input.Position = 0;
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(true);
        }
        if (ReadImage(destination) != expected)
            throw new IOException("The copied setup executable did not match its byte length and SHA-256.");
        return expected;
    }

    public static bool WaitForVerifiedParent(int id, string source, string installRoot, ImageProof expected)
    {
        if (!OperatingSystem.IsWindows() || id <= 0 || id == Environment.ProcessId) return false;
        var waiting = Stopwatch.StartNew();
        Process parent;
        try { parent = Process.GetProcessById(id); }
        catch (ArgumentException) { return true; } // The launcher normally already exited.
        using (parent)
        {
            try
            {
                using var self = Process.GetCurrentProcess();
                if (parent.HasExited) return true;
                if (parent.StartTime.ToUniversalTime() > self.StartTime.ToUniversalTime()) return false;
                string image = parent.MainModule?.FileName ?? "";
                if (!Path.IsPathFullyQualified(image) ||
                    !WinVal.VaultOnly.VerifiedUninstallExport.LivesInsideInstallRoot(installRoot, image) ||
                    (!string.Equals(image, source, StringComparison.OrdinalIgnoreCase) && ReadImage(image) != expected))
                    return false;
                int remaining = Math.Max(0, 30_000 - (int)Math.Min(30_000, waiting.ElapsedMilliseconds));
                return parent.WaitForExit(remaining);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
            {
                try { return parent.HasExited; } catch (InvalidOperationException) { return false; }
            }
        }
    }

    public static bool TryScheduleOwnTempCleanup(string path, string tempDirectory, ImageProof expected)
    {
        if (!OperatingSystem.IsWindows() || !IsExactTempImage(path, tempDirectory) ||
            !string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
            path.IndexOfAny(['"', '\r', '\n', '%', '!', '^']) >= 0)
            return false;
        try
        {
            using var hold = WinVal.VaultOnly.UninstallTree.PinPrivateLocalFolder(tempDirectory);
            if (ReadImage(path) != expected) return false;
            // Unique exact self file only. An already removed path is harmless at reboot.
            bool rebootFallback = MoveFileExW(path, null, 4);
            string system = Environment.SystemDirectory;
            var start = new ProcessStartInfo(Path.Combine(system, "cmd.exe"))
            {
                WorkingDirectory = system,
                UseShellExecute = false,
                CreateNoWindow = true,
                // /d disables AutoRun; /v:off disables ! expansion. Paths are passed as
                // data in dedicated environment entries, never interpolated into syntax.
                Arguments = "/d /q /v:off /s /c \"\"%" + PingVariable + "%\" -n 4 127.0.0.1 >nul & del /f /q \"%" +
                    CleanupVariable + "%\" >nul 2>&1\""
            };
            start.Environment[CleanupVariable] = path;
            start.Environment[PingVariable] = Path.Combine(system, "ping.exe");
            try
            {
                using var process = Process.Start(start);
                return process is not null || rebootFallback;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return rebootFallback; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            return false;
        }
    }

    private static ImageProof Hash(FileStream stream)
    {
        long bytes = stream.Length;
        if (bytes <= 0) throw new IOException("The setup image is empty.");
        string sha = Convert.ToHexString(SHA256.HashData(stream));
        if (bytes != stream.Length) throw new IOException("The setup image changed during verification.");
        return new(bytes, sha);
    }

    private static void RequireOrdinary(string path)
    {
        if (!Path.IsPathFullyQualified(path) ||
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("The setup path is not an ordinary file.");
        RequireOrdinaryParents(Path.GetDirectoryName(path)!);
    }

    private static void RequireOrdinaryParents(string parent)
    {
        for (DirectoryInfo? d = new(parent); d is not null; d = d.Parent)
            if ((d.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("A setup directory is redirected or not local.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInfo
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, ModifiedLow, ModifiedHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out NativeInfo info);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder name, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string from, string? to, uint flags);
}
