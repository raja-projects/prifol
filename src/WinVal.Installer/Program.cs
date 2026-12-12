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

Console.WriteLine("[1/8] Exclusions");
Exclude(WinValPaths.Root);
Exclude(WinValPaths.Backup);
Exclude(WinValPaths.AppExe);
Exclude(WinValPaths.CliExe);
Exclude(WinValPaths.ServiceExe);

Console.WriteLine("[2/8] Encryption engine");
FastStartupOff();
InstallVeraCrypt();
Exclude(WinValPaths.VeraCryptDir);
Exclude(Path.Combine(WinValPaths.VeraCryptDir, "VeraCrypt.exe"));
Exclude(Path.Combine(WinValPaths.VeraCryptDir, "veracrypt.sys"));
ExcludeProcess("VeraCrypt.exe");

Console.WriteLine("[3/8] Unpacking");
var payload = Path.Combine(AppContext.BaseDirectory, "payload");
Copy(Path.Combine(payload, "WinVal.exe"), WinValPaths.AppExe);
Copy(Path.Combine(payload, "wv.exe"), WinValPaths.CliExe);
Copy(Path.Combine(payload, "WinValSvc.exe"), WinValPaths.ServiceExe);

Console.WriteLine("[4/8] Repair copies");
Directory.CreateDirectory(WinValPaths.Backup);
foreach (var name in new[] { "WinVal.exe", "wv.exe", "WinValSvc.exe" })
    Copy(Path.Combine(WinValPaths.Root, name), Path.Combine(WinValPaths.Backup, name));
new DirectoryInfo(WinValPaths.Backup).Attributes |= FileAttributes.Hidden | FileAttributes.System;

Console.WriteLine("[5/8] Service");
Sc("create " + WinValPaths.ServiceName + " binPath= \"" + WinValPaths.ServiceExe + "\" start= auto DisplayName= \"" + WinValPaths.ServiceDisplay + "\"");
Sc("description " + WinValPaths.ServiceName + " \"Keeps your private folders locked and available.\"");
Sc("start " + WinValPaths.ServiceName);

Console.WriteLine("[6/8] Autostart");
using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
    run.SetValue(WinValPaths.RunValue, "\"" + WinValPaths.AppExe + "\"");

Console.WriteLine("[7/8] Apps list");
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

Console.WriteLine("[8/8] Command shortcut");
var shimDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");
File.WriteAllText(Path.Combine(shimDir, "wv.cmd"), "@echo off\r\n\"%LOCALAPPDATA%\\WinVal\\wv.exe\" %*\r\n");

Process.Start(new ProcessStartInfo(WinValPaths.AppExe) { UseShellExecute = true });

Console.WriteLine();
Console.WriteLine("Done. Type wv in Command Prompt to open WinVal.");
Thread.Sleep(2500);
return 0;

static void InstallVeraCrypt()
{
    if (File.Exists(Path.Combine(WinValPaths.VeraCryptDir, "VeraCrypt.exe")))
    {
        Console.WriteLine("  already installed");
        return;
    }
    var msi = Path.Combine(AppContext.BaseDirectory, "VeraCrypt.msi");
    if (!File.Exists(msi)) { Console.WriteLine("  msi missing"); return; }

    var psi = new ProcessStartInfo("msiexec.exe",
        "/i \"" + msi + "\" /qn /norestart DISABLESCREENPROTECTION=1")
    { UseShellExecute = false, CreateNoWindow = true };
    using var x = Process.Start(psi)!;
    x.WaitForExit(180000);
    Console.WriteLine("  exit " + x.ExitCode);
}

static void Exclude(string p)
{
    var psi = new ProcessStartInfo("powershell.exe",
        "-NoProfile -ExecutionPolicy Bypass -Command \"Add-MpPreference -ExclusionPath '" + p + "' -ErrorAction SilentlyContinue\"")
    { UseShellExecute = false, CreateNoWindow = true };
    using var x = Process.Start(psi)!;
    x.WaitForExit(20000);
}

static void ExcludeProcess(string name)
{
    var psi = new ProcessStartInfo("powershell.exe",
        "-NoProfile -ExecutionPolicy Bypass -Command \"Add-MpPreference -ExclusionProcess '" + name + "' -ErrorAction SilentlyContinue\"")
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
    try { Directory.Delete(WinValPaths.Backup, true); } catch { }
    Console.WriteLine("Removed. VeraCrypt itself is left installed.");
    Thread.Sleep(2500);
}