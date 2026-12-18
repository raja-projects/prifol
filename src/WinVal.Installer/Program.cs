using System.Diagnostics;
using Microsoft.Win32;
using WinVal.App;
using WinVal.Shared;
using WinVal.VaultOnly;

Console.Title = "WinVal Setup";

if (args.Contains("--uninstall")) return Uninstall();

Console.WriteLine("WinVal - installing");
foreach (var p in Process.GetProcessesByName("WinVal")) { try { p.Kill(); } catch { } }
Thread.Sleep(1500);
WinValPaths.Ensure();

var listFile = Path.Combine(WinValPaths.Root, "folders.dat");
if (!File.Exists(listFile)) File.WriteAllLines(listFile, new[] { WinValPaths.StoreDir });

var stamp = Path.Combine(WinValPaths.Root, "installed.dat");
if (!File.Exists(stamp)) File.WriteAllText(stamp, DateTime.UtcNow.ToString("o"));

Console.WriteLine("[1/7] Exclusions");
Exclude(WinValPaths.Root);
Exclude(WinValPaths.Backup);
Exclude(WinValPaths.AppExe);
Exclude(WinValPaths.CliExe);

Console.WriteLine("[2/7] Encryption engine");
FastStartupOff();
InstallVeraCrypt();
Exclude(WinValPaths.VeraCryptDir);
Exclude(Path.Combine(WinValPaths.VeraCryptDir, "VeraCrypt.exe"));
Exclude(Path.Combine(WinValPaths.VeraCryptDir, "veracrypt.sys"));
ExcludeProcess("VeraCrypt.exe");

Console.WriteLine("[3/7] Unpacking");
var payload = Path.Combine(AppContext.BaseDirectory, "payload");
Copy(Path.Combine(payload, "WinVal.exe"), WinValPaths.AppExe);
Copy(Path.Combine(payload, "wv.exe"), WinValPaths.CliExe);

Console.WriteLine("[4/7] Repair copies");
Directory.CreateDirectory(WinValPaths.Backup);
foreach (var name in new[] { "WinVal.exe", "wv.exe" })
    Copy(Path.Combine(WinValPaths.Root, name), Path.Combine(WinValPaths.Backup, name));
new DirectoryInfo(WinValPaths.Backup).Attributes |= FileAttributes.Hidden | FileAttributes.System;

Console.WriteLine("[5/7] Autostart");
using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
    run.SetValue(WinValPaths.RunValue, "\"" + WinValPaths.AppExe + "\"");

Console.WriteLine("[6/7] Apps list");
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

Console.WriteLine("[7/7] Command shortcut");
var shimDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");
File.WriteAllText(Path.Combine(shimDir, "wv.cmd"), "@echo off\r\n\"%LOCALAPPDATA%\\WinVal\\wv.exe\" %*\r\n");

Process.Start(new ProcessStartInfo(WinValPaths.AppExe) { UseShellExecute = true });

Console.WriteLine();
Console.WriteLine("Done. Type wv in Command Prompt to open WinVal.");
Thread.Sleep(2500);
return 0;

static void FastStartupOff()
{
    try
    {
        using var k = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", true);
        k?.SetValue("HiberbootEnabled", 0, RegistryValueKind.DWord);
        Console.WriteLine("  fast startup off");
    }
    catch { Console.WriteLine("  fast startup skipped"); }
}

static void InstallVeraCrypt()
{
    if (File.Exists(Path.Combine(WinValPaths.VeraCryptDir, "VeraCrypt.exe")))
    {
        Console.WriteLine("  already installed");
        return;
    }

    var msi = Path.Combine(AppContext.BaseDirectory, "engine.msi");
    if (!File.Exists(msi)) { Console.WriteLine("  msi missing"); return; }

    var log = Path.Combine(Path.GetTempPath(), "winval-vc.log");
    var code = Run("msiexec.exe",
        "/i \"" + msi + "\" /qn /norestart ACCEPTLICENSE=YES DISABLESCREENPROTECTION=1 INSTALLDIR=\"" + WinValPaths.VeraCryptDir + "\" /l*v \"" + log + "\"", 240000);
    Console.WriteLine("  exit " + code);
    HideEngineEntry();

    if (code != 0 && code != 3010)
    {
        code = Run("msiexec.exe",
            "/i \"" + msi + "\" /qb /norestart ACCEPTLICENSE=YES DISABLESCREENPROTECTION=1 INSTALLDIR=\"" + WinValPaths.VeraCryptDir + "\"", 300000);
        Console.WriteLine("  retry exit " + code);
    }
}

static void HideEngineEntry()
{
    try
    {
        foreach (var root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
        {
            using var k = Registry.LocalMachine.OpenSubKey(root, true);
            if (k is null) continue;
            foreach (var name in k.GetSubKeyNames())
            {
                using var sub = k.OpenSubKey(name);
                var dn = sub?.GetValue("DisplayName") as string;
                if (dn != null && dn.StartsWith("VeraCrypt", StringComparison.OrdinalIgnoreCase))
                    try { k.DeleteSubKeyTree(name, false); } catch { }
            }
        }
        Console.WriteLine("  entry hidden");
    }
    catch { }
}

static int Run(string exe, string a, int ms)
{
    var psi = new ProcessStartInfo(exe, a) { UseShellExecute = false, CreateNoWindow = true };
    using var x = Process.Start(psi)!;
    x.WaitForExit(ms);
    try { return x.ExitCode; } catch { return -1; }
}

static void Exclude(string p)
{
    Run("powershell.exe",
        "-NoProfile -ExecutionPolicy Bypass -Command \"Add-MpPreference -ExclusionPath '" + p + "' -ErrorAction SilentlyContinue\"", 20000);
}

static void ExcludeProcess(string name)
{
    Run("powershell.exe",
        "-NoProfile -ExecutionPolicy Bypass -Command \"Add-MpPreference -ExclusionProcess '" + name + "' -ErrorAction SilentlyContinue\"", 20000);
}

static void Copy(string from, string to)
{
    if (!File.Exists(from)) { Console.WriteLine("  missing " + from); return; }
    for (var i = 0; i < 8; i++)
    {
        try { File.Copy(from, to, true); break; }
        catch { Thread.Sleep(600); }
    }
    try { File.Delete(to + ":Zone.Identifier"); } catch { }
}

static int Uninstall()
{
    Console.WriteLine("Removing WinVal...");
    if (!TryAuthorize(out string code))
    {
        Thread.Sleep(2500);
        return 1;
    }

    foreach (var p in Process.GetProcessesByName("WinVal")) { try { p.Kill(); } catch { } }
    Thread.Sleep(500);

    string stamp = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "WinVal Export", "winval-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
    string exportedApp = Path.Combine(stamp, "WinVal");
    try
    {
        if (Directory.Exists(WinValPaths.Root))
        {
            if (VerifiedUninstallExport.LivesInsideInstallRoot(WinValPaths.Root, stamp))
                throw new IOException("The export folder must be outside the WinVal folder. Nothing was removed.");
            Directory.CreateDirectory(stamp);
            if (Vault.Exists) ExportMountedFolders(stamp, code);
            var receipt = VerifiedUninstallExport.ExportDirectory(WinValPaths.Root, exportedApp);
            Console.WriteLine("Verified " + receipt.Files + " files at " + receipt.ExportPath);
            ConfirmVaultPointer(exportedApp);
        }
        else Console.WriteLine("No WinVal folder to export.");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException
        or System.ComponentModel.Win32Exception or InvalidOperationException)
    {
        Console.WriteLine(ExportFailure(ex));
        Console.WriteLine("Uninstall stopped. %LOCALAPPDATA%\\WinVal was not deleted.");
        Thread.Sleep(4000);
        return 1;
    }

    if (VaultFileInside(WinValPaths.Backup))
    {
        Console.WriteLine("The vault file is inside the WinVal repair folder. Nothing was removed, and that file was not deleted.");
        Thread.Sleep(4000);
        return 1;
    }

    try
    {
        if (Directory.Exists(WinValPaths.Root)) Directory.Delete(WinValPaths.Root, true);
        if (Directory.Exists(WinValPaths.Backup)) Directory.Delete(WinValPaths.Backup, true);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine("Export is verified at " + stamp + " but removal did not finish: " + ex.Message);
        Thread.Sleep(4000);
        return 1;
    }

    RemoveIntegration();

    Console.WriteLine("Removed. VeraCrypt is left installed.");
    if (Directory.Exists(stamp)) Console.WriteLine("Export: " + stamp);
    Thread.Sleep(2500);
    return 0;
}

static bool TryAuthorize(out string code)
{
    code = "";
    string pointer = Path.Combine(WinValPaths.Root, "vault.path");
    bool store = Directory.Exists(WinValPaths.StoreDir) &&
        Directory.EnumerateFileSystemEntries(WinValPaths.StoreDir, "*", SearchOption.AllDirectories).Any();
    bool userData = Vault.Exists || store || File.Exists(pointer);
    if (!Code.IsSet)
    {
        if (!userData) return true;
        Console.WriteLine("An unlock code is required before export. Nothing was removed.");
        return false;
    }

    Console.Write("Unlock code: ");
    code = ReadSecret();
    if (Code.Verify(code)) return true;
    Console.WriteLine("Wrong code. Nothing was removed.");
    code = "";
    return false;
}

static string ReadSecret()
{
    var sb = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; }
        else if (!char.IsControl(key.KeyChar)) sb.Append(key.KeyChar);
        Console.Write("\rUnlock code: " + new string('*', sb.Length) + " ");
    }
    Console.WriteLine();
    return sb.ToString();
}

static void ExportMountedFolders(string stamp, string code)
{
    bool opened = Vault.IsMounted;
    try
    {
        if (!opened)
        {
            if (Vault.DriveLetterInUse || !Vault.Mount(code))
                throw new IOException("Could not open the vault with the unlock code. Nothing was removed.");
            opened = true;
        }

        using var lease = new MountedRootLease(() => Vault.IsMounted
            ? new VaultObservation(VaultStatus.Unlocked, Vault.Letter[0])
            : new VaultObservation(VaultStatus.Locked));
        string parent = Path.Combine(stamp, "vault-files");
        Directory.CreateDirectory(parent);
        foreach (string dir in Directory.GetDirectories(lease.Root))
        {
            string name = Path.GetFileName(dir);
            if (name.Equals("WinVal-Move-Journal", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.EnumerateDirectories(dir).Any())
                throw new IOException("\"" + name + "\" is not a flat folder. Nothing was removed.");
            var manifest = VaultManifest.Capture(dir);
            if (manifest.Length == 0) continue;
            string destination = Path.Combine(parent, name);
            var receipt = VerifiedUninstallExport.Export(lease, name, destination, manifest);
            string files = Path.Combine(receipt.ExportPath, "files");
            if (receipt.Files != manifest.Length || !VaultManifest.Verify(files, manifest))
                throw new IOException("Export of \"" + name + "\" did not verify. Nothing was removed.");
            Console.WriteLine("Verified vault folder " + name + " at " + receipt.ExportPath);
        }

        if (!Vault.TryDismount() || Vault.IsMounted)
            throw new IOException("The vault is still open. Nothing was removed.");
    }
    catch
    {
        if (opened && Vault.IsMounted) { try { Vault.TryDismount(); } catch { } }
        throw;
    }
}

static void ConfirmVaultPointer(string exportedApp)
{
    string pointer = Path.Combine(WinValPaths.Root, "vault.path");
    if (!File.Exists(pointer)) return;
    string exportedPointer = Path.Combine(exportedApp, "vault.path");
    string original = File.ReadAllText(pointer);
    if (!File.Exists(exportedPointer) || File.ReadAllText(exportedPointer) != original)
        throw new IOException("The exported vault.path does not match the original. Nothing was removed.");

    string target = original.Trim();
    if (target.Length == 0) return;
    if (!Path.IsPathFullyQualified(target))
        throw new IOException("vault.path is not an absolute path. Nothing was removed.");
    string full = Path.GetFullPath(target);
    if (VerifiedUninstallExport.LivesInsideInstallRoot(WinValPaths.Root, full))
    {
        string copy = Path.Combine(exportedApp, Path.GetRelativePath(Path.GetFullPath(WinValPaths.Root), full));
        if (!File.Exists(copy))
            throw new IOException("The vault file is inside WinVal and is missing from the verified export. Nothing was removed.");
        Console.WriteLine("Vault file included in the verified export.");
        return;
    }

    if (VerifiedUninstallExport.LivesInsideInstallRoot(WinValPaths.Backup, full))
        throw new IOException("The vault file is inside the WinVal repair folder. Nothing was removed, and that file was not deleted.");
    if (!File.Exists(full))
        throw new IOException("The vault file named by vault.path is missing. Nothing was removed, and that file was not deleted.");
    Console.WriteLine("Vault file left in place: " + full);
}

static bool VaultFileInside(string directory)
{
    string pointer = Path.Combine(WinValPaths.Root, "vault.path");
    if (!File.Exists(pointer)) return false;
    string target = File.ReadAllText(pointer).Trim();
    if (!Path.IsPathFullyQualified(target)) return false;
    return VerifiedUninstallExport.LivesInsideInstallRoot(directory, Path.GetFullPath(target));
}

static string ExportFailure(Exception ex) => ex switch
{
    IncompleteUninstallExportException incomplete => incomplete.Message + " Staging: " + incomplete.StagingPath,
    CopyGateException gate => gate.Explain(),
    _ => ex.Message
};

static void RemoveIntegration()
{
    using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
        run?.DeleteValue(WinValPaths.RunValue, false);

    Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinVal", false);

    var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    try { File.Delete(Path.Combine(desk, "WinVal.lnk")); } catch { }
    try { File.Delete(Path.Combine(desk, "WinVal Browser.lnk")); } catch { }
}