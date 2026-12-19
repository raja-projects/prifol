using WinVal.Shared;
using WinVal.VaultOnly;
using System.Text.Json;

if (args.Length == 0 || args is ["--portable"])
{
    // Pure policy/schema smoke only. No Win32 or installed vault is exercised.
    foreach (string name in new[] { "chapter 1.txt", "IMG_01.jpeg", "தமிழ்.txt" })
        VerifiedUninstallExport.CheckName(name);
    foreach (string name in new[] { "", "../a", @"..\a", "C:a", "COM1.txt", "LPT¹.txt", "NUL ", "last.", " leading", "portableFolder/entry" })
    {
        try { VerifiedUninstallExport.CheckName(name); }
        catch (IOException) { continue; }
        throw new Exception("Invalid flat name accepted: " + name);
    }
    string root = Directory.CreateTempSubdirectory("winval-export-portable-").FullName;
    string portableFolder = Directory.CreateDirectory(Path.Combine(root, "files")).FullName;
    File.WriteAllText(Path.Combine(portableFolder, "example.txt"), "Synthetic fixture");
    var original = VaultManifest.Capture(portableFolder);
    string manifest = Path.Combine(root, "manifest.json");
    VaultManifest.WriteAtomic(manifest, original);
    using (var json = JsonDocument.Parse(File.ReadAllText(manifest)))
    {
        string[] keys = ["relativePath", "size", "modifiedUtc", "sha256"];
        if (!json.RootElement.EnumerateArray().Single().EnumerateObject().Select(x => x.Name).SequenceEqual(keys))
            throw new Exception("Incorrect manifest shape.");
    }
    if (!VaultManifest.Verify(portableFolder, VaultManifest.Read(manifest))) throw new Exception("Round trip did not verify.");
    File.WriteAllText(Path.Combine(portableFolder, "example.txt"), "Tampered fixture");
    if (VaultManifest.Verify(portableFolder, VaultManifest.Read(manifest))) throw new Exception("Tampering was not detected.");
    Console.WriteLine("PASS 3 allowed names, 10 rejected names, unchanged manifest schema, round trip, tamper refusal.");
    int publishes = 0;
    string MakeStage(string name)
    {
        string stage = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        string files = Directory.CreateDirectory(Path.Combine(stage, "files")).FullName;
        string file = Path.Combine(files, "example.txt");
        File.WriteAllText(file, "Synthetic fixture");
        File.SetLastWriteTimeUtc(file, original.Single().ModifiedUtc.UtcDateTime);
        VaultManifest.WriteAtomic(Path.Combine(stage, "manifest.json"), original);
        return stage;
    }
    void Gate(string stage, Action? recheck = null, CancellationToken cancel = default) =>
        VerifiedUninstallExport.PublishVerifiedStage(stage, original, recheck ?? (() => {}), () => publishes++, cancel);
    void NotPublished(string name, string stage, Action? recheck = null, CancellationToken cancel = default)
    {
        int before = publishes;
        try { Gate(stage, recheck, cancel); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            if (publishes != before) throw new Exception("Publish attempted after rejection.");
            Console.WriteLine("PASS " + name);
            return;
        }
        throw new Exception("Unexpected publish: " + name);
    }
    Gate(MakeStage("complete"));
    if (publishes != 1) throw new Exception("A valid stage did not reach the publish boundary exactly once.");
    Console.WriteLine("PASS verified stage invoked publish exactly once");
    string interrupted = Directory.CreateDirectory(Path.Combine(root, "interrupted")).FullName;
    Directory.CreateDirectory(Path.Combine(interrupted, "files"));
    NotPublished("interrupted staging without manifest never published", interrupted);
    string mutation = MakeStage("mutation");
    NotPublished("same-size staged mutation during source recheck never published", mutation, () =>
    {
        string file = Path.Combine(mutation, "files", "example.txt");
        File.WriteAllText(file, "Synthetic altered");
        File.SetLastWriteTimeUtc(file, original.Single().ModifiedUtc.UtcDateTime);
    });
    string extra = MakeStage("extra");
    Directory.CreateDirectory(Path.Combine(extra, "files", "nested"));
    NotPublished("unexpected empty directory never published", extra);
    string sidecar = MakeStage("sidecar");
    File.WriteAllText(Path.Combine(sidecar, "unexpected.txt"), "extra");
    NotPublished("unexpected sidecar never published", sidecar);
    string invalidManifest = MakeStage("bad-manifest");
    File.WriteAllText(Path.Combine(invalidManifest, "manifest.json"), "[]");
    NotPublished("wrong manifest never published", invalidManifest);
    NotPublished("lease recheck failure never published", MakeStage("recheck-failed"),
        () => throw new IOException("Synthetic identity lost."));
    using var cancelSource = new CancellationTokenSource();
    NotPublished("cancellation during source recheck never published", MakeStage("cancel"),
        cancelSource.Cancel, cancelSource.Token);
    string late = MakeStage("late");
    string destination = Directory.CreateDirectory(Path.Combine(root, "exists")).FullName;
    string sentinel = Path.Combine(destination, "keep.txt");
    File.WriteAllText(sentinel, "do not overwrite");
    try
    {
        VerifiedUninstallExport.PublishVerifiedStage(late, original, () => {}, () => Directory.Move(late, destination), default);
        throw new Exception("Destination collision was unexpectedly published.");
    }
    catch (IOException)
    {
        if (File.ReadAllText(sentinel) != "do not overwrite" || !Directory.Exists(late))
            throw new Exception("A destination collision changed existing data or lost the stage.");
        Console.WriteLine("PASS portable publisher rejects an existing nonempty destination");
    }


    foreach (string? defaultKeep in new string?[] { null, "", "keep", "N", "no", "?" })
        if (UninstallTree.ExplicitlyDeleteContainer(defaultKeep))
            throw new Exception("A missing or ambiguous response deleted the encrypted container.");
    if (!UninstallTree.ExplicitlyDeleteContainer(" DELETE "))
        throw new Exception("An explicitly typed DELETE was not recognized.");
    string uninstallRoot = Directory.CreateTempSubdirectory("winval-uninstall-entry-").FullName;
    try
    {
        string nativeSource = Directory.CreateDirectory(Path.Combine(uninstallRoot, "vault")).FullName;
        Directory.CreateDirectory(Path.Combine(nativeSource, "empty", "child"));
        string loose = Path.Combine(nativeSource, "loose.txt");
        File.WriteAllText(loose, "loose data");
        File.WriteAllText(Path.Combine(nativeSource, "container.dat"), "opaque synthetic bytes");
        var actual = UninstallTree.Export(nativeSource, Path.Combine(uninstallRoot, "restored"),
            (relative, _) => relative == "container.dat");
        string restored = Path.Combine(uninstallRoot, "restored");
        if (actual.Files.Length != 1 || actual.Bytes != 10 ||
            !Directory.Exists(Path.Combine(restored, "empty", "child")) ||
            File.ReadAllText(Path.Combine(restored, "loose.txt")) != "loose data" ||
            File.Exists(Path.Combine(restored, "container.dat")) ||
            !File.Exists(Path.Combine(nativeSource, "container.dat")))
            throw new Exception("Loose data, empty folders, or the encrypted container were handled incorrectly.");
        UninstallTree.VerifyExport(restored, actual);
        File.WriteAllText(Path.Combine(restored, "loose.txt"), "fake bytes");
        try
        {
            UninstallTree.VerifyExport(restored, actual);
            throw new Exception("A changed export was accepted.");
        }
        catch (IOException) { }
        if (File.ReadAllText(loose) != "loose data") throw new Exception("Original loose file changed.");
        Console.WriteLine("PASS explicit container decision, loose files, empty folders, and changed export refusal.");
    }
    finally { Directory.Delete(uninstallRoot, recursive: true); }

    string treeRoot = Directory.CreateTempSubdirectory("winval-export-tree-").FullName;
    try
    {
        string app = Path.Combine(treeRoot, "WinVal");
        Directory.CreateDirectory(Path.Combine(app, "store", "a"));
        Directory.CreateDirectory(Path.Combine(app, "store", "b"));
        File.WriteAllText(Path.Combine(app, "store", "a", "note.txt"), "one");
        File.WriteAllText(Path.Combine(app, "store", "b", "note.txt"), "two");
        File.WriteAllText(Path.Combine(app, "vault.path"), @"D:\Vaults\WinValVault.dat");
        string treeDest = Path.Combine(treeRoot, "exported");
        var tree = VerifiedUninstallExport.ExportDirectory(app, treeDest);
        if (tree.Files != 3 || tree.ExportPath != treeDest) throw new Exception("Tree export count.");
        if (File.ReadAllText(Path.Combine(treeDest, "store", "a", "note.txt")) != "one" ||
            File.ReadAllText(Path.Combine(treeDest, "store", "b", "note.txt")) != "two")
            throw new Exception("Same file name in two folders collided or was dropped.");
        if (File.ReadAllText(Path.Combine(treeDest, "vault.path")) != File.ReadAllText(Path.Combine(app, "vault.path")) ||
            File.ReadAllText(Path.Combine(app, "store", "a", "note.txt")) != "one")
            throw new Exception("Export changed the source or dropped vault.path.");
        try { VerifiedUninstallExport.ExportDirectory(app, treeDest); throw new Exception("Existing export overwritten."); }
        catch (IOException) { }
        if (File.ReadAllText(Path.Combine(treeDest, "store", "b", "note.txt")) != "two")
            throw new Exception("Refused export changed the destination.");
        try { VerifiedUninstallExport.ExportDirectory(app, Path.Combine(app, "inside")); throw new Exception("Nested export accepted."); }
        catch (IOException) { }
        if (File.ReadAllText(Path.Combine(app, "store", "a", "note.txt")) != "one")
            throw new Exception("Nested refusal damaged the source.");
        string sibling = Path.Combine(treeRoot, "WinVal-extra");
        Directory.CreateDirectory(sibling);
        string outside = Path.Combine(sibling, "WinValVault.dat");
        File.WriteAllText(outside, "container");
        if (!VerifiedUninstallExport.LivesInsideInstallRoot(app, Path.Combine(app, "store", "a", "note.txt")) ||
            !VerifiedUninstallExport.LivesInsideInstallRoot(app, app) ||
            VerifiedUninstallExport.LivesInsideInstallRoot(app, outside) ||
            VerifiedUninstallExport.LivesInsideInstallRoot(app, sibling))
            throw new Exception("Install-root boundary misclassified the vault file.");
        if (File.ReadAllText(outside) != "container") throw new Exception("Outside vault file was modified.");
        Console.WriteLine("PASS nested export keeps both note.txt files, preserves vault.path, leaves the source and outside vault file, and refuses overwrite.");
    }
    finally
    {
        Directory.Delete(treeRoot, recursive: true);
    }
    return 0;
}

if (!OperatingSystem.IsWindows() || args.Length != 2)
{
    Console.Error.WriteLine("Not run: use Windows and supply two separate local disposable NTFS drive roots.");
    return 2;
}
if (args.Any(a => !Path.IsPathFullyQualified(a) || Path.GetPathRoot(a) != a) ||
    string.Equals(args[0], args[1], StringComparison.OrdinalIgnoreCase))
    throw new ArgumentException("Use two distinct disposable drive roots.");
string id = Guid.NewGuid().ToString("N");
string folder = "winval-source-fixture-" + id;
string source = Path.Combine(args[0], folder);
string destinationParent = Path.Combine(args[1], "winval-export-fixture-" + id);
Directory.CreateDirectory(source);
Directory.CreateDirectory(destinationParent);
File.WriteAllText(Path.Combine(source, "a.txt"), "Synthetic A");
File.WriteAllText(Path.Combine(source, "b.txt"), "Synthetic B");
var expected = VaultManifest.Capture(source);
var lease = new FixtureLease(args[0]);
string Good(string name) => Path.Combine(destinationParent, name);
void Check(bool okay, string reason) { if (!okay) throw new Exception(reason); }
void Refuses(Action action, string label)
{
    try { action(); }
    catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
    {
        Console.WriteLine($"PASS {label}");
        return;
    }
    throw new Exception("Expected refusal: " + label);
}

var export = VerifiedUninstallExport.Export(lease, folder, Good("happy"), expected);
Check(export.Files == 2 && export.ExportPath == Good("happy"), "Incorrect receipt.");
Check(VaultManifest.Verify(Path.Combine(export.ExportPath, "files"), expected), "Destination content differs.");
Check(VaultManifest.Verify(source, expected), "Source fixture changed.");
using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(export.ExportPath, "manifest.json"))))
{
    var keys = new[] { "relativePath", "size", "modifiedUtc", "sha256" };
    Check(doc.RootElement.EnumerateArray().All(e => e.EnumerateObject().Select(p => p.Name).SequenceEqual(keys)), "Manifest shape changed.");
}
Console.WriteLine("PASS fresh destination, copied hashes/timestamps, four manifest fields, intact source");

Refuses(() => VerifiedUninstallExport.Export(lease, folder, Good("happy"), expected), "existing directory");
Check(VaultManifest.Verify(Path.Combine(export.ExportPath, "files"), expected), "Existing destination changed.");
File.WriteAllText(Good("taken"), "untouched");
Refuses(() => VerifiedUninstallExport.Export(lease, folder, Good("taken"), expected), "existing file");
Check(File.ReadAllText(Good("taken")) == "untouched", "Existing file overwritten.");

Refuses(() => VerifiedUninstallExport.Export(lease, folder, Good("wrong-hash"),
    expected.Select(x => x with { Sha256 = new string('0', 64) })), "wrong manifest hash");
Check(!Path.Exists(Good("wrong-hash")), "Invalid destination published.");
Refuses(() => VerifiedUninstallExport.Export(lease, folder, Good("traversal"),
    expected.Select(x => x with { RelativePath = "../a.txt" })), "traversal");
Refuses(() => VerifiedUninstallExport.Export(lease, folder, Path.Combine(args[0], "unused-" + id), expected), "same volume");
using (File.Open(Path.Combine(source, "a.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    Refuses(() => VerifiedUninstallExport.Export(lease, folder, Good("held"), expected), "held file");

var fault = new FixtureLease(args[0]) { FailSecond = true };
Refuses(() => VerifiedUninstallExport.Export(fault, folder, Good("partial"), expected), "lease failure after staging");
Check(!Path.Exists(Good("partial")), "Partial export published.");
Check(Directory.GetDirectories(destinationParent, ".winval-export-incomplete-*").Length == 1, "Missing isolated staging folder.");
var race = new FixtureLease(args[0]) { AtSecond = () => Directory.CreateDirectory(Good("race")) };
Refuses(() => VerifiedUninstallExport.Export(race, folder, Good("race"), expected), "late destination collision");
Check(!Directory.EnumerateFileSystemEntries(Good("race")).Any(), "Late collision destination changed.");

File.WriteAllText(Path.Combine(source, "a.txt") + ":synthetic", "extra stream");
Refuses(() => VerifiedUninstallExport.Export(lease, folder, Good("ads"), expected), "alternate stream");
Directory.CreateDirectory(Path.Combine(source, "nested"));
Refuses(() => VerifiedUninstallExport.Export(lease, folder, Good("nest"), expected), "nested tree");
Check(File.ReadAllText(Path.Combine(source, "a.txt")) == "Synthetic A" &&
    File.ReadAllText(Path.Combine(source, "b.txt")) == "Synthetic B", "Source content unexpectedly changed.");
Console.WriteLine("All synthetic cases passed; fixtures intentionally retained at " + source + " and " + destinationParent);
return 0;

sealed class FixtureLease(string root) : IVerifiedVaultLease
{
    private int calls;
    public string Root => root;
    public bool FailSecond { get; init; }
    public Action? AtSecond { get; init; }
    public void Recheck()
    {
        if (++calls != 2) return;
        AtSecond?.Invoke();
        if (FailSecond) throw new IOException("Synthetic identity failure.");
    }
}
