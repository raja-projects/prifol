using WinVal.Shared;
using WinVal.VaultOnly;

if (args is ["--native-windows-vault-fixture"]) return NativeFixtures();

// Proves the restored native boundary and journal are linked, and that a vault which is
// not confirmed open is refused before any move. This does not move a folder into a
// mounted VeraCrypt volume. That check needs a clean Windows 10 or Windows 11 VM.

string root = Path.Combine(Path.GetTempPath(), "winval-move-refusal-" + Guid.NewGuid().ToString("N"));
string source = Path.Combine(root, "Notes");
Directory.CreateDirectory(source);
File.WriteAllText(Path.Combine(source, "a.txt"), "keep");
try
{
    if (typeof(WindowsFlatMoveBoundary).Name != nameof(WindowsFlatMoveBoundary) ||
        typeof(EncryptedFlatMoveJournal).Name != nameof(EncryptedFlatMoveJournal) ||
        typeof(VerifiedFlatFolderMove).Name != nameof(VerifiedFlatFolderMove))
        throw new Exception("Native move types were not linked.");

    try
    {
        _ = new MountedRootLease(() => new VaultObservation(VaultStatus.Locked));
        throw new Exception("A locked vault was accepted.");
    }
    catch (PlatformNotSupportedException) when (!OperatingSystem.IsWindows())
    {
        Console.WriteLine("PASS non-Windows refuses the mounted-root lease before any move.");
    }
    catch (CopyGateException ex) when (OperatingSystem.IsWindows() && ex.Stage == CopyStage.ProviderIdentity)
    {
        Console.WriteLine("PASS a locked vault is refused before a native move: " + ex.Explain());
    }

    if (File.ReadAllText(Path.Combine(source, "a.txt")) != "keep" || !Directory.Exists(source))
        throw new Exception("Refusal changed the source folder.");
    Console.WriteLine("PASS source folder still present. Native verified move was not executed.");

    CheckRecovery();
    CheckNestedRoundTrip();
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

static void CheckRecovery()
{
    var op = Guid.NewGuid();
    var original = new MoveTree(1, 11, [new("a.txt", 12, 4, 12345, new string('A', 64))]);
    var destination = new MoveTree(2, 21, [original.Entries[0] with { FileId = 22 }]);
    void Assert(bool test, string message) { if (!test) throw new Exception(message); }
    void Refuse(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new Exception("Expected refusal.");
    }

    // Simulate terminating during copy and restarting without a published destination.
    var journal = new InMemoryJournal();
    var first = new RecoveryBoundary(original, destination) { RefuseCopy = true };
    Refuse(() => new VerifiedFlatFolderMove(first, journal).Execute(op, true));
    Assert(journal.State?.Phase == FolderMovePhase.CopyIntent && first.Original && first.Retired == 0,
        "An interrupted copy cannot remove source entries.");
    var resumed = new RecoveryBoundary(original, destination);
    var result = new VerifiedFlatFolderMove(resumed, journal).Execute(op, true);
    Assert(result == FolderMoveOutcome.Recovered && resumed.Published && resumed.Retired == 1,
        "CopyIntent with an unchanged original should finish after full verification.");
    var rerun = new VerifiedFlatFolderMove(resumed, journal).Execute(op, true);
    Assert(rerun == FolderMoveOutcome.Recovered && resumed.Retired == 1, "Reopen must not retire an entry twice.");

    // Crash after publication but before durable CopyProved: keep BOTH copies.
    journal = new InMemoryJournal { RefuseCopyProof = true };
    first = new RecoveryBoundary(original, destination);
    Refuse(() => new VerifiedFlatFolderMove(first, journal).Execute(op, true));
    Assert(journal.State?.Phase == FolderMovePhase.CopyIntent && first.Published && first.Original,
        "Both copies expected after publication but before durable proof.");
    Refuse(() => new VerifiedFlatFolderMove(first, journal).Execute(op, true));
    Assert(first.Published && first.Original && first.Retired == 0,
        "Unproved destination on reopen must preserve both copies.");

    journal = new InMemoryJournal { State = new(1, op, FolderMovePhase.CopyIntent, original, null, 0, false) };
    var changed = original with { Entries = [original.Entries[0] with { Sha256 = new string('B', 64) }] };
    first = new RecoveryBoundary(changed, destination);
    Assert(new VerifiedFlatFolderMove(first, journal).Execute(op, true) == FolderMoveOutcome.ReviewRequired &&
        first.Original && !first.Published && first.Retired == 0,
        "Changed contents must not be copied or retired on reopen.");
    first = new RecoveryBoundary(original, destination) { Original = false };
    Refuse(() => new VerifiedFlatFolderMove(first, journal).Execute(op, true));
    Assert(!first.Published && first.Retired == 0, "Missing original must not produce a synthetic completion.");

    // The exact output must be checked AGAIN on reopen before source retirement.
    journal = new InMemoryJournal { State = new(1, op, FolderMovePhase.CopyProved, original, destination, 0, false) };
    first = new RecoveryBoundary(original, destination) { Published = true, LostProof = true };
    Refuse(() => new VerifiedFlatFolderMove(first, journal).Execute(op, true));
    Assert(first.Original && first.Retired == 0, "Destination verification failure must preserve original.");
    Console.WriteLine("PASS queued move recovery, idempotent complete, and both-copy preservation on interrupted publication.");
}

static void CheckNestedRoundTrip()
{
    string workspace = Directory.CreateTempSubdirectory("winval-nested-synthetic-").FullName;
    try
    {
        string source = Directory.CreateDirectory(Path.Combine(workspace, "original")).FullName;
        string one = Directory.CreateDirectory(Path.Combine(source, "first", "middle", "தமிழ்")).FullName;
        string two = Directory.CreateDirectory(Path.Combine(source, "second", "middle", "日本語")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "empty", "deeper"));
        File.WriteAllText(Path.Combine(one, "same.txt"), "Branch one");
        File.WriteAllText(Path.Combine(two, "same.txt"), "Branch two");
        for (int i = 0; i < 200; i++)
            File.WriteAllText(Path.Combine(i % 2 == 0 ? one : two, "文件-" + i + ".txt"), "sample bytes " + i);
        var contents = VaultManifest.Capture(source);
        string copy = Path.Combine(workspace, "copy");
        VerifiedFolderCopy.Copy(source, copy);
        if (contents.Length != 202 || !VaultManifest.Verify(source, contents) || !VaultManifest.Verify(copy, contents) ||
            !Directory.Exists(Path.Combine(copy, "empty", "deeper")) ||
            File.ReadAllText(Path.Combine(copy, "first", "middle", "தமிழ்", "same.txt")) != "Branch one" ||
            File.ReadAllText(Path.Combine(copy, "second", "middle", "日本語", "same.txt")) != "Branch two")
            throw new Exception("Unicode/recursive/202-file verification failed.");
        string exported = Path.Combine(workspace, "export");
        var receipt = UninstallTree.Export(copy, exported);
        if (receipt.Files.Length != 202 || receipt.Bytes != contents.Sum(f => f.Size) || !VaultManifest.Verify(exported, contents) ||
            !Directory.Exists(Path.Combine(exported, "empty", "deeper")))
            throw new Exception("Nested mirrored uninstall export verification failed.");

        string[] folders = Directory.GetDirectories(source, "*", SearchOption.AllDirectories);
        ulong next = 100;
        var nested = contents.Select(f => new MoveFileIdentity(f.RelativePath, next++, f.Size,
            f.ModifiedUtc.UtcDateTime.Ticks, f.Sha256.ToUpperInvariant())).Concat(folders.Select(d =>
            new MoveFileIdentity(Path.GetRelativePath(source, d).Replace(Path.DirectorySeparatorChar, '/'), next++,
                0, 1, VerifiedFlatFolderMove.DirectoryDigest, Directory: true)));
        var entries = VerifiedFlatFolderMove.OrderForRetirement(nested).ToArray();
        var originalTree = new MoveTree(1, 11, entries);
        var destinationTree = new MoveTree(2, 21, entries.Select(f => f with { FileId = f.FileId + 10_000 }).ToArray());
        VerifiedFlatFolderMove.VerifyCopy(originalTree, destinationTree);
        var bad = destinationTree with { Entries = destinationTree.Entries.Where(f => f.Name != "empty/deeper").ToArray() };
        try { VerifiedFlatFolderMove.VerifyCopy(originalTree, bad); throw new Exception("Missing empty folder was accepted."); }
        catch (IOException) { }
        if (!entries.Take(202).All(f => !f.Directory) || entries.Last().Name.Contains('/'))
            throw new Exception("File-first, child-first retirement order failed.");
        foreach (string illegal in new[] { @"C:\QA\a:b", @"C:\QA\NUL.txt", @"C:\QA\COM¹.txt", @"\\server\share", @"W:\a\..\b",
                     @"C:\QA\" + new string('a', 255) })
        {
            try { VerifiedFlatFolderMove.RequireLocalMovePath(illegal); throw new Exception("Unsafe path was accepted."); }
            catch (IOException) { }
        }
        VerifiedFlatFolderMove.RequireLocalMovePath(@"C:\QA\தமிழ்\文.txt");
        Console.WriteLine("PASS three levels, Unicode, 202 files, duplicate leaf names, empty folders, mirrored export, and unsafe path refusals.");
    }
    finally { Directory.Delete(workspace, recursive: true); }
}

static int NativeFixtures()
{
    // Explicitly opt in only inside the disposable Windows test guest with its own small VeraCrypt vault.
    const string drive = @"W:\";
    const string marker = @"W:\.WinVal-Disposable-Test-Only";
    if (!OperatingSystem.IsWindows() || !File.Exists(marker) || File.ReadAllText(marker).Trim() != "WINVAL DISPOSABLE TEST VOLUME")
        throw new IOException("This opt-in test needs the marked disposable Windows VeraCrypt volume at W:.");
    using var lease = new MountedRootLease(() => new VaultObservation(VaultStatus.Unlocked, 'W'));
    var info = new DriveInfo(drive);
    if (info.TotalSize > 256L * 1024 * 1024 || info.AvailableFreeSpace < 8L * 1024 * 1024)
        throw new IOException("Use a disposable W: vault of at most 256 MiB with at least 8 MiB free.");

    string workspace = Directory.CreateTempSubdirectory("wv-native-").FullName;
    string sameVolume = Path.Combine(drive, "WVSameVolume-" + Guid.NewGuid().ToString("N")[..8]);
    var inVault = new List<string>();
    void ExpectRefusal(string name, Func<string> prepare, Func<string, IDisposable?>? hold = null)
    {
        string source = prepare();
        var before = VaultManifest.Capture(source);
        string final = Path.Combine(drive, Path.GetFileName(source));
        var op = Guid.NewGuid();
        using (var barrier = hold?.Invoke(source))
        {
            try
            {
                using var boundary = new WindowsFlatMoveBoundary(lease, source, operation: op);
                _ = boundary.ReadExclusiveOrdinaryFlatSource();
                throw new Exception(name + " was unexpectedly accepted.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        }
        if (!VaultManifest.Verify(source, before) ||
            (!string.Equals(source, final, StringComparison.OrdinalIgnoreCase) && Directory.Exists(final)))
            throw new Exception(name + " did not leave the original tree intact.");
        Console.WriteLine("PASS actual W: " + name + " refusal kept count, byte total, and SHA-256.");
    }
    string Seed(string name)
    {
        string source = Directory.CreateDirectory(Path.Combine(workspace, name + "-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        File.WriteAllText(Path.Combine(source, "seed.txt"), "Native dummy file");
        return source;
    }
    try
    {
        string journalRoot = Directory.CreateDirectory(Path.Combine(drive, "WinVal-Move-Journal")).FullName;
        string shellEmpty = Directory.CreateDirectory(Path.Combine(journalRoot, Guid.NewGuid().ToString("N"))).FullName;
        string shellWriter = Directory.CreateDirectory(Path.Combine(journalRoot, Guid.NewGuid().ToString("N"))).FullName;
        string shellActive = Directory.CreateDirectory(Path.Combine(journalRoot, Guid.NewGuid().ToString("N"))).FullName;
        string shellStage = Directory.CreateDirectory(Path.Combine(journalRoot, Guid.NewGuid().ToString("N"))).FullName;
        string tomb = Directory.CreateDirectory(Path.Combine(journalRoot, "resolved-" + Guid.NewGuid().ToString("N"))).FullName;
        inVault.AddRange([shellEmpty, shellWriter, shellActive, shellStage, tomb]);
        File.WriteAllBytes(Path.Combine(shellWriter, "writer.lock"), []);
        Directory.CreateDirectory(Path.Combine(shellStage, "copy-stage"));
        File.WriteAllText(Path.Combine(tomb, "movejournal.json"), "Discardable terminal test-marker only");
        using (var active = new FileStream(Path.Combine(shellActive, "writer.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            var open = EncryptedFlatMoveJournal.FindOperationDirectories(lease);
            if (Directory.Exists(shellEmpty) || Directory.Exists(shellWriter) || Directory.Exists(tomb) ||
                !open.Contains(shellActive) || !open.Contains(shellStage))
                throw new Exception("Native pre-state cleanup lost a live writer or unknown staged data.");
        }
        if (EncryptedFlatMoveJournal.FindOperationDirectories(lease).Contains(shellActive) || Directory.Exists(shellActive))
            throw new Exception("An abandoned exact writer-only shell was not retired after the writer closed.");
        Directory.Delete(shellStage, recursive: true); // Only the deliberately created test artifact.
        Console.WriteLine("PASS actual W: isolated empty/writer-only shell, stale terminal receipt, live writer, and stage cases.");

        ExpectRefusal("held open", () => Seed("Held"), source =>
            new FileStream(Path.Combine(source, "seed.txt"), FileMode.Open, FileAccess.Read, FileShare.None));
        ExpectRefusal("absolute path over 260 characters", () =>
        {
            string source = Seed("Long");
            string nested = Directory.CreateDirectory(Path.Combine(source, new string('a', 115), new string('b', 115))).FullName;
            File.WriteAllText(Path.Combine(nested, "seed.txt"), "Native over-length dummy file");
            if (Path.Combine(nested, "seed.txt").Length < 260) throw new Exception("Test path was too short.");
            return source;
        });
        ExpectRefusal("container too small", () =>
        {
            string source = Seed("Capacity");
            using var data = File.Create(Path.Combine(source, "capacity.bin"));
            data.SetLength(info.AvailableFreeSpace + 1);
            return source;
        });
        ExpectRefusal("same volume", () =>
        {
            Directory.CreateDirectory(sameVolume);
            inVault.Add(sameVolume);
            File.WriteAllText(Path.Combine(sameVolume, "seed.txt"), "Native same-volume dummy file");
            return sameVolume;
        });
        string actual = Seed("Recursive");
        var p1 = Directory.CreateDirectory(Path.Combine(actual, "first", "middle", "தமிழ்")).FullName;
        var p2 = Directory.CreateDirectory(Path.Combine(actual, "second", "middle", "日本語")).FullName;
        Directory.CreateDirectory(Path.Combine(actual, "empty", "deeper"));
        File.WriteAllText(Path.Combine(p1, "same.txt"), "one");
        File.WriteAllText(Path.Combine(p2, "same.txt"), "two");
        for (int i = 0; i < 200; i++) File.WriteAllText(Path.Combine(i % 2 == 0 ? p1 : p2, "文件-" + i + ".txt"), "sample " + i);
        var expected = VaultManifest.Capture(actual);
        var operation = Guid.NewGuid();
        string published = Path.Combine(drive, Path.GetFileName(actual));
        var unrelatedStage = Path.Combine(drive, ".prifol-copy-not-this-test-" + operation.ToString("N"));
        UninstallTree.CreateNewDirectory(unrelatedStage);
        inVault.Add(unrelatedStage);
        File.WriteAllText(Path.Combine(unrelatedStage, "keep.txt"), "Unrelated native dummy stage");
        {
            using var journal = new EncryptedFlatMoveJournal(lease, actual, operation, existing: false);
            using var boundary = new WindowsFlatMoveBoundary(lease, actual, journal.BeginStaging, operation);
            // Deliberately stop with a durable CopyIntent and an exact partial stage, as after a process kill.
            var initial = boundary.ReadExclusiveOrdinaryFlatSource();
            journal.Flush(new(1, operation, FolderMovePhase.CopyIntent, initial, null, 0, false));
            string stage = journal.BeginStaging();
            string nested = Directory.CreateDirectory(Path.Combine(stage, "data", "first", "middle", "தமிழ்")).FullName;
            File.WriteAllText(Path.Combine(nested, "same.txt"), "partial");
        }
        {
            using var journal = new EncryptedFlatMoveJournal(lease, actual, operation, existing: true);
            using var boundary = new WindowsFlatMoveBoundary(lease, actual, journal.BeginStaging, operation);
            string stagedFile = Path.Combine(drive, "WinVal-Move-Journal", operation.ToString("N"), "copy-stage",
                "data", "first", "middle", "தமிழ்", "same.txt");
            void MustPreservePartial(string label)
            {
                try
                {
                    journal.ClearInterruptedStaging(boundary);
                    throw new Exception(label + " unexpectedly allowed cleanup.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    if (File.ReadAllText(stagedFile) != "partial")
                        throw new Exception(label + " did not retain the partial bytes.", ex);
                }
            }
            string altered = Path.Combine(p1, "same.txt");
            var oldTime = File.GetLastWriteTimeUtc(altered);
            File.WriteAllText(altered, "changed");
            MustPreservePartial("Changed original");
            if (File.ReadAllText(altered) != "changed") throw new Exception("Cleanup touched the changed original.");
            File.WriteAllText(altered, "one");
            File.SetLastWriteTimeUtc(altered, oldTime);
            string movedAside = actual + "-missing";
            Directory.Move(actual, movedAside);
            try { MustPreservePartial("Missing original"); }
            finally { Directory.Move(movedAside, actual); }
            Directory.CreateDirectory(published);
            try { MustPreservePartial("Already published destination"); }
            finally { Directory.Delete(published); } // An empty, test-only collision.
            journal.ClearInterruptedStaging(boundary);
            if (!VaultManifest.Verify(actual, expected) ||
                File.ReadAllText(Path.Combine(unrelatedStage, "keep.txt")) != "Unrelated native dummy stage")
                throw new Exception("Cleanup touched the source or an unrelated stage.");
            if (new VerifiedFlatFolderMove(boundary, journal).Execute(operation, true) != FolderMoveOutcome.Recovered)
                throw new Exception("The native nested move did not complete after recovery.");
            journal.ClearResolved();
        }
        inVault.Add(published);
        if (Directory.Exists(actual) || !VaultManifest.Verify(published, expected) ||
            !Directory.Exists(Path.Combine(published, "empty", "deeper")) ||
            EncryptedFlatMoveJournal.FindOperationDirectories(lease).Any(p => Path.GetFileName(p) == operation.ToString("N")))
            throw new Exception("Native nested recovery, hash, empty folder, or journal cleanup failed.");
        Console.WriteLine("PASS actual W: isolated failure cases plus nested move after reopening an interrupted operation.");
        return 0;
    }
    finally
    {
        // Delete only paths this test created, on explicitly marked disposable media.
        foreach (string path in inVault) if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
    }
}

sealed class InMemoryJournal : IFlatMoveJournal
{
    public FolderMoveState? State { get; set; }
    public bool RefuseCopyProof { get; init; }
    public FolderMoveState? Read() => State;
    public void Flush(FolderMoveState evidence)
    {
        if (RefuseCopyProof && evidence.Phase == FolderMovePhase.CopyProved) throw new IOException("Synthetic interruption");
        State = evidence;
    }
}

sealed class RecoveryBoundary(MoveTree original, MoveTree destination) : IFlatMoveBoundary
{
    public bool Original = true, Published, RefuseCopy, LostProof;
    private bool _quarantine;
    public int Retired;
    public MoveTree ReadExclusiveOrdinaryFlatSource() =>
        Original && !Published ? original : throw new IOException("Synthetic refused preflight");
    public MoveTree CopyAndHoldDestination(MoveTree proof)
    {
        if (RefuseCopy) throw new IOException("Synthetic interruption");
        Published = true;
        return destination;
    }
    public void HoldAndRecheckDestination(MoveTree proof)
    {
        if (!Published || LostProof) throw new IOException("Synthetic failed destination verification");
    }
    public MoveWitness ReconcileSource(MoveTree tree, Guid operation) => Original
        ? new(TreeLocation.Original, 0) : new(_quarantine ? TreeLocation.Quarantine : TreeLocation.Absent, Retired);
    public void RenameToQuarantine(MoveTree tree, Guid operation) { Original = false; _quarantine = true; }
    public void HoldVerifiedQuarantine(MoveTree tree, Guid operation, int missingPrefix) { }
    public void RetireExactHeldEntry(MoveTree tree, int index) { Retired++; }
    public void RetireEmptyHeldDirectory(MoveTree tree) { _quarantine = false; }
    public void Dispose() { }
}
