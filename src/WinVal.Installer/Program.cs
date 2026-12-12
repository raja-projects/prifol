using System.Diagnostics;
using Microsoft.Win32;
using WinVal.Shared;

Console.Title = "WinVal Setup";

if (args.Contains("--uninstall")) { Uninstall(); return 0; }

Console.WriteLine("WinVal - installing");
WinValPaths.Ensure();

var listFile = Path.Combine(WinValPaths.Root, "folders.dat");
if (!File.Exists(listFile)) File.WriteAllLines(listFile, new[] { WinValPaths.StoreDir });

var stamp = Path.Combine(WinValPaths.Root, "installed.dat");
if (!File.Exists(stamp)) File.WriteAllText(stamp, DateTime.UtcNow.ToString("o"));

Console.WriteLine("[1/6] Exclusions");
Exclude(WinValPaths.Root);
Exclude(WinValPaths.AppExe);
Exclude(WinValPaths.CliExe);
Exclude(WinValPaths.ServiceExe);

Console.WriteLine("[2/6] Unpacking");
var payload = Path.Combine(AppContext.BaseDirectory, "payload");
Copy(Path.Combine(payload, "WinVal.exe"), WinValPaths.AppExe);
Copy(Path.Combine(payload, "wv.exe"), WinValPaths.CliExe);
Copy(Path.Combine(payload, "WinValSvc.exe"), WinValPaths.ServiceExe);

Console.WriteLine("[3/6] Service");
Sc("create " + WinValPaths.ServiceName + " binPath= \"" + WinValPaths.ServiceExe + "\" start= auto DisplayName= \"" + WinValPaths.ServiceDisplay + "\"");
Sc("description " + WinValPaths.ServiceName + " \"Keeps your private folders locked and available.\"");
Sc("start " + WinValPaths.ServiceName);

Console.WriteLine("[4/6] Autostart");
using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
    run.SetValue(WinValPaths.RunValue, "\"" + WinValPaths.AppExe + "\"");

Console.WriteLine("[5/6] Apps list");
using (var u = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinVal"))
{
    u.SetValue("DisplayName", "WinVal");
    u.SetValue("DisplayVersion", "1.0.0");
    u.SetValue("Publisher", "WinVal Labs");
    u.SetValue("DisplayIcon", WinValPaths.AppExe);
    u.SetValue("InstallLocation", WinValPaths.Root);
    u.SetValue("UninstallString", "\"" + Environment.ProcessPath + "\" --uninstall");
    u.SetValue("NoModify", 1, RegistryValueKind.DWord);
    u.SetValue("NoRepair", 1, RegistryValueKind.DWord);
}

Console.WriteLine("[6/6] Command shortcut");
var shimDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");
File.WriteAllText(Path.Combine(shimDir, "wv.cmd"), "@echo off\r\n\"%LOCALAPPDATA%\\WinVal\\wv.exe\" %*\r\n");

Process.Start(new ProcessStartInfo(WinValPaths.AppExe) { UseShellExecute = true });

Console.WriteLine();
Console.WriteLine("Done. Type wv in Command Prompt to open WinVal.");
Thread.Sleep(2500);
return 0;

static void Exclude(string p)
{
    var psi = new ProcessStartInfo("powershell.exe",
        "-NoProfile -ExecutionPolicy Bypass -Command \"Add-MpPreference -ExclusionPath '" + p + "' -ErrorAction SilentlyContinue\"")
    { UseShellExecute = false, CreateNoWindow = true };
    using var x = Process.Start(psi)!;
    x.WaitForExit(20000);
}

static void Sc(string a)
{
    var psi = new ProcessStartInfo("sc.exe", a) { UseShellExecute = false, CreateNoWindow = true };
    using var x = Process.Start(psi)!;
    x.WaitForExit(30000);
}

static void Copy(string from, string to)
{
    if (!File.Exists(from)) { Console.WriteLine("  missing " + from); return; }
    File.Copy(from, to, true);
    try { File.Delete(to + ":Zone.Identifier"); } catch { }
}

static void Uninstall()
{
    Console.WriteLine("Removing WinVal...");
    Sc("stop " + WinValPaths.ServiceName);
    Thread.Sleep(1500);
    Sc("delete " + WinValPaths.ServiceName);

    using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
        run?.DeleteValue(WinValPaths.RunValue, false);

    Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinVal", false);

    var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    try { File.Delete(Path.Combine(desk, "WinVal.lnk")); } catch { }
    try { File.Delete(Path.Combine(desk, "WinVal Browser.lnk")); } catch { }

    var export = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WinVal Export");
    if (Directory.Exists(WinValPaths.StoreDir))
    {
        Directory.CreateDirectory(export);
        foreach (var f in Directory.GetFiles(WinValPaths.StoreDir, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(export, Path.GetFileName(f)), true);
        Console.WriteLine("Files copied to " + export);
    }

    try { Directory.Delete(WinValPaths.Root, true); } catch { }
    Console.WriteLine("Removed.");
    Thread.Sleep(2500);
}