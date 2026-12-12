using System.Diagnostics;
using WinVal.Shared;

namespace WinVal.App;

public static class Container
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

    public static bool Create(string path, int sizeMb, string password)
    {
        if (!File.Exists(Vc)) return false;
        var code = Run("/c /q /s /v \"" + path + "\" /s " + sizeMb + "M /e /p \"" + password +
                       "\" /k \"\" /h sha512 /f NTFS /d", 900000);
        if (code != 0) return false;
        File.WriteAllText(Pointer, path);
        return true;
    }

    public static bool Mount(string password)
    {
        if (!File.Exists(Vc) || !Exists) return false;
        var code = Run("/v \"" + FilePath + "\" /l " + Letter + " /p \"" + password + "\" /q /s /a", 120000);
        if (code != 0 || !IsMounted) return false;
        try { Run("/q /s", 2000); } catch { }
        Process.Start(new ProcessStartInfo("label.exe", Letter + " WinVal") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(5000);
        return true;
    }

    public static void Dismount()
    {
        if (!File.Exists(Vc)) return;
        Run("/dismount " + Letter + " /q /s /f", 120000);
    }

    private static int Run(string a, int ms)
    {
        var psi = new ProcessStartInfo(Vc, a) { UseShellExecute = false, CreateNoWindow = true };
        using var x = Process.Start(psi)!;
        x.WaitForExit(ms);
        try { return x.ExitCode; } catch { return -1; }
    }
}