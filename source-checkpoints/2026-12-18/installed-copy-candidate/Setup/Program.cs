using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using WinVal.Shared;

const string registrationPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinVal";
Console.Title = "WinVal Setup";
if (args.Length == 1 && args[0] == "--uninstall")
{
    Console.Error.WriteLine("Safe uninstall is not yet enabled in this build. Nothing was removed.");
    return 1;
}
if (args.Length == 1 && args[0] == "--repair")
{
    Console.Error.WriteLine("Repair needs a signed WinVal review package and is not enabled. No files were changed.");
    return 1;
}
bool verifyOnly = args.Length == 1 && args[0] == "--verify";
if (args.Length != 0 && !verifyOnly)
{
    Console.Error.WriteLine("Usage: WinVal.Setup.exe [--verify|--repair|--uninstall]");
    return 2;
}

try
{
    Assembly host = Assembly.GetExecutingAssembly();
    using Stream pinFile = host.GetManifestResourceStream("WinVal.Installer.ApprovedPins.json")
        ?? throw new InvalidDataException("This build has no approved payload or VeraCrypt hashes. Setup is disabled.");
    var pins = JsonSerializer.Deserialize<Dictionary<string, string>>(pinFile)
        ?? throw new InvalidDataException("Setup digests are missing.");
    var expected = new[] { VerifiedInstallFiles.App, VerifiedInstallFiles.Launcher,
        VerifiedInstallFiles.Engine, VerifiedInstallFiles.Formatter };
    if (pins.Count != expected.Length || expected.Any(n => !pins.ContainsKey(n)))
        throw new InvalidDataException("Setup digests do not describe the expected package.");
    foreach (string name in new[] { VerifiedInstallFiles.Engine, VerifiedInstallFiles.Formatter })
        VerifiedInstallFiles.Verify(Path.Combine(WinValPaths.VeraCryptDir, name), pins[name]);

    string payload = Path.Combine(AppContext.BaseDirectory, "payload");
    var payloadDigests = new Dictionary<string, string>
    {
        [VerifiedInstallFiles.App] = pins[VerifiedInstallFiles.App],
        [VerifiedInstallFiles.Launcher] = pins[VerifiedInstallFiles.Launcher],
    };
    foreach (var pair in payloadDigests)
        VerifiedInstallFiles.Verify(Path.Combine(payload, pair.Key), pair.Value);

    if (verifyOnly)
    {
        Console.WriteLine("The previously approved VeraCrypt binaries and the application payload match their SHA-256 digests. No files or settings were changed.");
        return 0;
    }
    string setup = Environment.ProcessPath ?? throw new IOException("Setup location is unavailable.");
    string shimDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "WindowsApps");
    VerifiedInstallFiles.CheckDirectoryChain(shimDirectory);
    string shim = Path.Combine(shimDirectory, "wv.cmd");
    using (var existing = Registry.CurrentUser.OpenSubKey(registrationPath))
        if (existing is not null || VerifiedInstallFiles.ExistsIncludingLink(shim))
            throw new IOException("An existing Apps & Features entry or wv command was found. Setup will not replace it.");

    VerifiedInstallFiles.InstallFresh(WinValPaths.Root, payload, setup, payloadDigests);
    using (var file = new FileStream(shim, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
    {
        byte[] command = Encoding.ASCII.GetBytes("@echo off\r\n\"%LOCALAPPDATA%\\WinVal\\wv.exe\" %*\r\n");
        file.Write(command);
        file.Flush(true);
    }

    using (var entry = Registry.CurrentUser.CreateSubKey(registrationPath))
    {
        entry.SetValue("DisplayName", WinValPaths.Product);
        entry.SetValue("DisplayVersion", host.GetName().Version?.ToString(3) ?? "1.0.0");
        entry.SetValue("Publisher", WinValPaths.Company);
        entry.SetValue("InstallLocation", WinValPaths.Root);
        entry.SetValue("DisplayIcon", WinValPaths.AppExe);
        entry.SetValue("UninstallString", $"\"{Path.Combine(WinValPaths.Root, VerifiedInstallFiles.Setup)}\" --uninstall");
        entry.SetValue("NoModify", 1, RegistryValueKind.DWord);
        entry.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    Console.WriteLine("WinVal files are installed for this Windows user. Type wv to open WinVal.");
    Console.WriteLine("This review build does not register a Windows service or enable removal of vault data.");
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
{
    Console.Error.WriteLine("Setup stopped: " + ex.Message);
    Console.Error.WriteLine("No existing installation was overwritten. If this was a fresh partial setup, leave its data intact for review.");
    return 1;
}

