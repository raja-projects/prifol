using System.Diagnostics;
using WinVal.Shared;

namespace WinVal.App;

public static class Vault
{
    public const string Letter = "W:";
    private static string Vc => Path.Combine(WinValPaths.VeraCryptDir, "VeraCrypt.exe");
    private static string Pointer => Path.Combine(WinValPaths.Root, "vault.path");

    public static string FilePath
    {
        get { try { return File.ReadAllText(Pointer).Trim(); } catch { return ""; } }
    }

    public static bool Exists => FilePath.Length > 0 && File.Exists(FilePath);
    public static bool IsMounted => Directory.Exists(Letter + "\\");

    public static bool Create(string path, int sizeMb, string password) =>
        CreateWithFormatter(path, sizeMb, password, WinValPaths.VeraCryptDir, Pointer, start =>
        {
            using var process = Process.Start(start);
            return process is not null && process.WaitForExit(900_000) ? process.ExitCode : -1;
        });

    internal static bool CreateWithFormatter(string path, int sizeMb, string password, string engineDirectory,
        string pointer, Func<ProcessStartInfo, int> run)
    {
        var formatter = Path.Combine(engineDirectory, VerifiedInstallFiles.Formatter);
        if (sizeMb <= 0 || !File.Exists(formatter)) return false;
        try
        {
            path = Path.GetFullPath(path);
            // /force allows silent creation, not replacing a previously existing container.
            if (Path.Exists(path) || new FileInfo(path).LinkTarget is not null) return false;
            var start = new ProcessStartInfo(formatter)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = engineDirectory
            };
            // Do not log ArgumentList: it contains the caller's vault password.
            foreach (var argument in new[]
            {
                "/create", path, "/size", sizeMb.ToString(System.Globalization.CultureInfo.InvariantCulture) + "M",
                "/password", password, "/hash", "sha512", "/encryption", "AES",
                "/filesystem", "NTFS", "/quick", "/force", "/silent"
            })
                start.ArgumentList.Add(argument);
            if (run(start) != 0 || !File.Exists(path) ||
                new FileInfo(path).Length != (long)sizeMb * 1024L * 1024L)
                return false;
            File.WriteAllText(pointer, path);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                              or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    public static bool Mount(string password)
    {
        if (!File.Exists(Vc) || !Exists) return false;
        var code = Run("/v \"" + FilePath + "\" /l " + Letter + " /p \"" + password + "\" /q /s /a", 120000);
        if (code != 0 || !IsMounted) return false;

        var label = Process.Start(new ProcessStartInfo("label.exe", Letter + " WinVal")
        { UseShellExecute = false, CreateNoWindow = true });
        label?.WaitForExit(5000);
        return true;
    }

    public static bool DriveLetterInUse => Directory.GetLogicalDrives()
        .Contains(Letter + "\\", StringComparer.OrdinalIgnoreCase);

    public static bool TryDismount()
    {
        if (!IsMounted) return true;
        if (!File.Exists(Vc)) return false;
        try { return Run("/dismount " + Letter + " /q /s", 120000) == 0 && !IsMounted; }
        catch (System.ComponentModel.Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static int Run(string a, int ms)
    {
        var psi = new ProcessStartInfo(Vc, a) { UseShellExecute = false, CreateNoWindow = true };
        using var x = Process.Start(psi)!;
        x.WaitForExit(ms);
        try { return x.ExitCode; } catch { return -1; }
    }
}