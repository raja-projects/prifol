using System.Diagnostics;
using Microsoft.Win32;
using WinVal.App;
using WinVal.Shared;
using WinVal.VaultOnly;

Console.Title = "WinVal Setup";

if (args.Contains("--uninstall") || args.Contains("--from-temp")) return DispatchUninstall(args);

Console.WriteLine("WinVal - installing");
foreach (var p in Process.GetProcessesByName("WinVal")) { try { p.Kill(); } catch { } }
Thread.Sleep(1500);
WinValPaths.Ensure();
try { PersistSetupImage(); }
catch (Exception ex) when (CopyGateException.IsExpected(ex))
{
    Console.WriteLine("Setup stopped before registering uninstall: " + ex.Message);
    return 1;
}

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
var engineInstalledHere = InstallVeraCrypt();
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

EngineShortcutCleanup.RemoveForFreshInstall(engineInstalledHere,
    Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu));

Console.WriteLine("[6/7] Apps list");
using (var u = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinVal"))
{
    u.SetValue("DisplayName", "WinVal");
    u.SetValue("DisplayVersion", "1.0.0");
    u.SetValue("Publisher", "WinVal Labs");
    u.SetValue("DisplayIcon", WinValPaths.AppExe);
    u.SetValue("InstallLocation", WinValPaths.Root);
    u.SetValue("UninstallString", "\"" + InstalledSetupPath() + "\" --uninstall");
    u.SetValue("NoModify", 1, RegistryValueKind.DWord);
    u.SetValue("NoRepair", 1, RegistryValueKind.DWord);
}

Console.WriteLine("[7/7] Command shortcut");
bool shimInstalled = InstallOwnedShim();

Process.Start(new ProcessStartInfo(WinValPaths.AppExe) { UseShellExecute = true });

Console.WriteLine();
Console.WriteLine(shimInstalled ? "Done. Type wv in Command Prompt to open WinVal." :
    "Done. The existing command shortcut was preserved; wv may not open WinVal on this account.");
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

static bool InstallVeraCrypt()
{
    if (File.Exists(Path.Combine(WinValPaths.VeraCryptDir, "VeraCrypt.exe")))
    {
        Console.WriteLine("  already installed");
        return false;
    }

    var msi = Path.Combine(AppContext.BaseDirectory, "engine.msi");
    if (!File.Exists(msi)) { Console.WriteLine("  msi missing"); return false; }

    var log = Path.Combine(Path.GetTempPath(), "winval-vc.log");
    var code = Run("msiexec.exe",
        "/i \"" + msi + "\" /qn /norestart ACCEPTLICENSE=YES DISABLESCREENPROTECTION=1 INSTALLDIR=\"" + WinValPaths.VeraCryptDir + "\" /l*v \"" + log + "\"", 240000);
    Console.WriteLine("  exit " + code);

    if (code != 0 && code != 3010)
    {
        code = Run("msiexec.exe",
            "/i \"" + msi + "\" /qb /norestart ACCEPTLICENSE=YES DISABLESCREENPROTECTION=1 INSTALLDIR=\"" + WinValPaths.VeraCryptDir + "\"", 300000);
        Console.WriteLine("  retry exit " + code);
    }

    var installed = (code == 0 || code == 3010) &&
        File.Exists(Path.Combine(WinValPaths.VeraCryptDir, VerifiedInstallFiles.Engine));
    if (installed) HideEngineEntry();
    return installed;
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

static string InstalledSetupPath() => Path.Combine(WinValPaths.Root, SetupSelfCopy.InstalledName);

static string WvShimPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "Microsoft", "WindowsApps", "wv.cmd");

static void PersistSetupImage()
{
    string current = Environment.ProcessPath ?? throw new IOException("The current setup executable could not be located.");
    string installed = InstalledSetupPath();
    if (string.Equals(current, installed, StringComparison.OrdinalIgnoreCase))
    {
        _ = SetupSelfCopy.ReadImage(installed);
        return;
    }

    using var rootPin = UninstallTree.PinPrivateLocalFolder(WinValPaths.Root);
    if (Path.Exists(installed) || new FileInfo(installed).LinkTarget is not null)
        _ = SetupSelfCopy.ReadImage(installed); // Refuse a redirected or non-regular installed path.
    string stage = Path.Combine(WinValPaths.Root, ".setup-write-" + Guid.NewGuid().ToString("N") + ".tmp");
    var proof = SetupSelfCopy.CopyCreateNew(current, stage);
    File.Move(stage, installed, overwrite: true);
    if (SetupSelfCopy.ReadImage(installed) != proof)
        throw new IOException("The persistent setup executable could not be independently verified.");
}

static bool InstallOwnedShim()
{
    string shim = WvShimPath();
    if (Path.Exists(shim) || new FileInfo(shim).LinkTarget is not null)
    {
        bool owned = ReadOwnedShim() is not null;
        if (!owned) Console.WriteLine("  Existing wv.cmd was left unchanged.");
        return owned;
    }
    Directory.CreateDirectory(Path.GetDirectoryName(shim)!);
    using var pin = UninstallTree.PinPrivateLocalFolder(Path.GetDirectoryName(shim)!);
    using var output = new FileStream(shim, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    output.Write(System.Text.Encoding.UTF8.GetBytes(SetupSelfCopy.OwnedShimText));
    output.Flush(true);
    return true;
}

static UninstallTree.FileProof? ReadOwnedShim()
{
    try
    {
        var cli = new FileInfo(WinValPaths.CliExe);
        if (!cli.Exists || (cli.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        string path = WvShimPath();
        var info = new FileInfo(path);
        byte[] expected = System.Text.Encoding.UTF8.GetBytes(SetupSelfCopy.OwnedShimText);
        if (!info.Exists || info.Length != expected.Length || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            !SetupSelfCopy.IsOwnedShim(expected, Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", WinValPaths.CliExe))
            return null;
        var observed = UninstallTree.ReadFile(path);
        string expectedSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected));
        return observed.Bytes == expected.Length && observed.Sha256.Equals(expectedSha, StringComparison.OrdinalIgnoreCase)
            ? observed : null;
    }
    catch (Exception ex) when (CopyGateException.IsExpected(ex)) { return null; }
}

static int DispatchUninstall(string[] arguments)
{
    string tempDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    string? self = Environment.ProcessPath;
    if (self is null)
    {
        Console.WriteLine("Could not identify this setup executable. Nothing was removed.");
        return 1;
    }
    SetupSelfCopy.ImageProof? ownedTemp = null;
    try
    {
        if (arguments is ["--uninstall", "--from-temp", var value] &&
            int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int id) &&
            id > 0 && id != Environment.ProcessId)
        {
            if (!SetupSelfCopy.IsExactTempImage(self, tempDirectory) || Inside(WinValPaths.Root, self) ||
                Inside(WinValPaths.Backup, self))
                throw new IOException("The uninstall handoff image is not in the exact private temp location.");
            using (var tempPin = UninstallTree.PinPrivateLocalFolder(tempDirectory))
            {
                var installed = SetupSelfCopy.ReadImage(InstalledSetupPath());
                if (SetupSelfCopy.ReadImage(self) != installed)
                    throw new IOException("The temporary uninstall image does not match the installed setup.");
                ownedTemp = installed;
            }
            // Do not acquire the WinVal mutex or access payload files in the original install
            // directory until the exact parent image has exited.
            if (!SetupSelfCopy.WaitForVerifiedParent(id, InstalledSetupPath(), WinValPaths.Root, ownedTemp))
                throw new IOException("The original setup did not exit or could not be verified within 30 seconds.");
            return Uninstall();
        }
        if (arguments is not ["--uninstall"])
            throw new IOException("The uninstall request did not have a valid handoff.");

        if (Inside(WinValPaths.Root, self))
        {
            using var tempPin = UninstallTree.PinPrivateLocalFolder(tempDirectory);
            if (Inside(WinValPaths.Root, tempDirectory) || Inside(WinValPaths.Backup, tempDirectory))
                throw new IOException("Choose a private local temp outside the installation and repair folders.");
            string copy = SetupSelfCopy.NewTempPath(tempDirectory);
            var proof = SetupSelfCopy.CopyCreateNew(self, copy);
            if (!SetupSelfCopy.IsExactTempImage(copy, tempDirectory) ||
                proof != SetupSelfCopy.ReadImage(InstalledSetupPath()))
                throw new IOException("The exact registered setup image could not be verified for uninstall.");
            var start = new ProcessStartInfo(copy) { UseShellExecute = false, WorkingDirectory = tempDirectory };
            start.ArgumentList.Add("--uninstall");
            start.ArgumentList.Add("--from-temp");
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var heldImage = SetupSelfCopy.HoldVerifiedLaunchImage(copy, proof);
            using var handoff = Process.Start(start) ?? throw new IOException("The verified uninstall copy could not start.");
            return 0; // Release the image handle inside the install root.
        }
        if (SetupSelfCopy.IsExactTempImage(self, tempDirectory))
            throw new IOException("A temporary uninstall copy requires its verified handoff.");
        return Uninstall();
    }
    catch (Exception ex) when (CopyGateException.IsExpected(ex))
    {
        Console.WriteLine(ex.Message);
        Console.WriteLine("Uninstall did not start. Nothing was removed.");
        return 1;
    }
    finally
    {
        if (ownedTemp is not null && !SetupSelfCopy.TryScheduleOwnTempCleanup(self, tempDirectory, ownedTemp))
            Console.WriteLine("The verified temporary setup may remain in your temp folder: " + self);
    }
}

static int Uninstall()
{
    Console.WriteLine("Removing WinVal...");
    using var appGate = new Mutex(false, @"Local\WinVal.Single");
    bool acquired;
    try { acquired = appGate.WaitOne(0); }
    catch (AbandonedMutexException) { acquired = true; }
    if (!acquired)
    {
        Console.WriteLine("Lock the vault and close WinVal before uninstalling. Nothing was removed.");
        return 1;
    }

    string? stamp = null;
    try
    {
        if (!TryAuthorize(out string code)) return 1;
        var ownedShim = ReadOwnedShim();
        // A drive letter by itself does not identify this container; mount the configured file ourselves.
        if (Vault.DriveLetterInUse)
            throw new IOException("Lock the vault and free drive W: before uninstalling.");

        string container = ResolveContainer();
        if (container.Length > 0) UninstallTree.CheckContainerPath(container);
        bool rootExists = Directory.Exists(WinValPaths.Root);
        bool repairExists = Directory.Exists(WinValPaths.Backup);
        if (!rootExists && !repairExists && container.Length == 0)
        {
            RemoveIntegration(ownedShim);
            return 0;
        }

        Console.WriteLine("Vault exports contain ordinary, unencrypted files. Choose an existing private local folder.");
        Console.WriteLine("Do not choose a synced folder (OneDrive or similar), a shared folder, or a network drive.");
        Console.Write("Export folder (leave blank to cancel): ");
        var choice = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(choice))
        {
            Console.WriteLine("Uninstall cancelled. Nothing was removed.");
            return 1;
        }
        string parent = Path.GetFullPath(Path.IsPathFullyQualified(choice)
            ? choice : throw new IOException("Enter a full local folder path."));
        UninstallTree.RequirePrivateLocalParent(parent);
        if (Inside(WinValPaths.Root, parent) || Inside(WinValPaths.Backup, parent) || Inside(Vault.Letter + "\\", parent))
            throw new IOException("Choose a folder outside WinVal, its repair folder, and the mounted vault.");
        if (container.Length > 0 && (Inside(container, parent) ||
            !string.Equals(Vault.FilePath, container, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The configured vault path could not be reverified.");

        stamp = Path.Combine(parent, "WinVal Export " + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        UninstallTree.CreateNewDirectory(stamp);
        using var exportPin = UninstallTree.PinPrivateLocalFolder(stamp);
        string appExport = Path.Combine(stamp, "WinVal");
        string repairExport = Path.Combine(stamp, "Repair");
        string vaultExport = Path.Combine(stamp, "vault-files");
        string vaultFiles = Path.Combine(vaultExport, "files");
        UninstallTree.TreeProof? vaultProof = null;
        if (container.Length > 0)
        {
            UninstallTree.CreateNewDirectory(vaultExport);
            using var manifestParent = UninstallTree.PinPrivateLocalFolder(vaultExport);
            vaultProof = ExportMountedContents(vaultFiles, code);
            VaultManifest.WriteAtomic(Path.Combine(vaultExport, "manifest.json"), vaultProof.Files);
            Console.WriteLine($"Verified {vaultProof.Files.Length} vault files, {vaultProof.Bytes} bytes, including any empty folders.");
        }

        Func<string, FileAttributes, bool>? ExcludeContainer(string root) =>
            container.Length == 0 || !Inside(root, container) ? null :
            (relative, _) => string.Equals(Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))),
                container, StringComparison.OrdinalIgnoreCase);
        var appProof = rootExists ? UninstallTree.Export(WinValPaths.Root, appExport, ExcludeContainer(WinValPaths.Root)) : null;
        var repairProof = repairExists ? UninstallTree.Export(WinValPaths.Backup, repairExport, ExcludeContainer(WinValPaths.Backup)) : null;
        UninstallTree.FileProof? containerProof = container.Length > 0 ? UninstallTree.ReadFile(container) : null;

        bool deleteContainer = false;
        if (containerProof is not null)
        {
            Console.WriteLine("Encrypted container: " + container);
            Console.Write("Keep the container? [Keep] Type DELETE to explicitly decline keeping it: ");
            deleteContainer = UninstallTree.ExplicitlyDeleteContainer(Console.ReadLine());
        }

        // Recheck the output after the prompt. Do not remove on a failed or changed export.
        UninstallTree.RequirePrivateLocalParent(stamp);
        if (vaultProof is not null)
        {
            UninstallTree.VerifyExport(vaultFiles, vaultProof);
            if (!VaultManifest.Read(Path.Combine(vaultExport, "manifest.json")).SequenceEqual(vaultProof.Files))
                throw new IOException("The exported vault manifest changed. Nothing was removed.");
        }
        if (appProof is not null)
        {
            UninstallTree.VerifySource(WinValPaths.Root, appProof, ExcludeContainer(WinValPaths.Root));
            UninstallTree.VerifyExport(appExport, appProof);
        }
        if (repairProof is not null)
        {
            UninstallTree.VerifySource(WinValPaths.Backup, repairProof, ExcludeContainer(WinValPaths.Backup));
            UninstallTree.VerifyExport(repairExport, repairProof);
        }
        if (Vault.DriveLetterInUse || containerProof is not null && ResolveContainer() != container)
            throw new IOException("The vault or its drive changed. Nothing was removed.");

        string containerToKeepOrDelete = container;
        if (containerProof is not null &&
            (Inside(WinValPaths.Root, container) || Inside(WinValPaths.Backup, container)))
        {
            string containingRoot = Inside(WinValPaths.Root, container) ? WinValPaths.Root : WinValPaths.Backup;
            string kept = Path.Combine(Path.GetDirectoryName(containingRoot)!, "WinVal Preserved Vault " +
                Guid.NewGuid().ToString("N") + Path.GetExtension(container));
            containerToKeepOrDelete = UninstallTree.MoveKeptContainer(container, kept, containerProof);
            Console.WriteLine("Encrypted container moved intact to: " + containerToKeepOrDelete);
        }

        if (appProof is not null) UninstallTree.RemoveVerifiedInstallation(WinValPaths.Root, appExport, appProof);
        if (repairProof is not null) UninstallTree.RemoveVerifiedInstallation(WinValPaths.Backup, repairExport, repairProof);
        RemoveIntegration(ownedShim);
        if (containerProof is not null && deleteContainer)
        {
            // Last destructive step: earlier failures always leave the encrypted container intact.
            UninstallTree.VerifyExport(vaultFiles, vaultProof!);
            if (!VaultManifest.Read(Path.Combine(vaultExport, "manifest.json")).SequenceEqual(vaultProof!.Files))
                throw new IOException("The exported vault manifest changed. The encrypted container was kept.");
            UninstallTree.DeleteExactFile(containerToKeepOrDelete, containerProof);
        }
        else if (containerProof is not null)
            Console.WriteLine("Encrypted container kept: " + containerToKeepOrDelete);

        Console.WriteLine("Removed. VeraCrypt is left installed.");
        Console.WriteLine("Verified export: " + stamp);
        return 0;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException
        or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
    {
        Console.WriteLine(ExportFailure(ex));
        Console.WriteLine("Uninstall did not finish. WinVal did not remove any unverified file.");
        if (stamp is not null) Console.WriteLine("Check any exported or partial files at: " + stamp);
        return 1;
    }
    finally
    {
        appGate.ReleaseMutex();
        Thread.Sleep(3000);
    }
}

static bool Inside(string root, string path) => VerifiedUninstallExport.LivesInsideInstallRoot(root, path);

static string ResolveContainer()
{
    string pointer = Path.Combine(WinValPaths.Root, "vault.path");
    if (!File.Exists(pointer))
    {
        if (new FileInfo(pointer).LinkTarget is not null || Directory.Exists(pointer))
            throw new IOException("The vault pointer is not an ordinary file.");
        return "";
    }
    _ = UninstallTree.ReadFile(pointer);
    string raw = File.ReadAllText(pointer).Trim();
    if (!Path.IsPathFullyQualified(raw))
        throw new IOException("The configured vault path is not absolute.");
    string full = Path.GetFullPath(raw);
    if (!string.Equals(raw, full, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(pointer, full, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        throw new IOException("The configured vault path is missing or could not be established.");
    return full;
}

static bool TryAuthorize(out string code)
{
    code = "";
    string pointer = Path.Combine(WinValPaths.Root, "vault.path");
    bool store = Directory.Exists(WinValPaths.StoreDir) &&
        Directory.EnumerateFileSystemEntries(WinValPaths.StoreDir).Any();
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

static UninstallTree.TreeProof ExportMountedContents(string destination, string code)
{
    if (Vault.DriveLetterInUse || !Vault.Mount(code))
        throw new IOException("Could not open the configured vault with the unlock code. Nothing was removed.");
    try
    {
        using var lease = new MountedRootLease(() => Vault.IsMounted
            ? new VaultObservation(VaultStatus.Unlocked, Vault.Letter[0])
            : new VaultObservation(VaultStatus.Locked));
        if (EncryptedFlatMoveJournal.FindOperationDirectories(lease).Any(path =>
                !EncryptedFlatMoveJournal.TryPruneVerifiedRollback(lease, path)) ||
            Directory.EnumerateFileSystemEntries(lease.Root, ".prifol-copy-*", SearchOption.TopDirectoryOnly).Any())
            throw new IOException("There is interrupted move data in the vault. Reopen WinVal to review it before uninstalling.");
        return UninstallTree.Export(lease.Root, destination, (relative, attributes) =>
            !relative.Contains('/') && attributes.HasFlag(FileAttributes.Directory) &&
            (relative.Equals("WinVal-Move-Journal", StringComparison.OrdinalIgnoreCase) ||
             attributes.HasFlag(FileAttributes.System) &&
             (relative.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
              relative.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))), lease.Recheck);
    }
    finally
    {
        if (!Vault.TryDismount() || Vault.IsMounted)
            throw new IOException("The vault could not be locked after export. No original files were removed.");
    }
}

static string ExportFailure(Exception ex) => ex switch
{
    IncompleteUninstallExportException incomplete => incomplete.Message + " Staging: " + incomplete.StagingPath,
    CopyGateException gate => gate.Explain(),
    _ => ex.Message
};

static void RemoveIntegration(UninstallTree.FileProof? ownedShim)
{
    if (ownedShim is not null)
    {
        try { UninstallTree.DeleteExactFile(WvShimPath(), ownedShim); }
        catch (Exception ex) when (CopyGateException.IsExpected(ex))
        { Console.WriteLine("wv.cmd changed or could not be verified for removal; it was kept."); }
    }

    using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
        run?.DeleteValue(WinValPaths.RunValue, false);

    Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinVal", false);

    var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    try { File.Delete(Path.Combine(desk, "WinVal.lnk")); } catch { }
    try { File.Delete(Path.Combine(desk, "WinVal Browser.lnk")); } catch { }
}