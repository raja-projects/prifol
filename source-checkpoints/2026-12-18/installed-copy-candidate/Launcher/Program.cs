using System.Diagnostics;
using WinVal.Shared;

if (args.Length == 0)
    return Launch(WinValPaths.AppExe, "--panel");

if (args.Length == 1)
{
    if (args[0].Equals("status", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine(File.Exists(WinValPaths.AppExe) ? "WinVal is installed." : "WinVal is not installed.");
        return 0;
    }
    if (args[0].Equals("uninstall", StringComparison.OrdinalIgnoreCase))
        return Launch(Path.Combine(WinValPaths.Root, VerifiedInstallFiles.Setup), "--uninstall");
}
Console.Error.WriteLine("Usage: wv [status|uninstall]");
return 2;

static int Launch(string path, string arg)
{
    if (!File.Exists(path))
    {
        Console.Error.WriteLine("The verified WinVal installation was not found.");
        return 1;
    }
    try
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false };
        start.ArgumentList.Add(arg);
        using var process = Process.Start(start);
        if (process is null) return 1;
        if (arg == "--uninstall")
        {
            if (!process.WaitForExit(30_000))
            {
                Console.Error.WriteLine("Uninstall did not report a result. No removal is confirmed.");
                return 1;
            }
            return process.ExitCode;
        }
        return 0;
    }
    catch (System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine("WinVal could not be opened.");
        return 1;
    }
}
