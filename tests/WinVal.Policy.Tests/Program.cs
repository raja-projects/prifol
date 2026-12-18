using System.Security.Cryptography;
using WinVal.VaultOnly;
using WinVal.Shared;

static void Demand(bool value, string title)
{
    if (!value) throw new Exception(title);
    Console.WriteLine("PASS " + title);
}
CheckV1PackagingPolicies();

static void CheckV1PackagingPolicies()
{
    var root = Path.Combine(Path.GetTempPath(), "WinVal-launch-policy-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var engineDir = Path.Combine(root, "Engine files");
        Directory.CreateDirectory(engineDir);
        File.WriteAllText(Path.Combine(engineDir, VerifiedInstallFiles.Engine), "not a real executable");
        var formatter = Path.Combine(engineDir, VerifiedInstallFiles.Formatter);
        var pointer = Path.Combine(root, "vault.path");
        var container = Path.Combine(root, "Test vault.dat");
        const string placeholderCode = "quote\" and spaces 9";
        bool Create(Func<System.Diagnostics.ProcessStartInfo, int> run) =>
            WinVal.App.Vault.CreateWithFormatter(container, 1, placeholderCode, engineDir, pointer, run);
        Demand(!Create(_ => throw new Exception("Missing formatter was invoked")) && !File.Exists(pointer),
            "vault creation requires the formatter rather than the mount executable");
        File.WriteAllText(formatter, "synthetic formatter");
        Demand(!Create(_ => 0) && !File.Exists(pointer),
            "formatter success with no output never publishes vault.path");
        Demand(!Create(_ => { File.WriteAllBytes(container, [0]); return 0; }) && !File.Exists(pointer),
            "formatter success with the wrong byte length never publishes vault.path");
        Demand(!Create(_ => throw new Exception("Existing file was passed to the formatter")) &&
            new FileInfo(container).Length == 1, "an existing container is not passed to /force");
        File.Delete(container);
        void CreateExactFile()
        {
            using var file = File.Create(container);
            file.SetLength(1024L * 1024L);
        }
        Demand(!Create(_ => { CreateExactFile(); return 1; }) && !File.Exists(pointer),
            "nonzero formatter result is refused even if the output size matches");
        File.Delete(container);
        Demand(Create(start =>
        {
            Demand(start.FileName == formatter && !start.UseShellExecute && start.WorkingDirectory == engineDir &&
                start.Arguments.Length == 0 && start.ArgumentList.SequenceEqual(new[] {
                    "/create", container, "/size", "1M", "/password", placeholderCode, "/hash", "sha512",
                    "/encryption", "AES", "/filesystem", "NTFS", "/quick", "/force", "/silent"
                }), "the formatter receives separate argv elements including paths and codes with spaces or quotes");
            CreateExactFile();
            return 0;
        }) && File.ReadAllText(pointer) == container, "exact formatter output publishes the vault pointer");

        var desktop = Path.Combine(root, "Public Desktop");
        var startMenu = Path.Combine(root, "Common Start Menu");
        var engineMenu = Path.Combine(startMenu, "Programs", "VeraCrypt");
        Directory.CreateDirectory(desktop);
        Directory.CreateDirectory(engineMenu);
        var link = Path.Combine(desktop, "VeraCrypt.lnk");
        var menuLink = Path.Combine(engineMenu, "VeraCrypt.lnk");
        var other = Path.Combine(startMenu, "Programs", "Other.lnk");
        File.WriteAllText(link, "synthetic shortcut");
        File.WriteAllText(menuLink, "synthetic shortcut");
        File.WriteAllText(other, "unrelated shortcut");
        EngineShortcutCleanup.RemoveForFreshInstall(false, desktop, startMenu);
        Demand(File.Exists(link) && File.Exists(menuLink), "an already present engine keeps its shortcuts");
        EngineShortcutCleanup.RemoveForFreshInstall(true, desktop, startMenu);
        Demand(!File.Exists(link) && !Directory.Exists(engineMenu) && File.Exists(other) &&
            File.Exists(formatter) && File.Exists(Path.Combine(engineDir, VerifiedInstallFiles.Engine)),
            "a fresh engine install removes only its two shortcut locations, not the engine");
    }
    finally { Directory.Delete(root, recursive: true); }
}

var root = Path.Combine(Path.GetTempPath(), "WinVal-policy-" + Guid.NewGuid().ToString("N"), "WinVal");
var cache = Path.Combine(root, "repair");
Directory.CreateDirectory(cache);
try
{
    byte[] sample = [1, 2, 3, 4];
    string sha = Convert.ToHexString(SHA256.HashData(sample));
    string vault = Path.Combine(root, "vault.test");
    File.WriteAllBytes(vault, [9, 8]);
    var pins = new Dictionary<string, string>();
    foreach (string n in new[] { "WinVal.exe", "wv.exe" })
    {
        File.WriteAllBytes(Path.Combine(cache, n), sample);
        pins[n] = sha;
    }
    string target = Path.Combine(root, "WinVal.exe");
    string launcher = Path.Combine(root, "wv.exe");
    var signatures = new FakeSignature(false);
    var reject = new ExplicitRepair(root, pins, signatures);
    Demand(!File.Exists(target) && signatures.Calls == 0, "construction never invokes repair");
    try { reject.RestoreMissingInstalledBinaries(); throw new Exception("Unsigned backup accepted"); }
    catch (InvalidDataException) { }
    Demand(!File.Exists(target) && !File.Exists(launcher) && signatures.Calls == 1, "signature refusal installs nothing");
    var good = new FakeSignature(true);
    File.WriteAllBytes(Path.Combine(cache, "wv.exe"), [7, 7]);
    try { new ExplicitRepair(root, pins, good).RestoreMissingInstalledBinaries(); throw new Exception("Bad hash accepted"); }
    catch (InvalidDataException) { }
    Demand(!File.Exists(target) && !File.Exists(launcher) && good.Calls == 1, "second-file corruption leaves both targets alone");
    File.WriteAllBytes(Path.Combine(cache, "wv.exe"), sample);
    var restore = new ExplicitRepair(root, pins, good);
    restore.RestoreMissingInstalledBinaries();
    Demand(File.ReadAllBytes(target).SequenceEqual(sample) && File.ReadAllBytes(launcher).SequenceEqual(sample), "explicit verified two-file restore");
    File.WriteAllBytes(target, [8, 8]);
    try { restore.RestoreMissingInstalledBinaries(); throw new Exception("Existing incorrect copy accepted"); }
    catch (IOException caught) when (caught.Message.Contains("did not replace")) { }
    Demand(File.ReadAllBytes(target).SequenceEqual(new byte[] { 8, 8 }) && File.ReadAllBytes(vault).SequenceEqual(new byte[] { 9, 8 }), "corrupt installed executable and vault both preserved");
    Demand(!Directory.EnumerateFiles(root, ".winval-repair-*").Any(), "private repair stages cleaned");
}
finally
{
    foreach (string dir in new[] { cache, root })
    {
        foreach (string file in Directory.EnumerateFiles(dir))
            File.Delete(file);
        Directory.Delete(dir);
    }
    Directory.Delete(Path.GetDirectoryName(root)!);
}

RunInstallerTests();

static void RunInstallerTests()
{
    string scratch = Path.Combine(Path.GetTempPath(), "WinVal-install-tests-" + Guid.NewGuid().ToString("N"));
    string payload = Path.Combine(scratch, "payload");
    string installed = Path.Combine(scratch, "WinVal");
    string setup = Path.Combine(scratch, VerifiedInstallFiles.Setup);
    byte[] app = [15, 16, 17], launcher = [25, 26], setupBytes = [35, 36];
    var pins = new Dictionary<string, string>
    {
        [VerifiedInstallFiles.App] = Convert.ToHexString(SHA256.HashData(app)),
        [VerifiedInstallFiles.Launcher] = Convert.ToHexString(SHA256.HashData(launcher)),
    };
    Directory.CreateDirectory(payload);
    try
    {
        File.WriteAllBytes(setup, setupBytes);
        File.WriteAllBytes(Path.Combine(payload, VerifiedInstallFiles.App), app);
        File.WriteAllBytes(Path.Combine(payload, VerifiedInstallFiles.Launcher), [9]);
        try { VerifiedInstallFiles.InstallFresh(installed, payload, setup, pins); throw new Exception("Wrong payload accepted"); }
        catch (InvalidDataException) { }
        Demand(!Path.Exists(installed), "install rejects tampered payload before creating installed root");

        File.WriteAllBytes(Path.Combine(payload, VerifiedInstallFiles.Launcher), launcher);
        VerifiedInstallFiles.InstallFresh(installed, payload, setup, pins);
        Demand(File.ReadAllBytes(Path.Combine(installed, VerifiedInstallFiles.App)).SequenceEqual(app) &&
               File.ReadAllBytes(Path.Combine(installed, VerifiedInstallFiles.Launcher)).SequenceEqual(launcher) &&
               File.ReadAllBytes(Path.Combine(installed, VerifiedInstallFiles.Setup)).SequenceEqual(setupBytes),
               "fresh install commits exact app, launcher and setup bytes");
        string repair = Path.Combine(installed, "repair");
        Demand(File.ReadAllBytes(Path.Combine(repair, VerifiedInstallFiles.App)).SequenceEqual(app) &&
               File.ReadAllBytes(Path.Combine(repair, VerifiedInstallFiles.Launcher)).SequenceEqual(launcher),
               "fresh install retains verified app and launcher repair copies only");
        Demand(Directory.GetFiles(installed).Length == 3 && Directory.GetDirectories(installed).Length == 1 &&
               Directory.GetFiles(repair).Length == 2,
               "fresh install's file list has no service or background component");

        string existing = Path.Combine(installed, "existing-data.test");
        File.WriteAllBytes(existing, [4]);
        try { VerifiedInstallFiles.InstallFresh(installed, payload, setup, pins); throw new Exception("Existing install overwritten"); }
        catch (IOException e) when (e.Message.Contains("existing installation")) { }
        Demand(File.ReadAllBytes(existing).SequenceEqual(new byte[] { 4 }) &&
               File.ReadAllBytes(Path.Combine(installed, VerifiedInstallFiles.App)).SequenceEqual(app),
               "existing data and app preserved when reinstall is refused");
        Demand(!Directory.EnumerateDirectories(scratch, ".winval-setup-*").Any(), "no stage left after success or preflight failure");
    }
    finally
    {
        foreach (var dir in new[] { Path.Combine(installed, "repair"), installed, payload, scratch })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir)) File.Delete(f);
            Directory.Delete(dir);
        }
    }
}

GeneralTests.Run();

sealed class FakeSignature(bool pass) : IPackageSignature
{
    public int Calls;
    public bool IsApproved(string stagedFile) { Calls++; return pass; }
}



