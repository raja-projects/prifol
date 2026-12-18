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
    CheckPartialRollback();
    CheckRealOrchestrationBothRefusals();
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

static void CheckPartialRollback()
{
    var op = Guid.NewGuid();
    var original = new MoveTree(1, 10, [new("a.txt", 11, 3, 1000, new string('A', 64)),
        new("b.txt", 12, 5, 2000, new string('B', 64))]);
    var vault = new MoveTree(2, 20, original.Entries.Select(f => f with { FileId = f.FileId + 10 }).ToArray());
    var pending = new FolderMoveState(1, op, FolderMovePhase.Retiring, original, vault, 1, false);
    void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
    void Refuse(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new Exception("Expected rollback to stop safely.");
    }

    var journal = new InMemoryJournal { State = pending };
    var io = new RollbackBoundary(original) { FailReconstruct = true };
    Refuse(() => VerifiedMoveRollback.Execute(io, journal));
    Assert(journal.State?.Phase == FolderMovePhase.RollbackIntent && journal.State.Rollback?.Stages.Length == 1 &&
        !io.OriginalPublished && io.RetainedQuarantine && io.RetainedVault, "An interrupted rebuild did not preserve both inputs.");
    io.FailReconstruct = false;
    io.FailAfterPublish = true;
    Refuse(() => VerifiedMoveRollback.Execute(io, journal));
    Assert(journal.State?.Phase == FolderMovePhase.RollbackProved && journal.State.Rollback?.Stages.Length == 2 &&
        io.OriginalPublished && io.PublishCount == 1,
        "The work root was not bound durably or the first publication failed.");
    Assert(VerifiedMoveRollback.Execute(io, journal) && journal.State?.Phase == FolderMovePhase.RolledBack &&
        io.PublishCount == 1 && io.RetainedQuarantine && io.RetainedVault,
        "A retry after atomic publication did not verify the original idempotently.");
    Assert(VerifiedMoveRollback.Execute(io, journal) && io.PublishCount == 1 && io.OriginalVerifications >= 3,
        "A terminal rollback was not independently reverified before retirement.");

    journal = new InMemoryJournal { State = pending };
    io = new RollbackBoundary(original) { FailReconstruct = true };
    Refuse(() => VerifiedMoveRollback.Execute(io, journal));
    Assert(journal.State?.Phase == FolderMovePhase.RollbackIntent && !io.OriginalPublished &&
        io.RetainedQuarantine && io.RetainedVault,
        "An unavailable required missing file did not leave the inputs protected.");

    journal = new InMemoryJournal { State = pending };
    io = new RollbackBoundary(original) { BlockPublish = true };
    Refuse(() => VerifiedMoveRollback.Execute(io, journal));
    Assert(journal.State?.Phase == FolderMovePhase.RollbackProved && !io.OriginalPublished &&
        io.RetainedQuarantine && io.RetainedVault,
        "An occupied original name must not be overwritten.");
    Console.WriteLine("PASS whole rollback after partial retirement, interrupted reconstruction, publish retry, verified terminal and protected refusals.");
}

static void CheckRealOrchestrationBothRefusals()
{
    foreach (bool useException in new[] { false, true })
    {
        string temp = Directory.CreateTempSubdirectory("wv-orchestration-").FullName;
        string source = Directory.CreateDirectory(Path.Combine(temp, "original")).FullName;
        string quarantined = Path.Combine(temp, "recovery");
        string vault = Directory.CreateDirectory(Path.Combine(temp, "operation-vault-copy")).FullName;
        string receipt = Path.Combine(temp, "journal");
        File.WriteAllText(Path.Combine(source, "a.txt"), "typed immutable bytes");
        File.WriteAllText(Path.Combine(vault, "a.txt"), "typed immutable bytes");
        File.WriteAllText(receipt, "typed receipt");
        var op = Guid.NewGuid();
        var original = new MoveTree(1, 10, [new("a.txt", 11, 21, 1000, new string('A', 64))]);
        var dest = new MoveTree(2, 20, [original.Entries[0] with { FileId = 21 }]);
        var journal = new InMemoryJournal
        {
            State = new(1, op, FolderMovePhase.CopyProved, original, dest, 0, false)
        };
        using var boundary = new UiRouteFixtureBoundary(source, quarantined, useException);
        try
        {
            var result = MoveRunOrchestrator.Run(boundary, boundary, journal, op, existing: true,
                () => throw new Exception("Not an interrupted copy"),
                () => throw new Exception("Forward move should not complete"),
                () => throw new Exception("Confirmed rollback should not use refusal-only cleanup"),
                () =>
                {
                    if (journal.Read()?.Phase != FolderMovePhase.RolledBack ||
                        File.ReadAllText(Path.Combine(source, "a.txt")) != File.ReadAllText(Path.Combine(vault, "a.txt")))
                        throw new Exception("Cleanup ran before real orchestration proved the restored fixture.");
                    File.Delete(Path.Combine(vault, "a.txt"));
                    Directory.Delete(vault);
                    File.Delete(receipt);
                    journal.State = null;
                    return true;
                });
            if (result != FolderMoveOutcome.RolledBackClean || journal.Read() is not null || File.Exists(receipt) ||
                Directory.Exists(vault) || Directory.Exists(quarantined) ||
                File.ReadAllText(Path.Combine(source, "a.txt")) != "typed immutable bytes")
                throw new Exception("ConfirmedRetired=0 did not restore and clean both receipt and staged copy.");
        }
        finally { Directory.Delete(temp, recursive: true); }
    }
    Console.WriteLine("PASS MainForm's shared non-exception and catch orchestration after rename: exact source restored, verified duplicate and journal retired.");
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
        File.WriteAllText(Path.Combine(shellWriter, "journal-" + Guid.NewGuid().ToString("N") + ".tmp"),
            "Interrupted, uncommitted journal fixture");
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
        string rollbackSource = Seed("Rollback");
        File.WriteAllText(Path.Combine(rollbackSource, "b.txt"), "Second original file");
        var rollbackExpected = VaultManifest.Capture(rollbackSource);
        var rollbackOp = Guid.NewGuid();
        string rollbackVault = Path.Combine(drive, Path.GetFileName(rollbackSource));
        string quarantine = Path.Combine(workspace, "WinVal-Recovery-" + rollbackOp.ToString("N"));
        inVault.Add(rollbackVault);
        {
            using var journal = new EncryptedFlatMoveJournal(lease, rollbackSource, rollbackOp, existing: false);
            using var boundary = new WindowsFlatMoveBoundary(lease, rollbackSource, journal.BeginStaging, rollbackOp);
            var original = boundary.ReadExclusiveOrdinaryFlatSource();
            var progress = new FolderMoveState(1, rollbackOp, FolderMovePhase.CopyIntent, original, null, 0, false);
            journal.Flush(progress);
            var vaultProof = boundary.CopyAndHoldDestination(original);
            progress = progress with { Phase = FolderMovePhase.CopyProved, Destination = vaultProof };
            journal.Flush(progress);
            journal.Flush(progress with { Phase = FolderMovePhase.RenameIntent });
            boundary.HoldAndRecheckDestination(vaultProof);
            boundary.RenameToQuarantine(original, rollbackOp);
            journal.Flush(progress with { Phase = FolderMovePhase.Quarantined });
            boundary.HoldVerifiedQuarantine(original, rollbackOp, 0);
            journal.Flush(progress with { Phase = FolderMovePhase.Retiring, PendingEntry = true });
            boundary.HoldAndRecheckDestination(vaultProof);
            boundary.RetireExactHeldEntry(original, 0);
        }
        if (Directory.Exists(rollbackSource) || File.Exists(Path.Combine(quarantine, "b.txt")) ||
            File.ReadAllText(Path.Combine(quarantine, "seed.txt")) != "Native dummy file")
            throw new Exception("Fixture did not reach one exact retired file.");
        // The changed second file is still intact in quarantine. Only b.txt needs to come from the vault.
        File.WriteAllText(Path.Combine(rollbackVault, "seed.txt"), "Changed but not needed for recovery");
        {
            using var journal = new EncryptedFlatMoveJournal(lease, rollbackSource, rollbackOp, existing: true);
            using var boundary = new WindowsFlatMoveBoundary(lease, rollbackSource, journal.BeginStaging, rollbackOp);
            try
            {
                VerifiedMoveRollback.Execute(boundary, new FailTerminalJournal(journal));
                throw new Exception("The expected publication/receipt cut was not simulated.");
            }
            catch (IOException ex) when (ex.Message == "Simulated stop after the rollback was published.") { }
            if (journal.Read()?.Phase != FolderMovePhase.RollbackProved || !VaultManifest.Verify(rollbackSource, rollbackExpected))
                throw new Exception("A post-publish cut lost exact original data or durable evidence.");
        }
        {
            using var journal = new EncryptedFlatMoveJournal(lease, rollbackSource, rollbackOp, existing: true);
            using var boundary = new WindowsFlatMoveBoundary(lease, rollbackSource, journal.BeginStaging, rollbackOp);
            if (!VerifiedMoveRollback.Execute(boundary, journal))
                throw new Exception("The published rollback did not resume idempotently.");
            var terminal = journal.Read() ?? throw new Exception("The rollback did not leave a terminal receipt.");
            if (boundary.CompleteVerifiedRollback(journal))
                throw new Exception("A disputed partial-retirement vault copy must be kept for review.");
        }
        if (!VaultManifest.Verify(rollbackSource, rollbackExpected) || !Directory.Exists(quarantine) ||
            File.ReadAllText(Path.Combine(rollbackVault, "seed.txt")) != "Changed but not needed for recovery" ||
            EncryptedFlatMoveJournal.FindOperationDirectories(lease).Any(p => Path.GetFileName(p) == rollbackOp.ToString("N")))
            throw new Exception("The full native rollback did not verify, protect both inputs, and retire its journal.");
        Console.WriteLine("PASS actual W: exact whole rollback after partial retirement and crash after publication, then verified journal retirement.");
        foreach (bool useException in new[] { false, true })
        {
            string originalPath = Seed(useException ? "CatchRollback" : "ReviewRollback");
            var before = VaultManifest.Capture(originalPath);
            var op = Guid.NewGuid();
            string vaultPath = Path.Combine(drive, Path.GetFileName(originalPath));
            inVault.Add(vaultPath);
            using (var journal = new EncryptedFlatMoveJournal(lease, originalPath, op, existing: false))
            using (var boundary = new WindowsFlatMoveBoundary(lease, originalPath, journal.BeginStaging, op))
            using (var fault = new RefuseAfterRenameBoundary(boundary, useException))
            {
                var result = MoveRunOrchestrator.Run(fault, boundary, journal, op, existing: false,
                    () => journal.ClearInterruptedStaging(boundary), journal.ClearResolved,
                    () => throw new Exception("A confirmed rollback must not use refusal-only cleanup."),
                    () => boundary.CompleteVerifiedRollback(journal));
                if (result != FolderMoveOutcome.RolledBackClean)
                    throw new Exception("The native MainForm orchestration did not verify an empty-vault rollback.");
            }
            if (!VaultManifest.Verify(originalPath, before) || Directory.Exists(vaultPath) ||
                EncryptedFlatMoveJournal.FindOperationDirectories(lease).Any(p => Path.GetFileName(p) == op.ToString("N")))
                throw new Exception("Native shared orchestration did not restore the original and clear exact staged copy and journal.");
        }
        Console.WriteLine("PASS actual W: both real MainForm orchestration routes restore before retirement and clear their exact redundant vault copies.");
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

sealed class UiRouteFixtureBoundary(string source, string quarantined, bool throws) : IFlatMoveBoundary, IVerifiedMoveRollbackBoundary
{
    private bool _renamed;
    public MoveTree ReadExclusiveOrdinaryFlatSource() => throw new NotSupportedException();
    public MoveTree CopyAndHoldDestination(MoveTree original) => throw new NotSupportedException();
    public void HoldAndRecheckDestination(MoveTree destination) { }
    public MoveWitness ReconcileSource(MoveTree original, Guid operation)
    {
        if (!_renamed) return new(TreeLocation.Original, 0);
        if (throws) throw new IOException("Synthetic requested failure after source rename.");
        return new(TreeLocation.Ambiguous, -1);
    }
    public void RenameToQuarantine(MoveTree original, Guid operation)
    {
        Directory.Move(source, quarantined);
        _renamed = true;
    }
    public bool TryRestoreUnretired(MoveTree original, Guid operation)
    {
        if (!_renamed || Directory.Exists(source) ||
            File.ReadAllText(Path.Combine(quarantined, "a.txt")) != "typed immutable bytes") return false;
        Directory.Move(quarantined, source);
        return true;
    }
    public void VerifyOriginalAfterRollback(FolderMoveState state)
    {
        if (Directory.Exists(quarantined) || File.ReadAllText(Path.Combine(source, "a.txt")) != "typed immutable bytes")
            throw new IOException("Synthetic original proof failed.");
    }
    public void HoldVerifiedQuarantine(MoveTree tree, Guid operation, int missingPrefix) => throw new NotSupportedException();
    public void RetireExactHeldEntry(MoveTree tree, int index) => throw new NotSupportedException();
    public void RetireEmptyHeldDirectory(MoveTree tree) => throw new NotSupportedException();
    public int ObserveRollbackPrefix(FolderMoveState state) => -1;
    public RollbackStageIdentity ReserveRollbackStage(MoveTree original) => throw new NotSupportedException();
    public MoveTree? InspectCompleteRollbackStage(MoveTree original, RollbackStageIdentity stage) => throw new NotSupportedException();
    public MoveTree ReconstructRollbackStage(FolderMoveState state, RollbackStageIdentity stage) => throw new NotSupportedException();
    public void PublishVerifiedRollback(FolderMoveState state) => throw new NotSupportedException();
    public void Dispose() { }
}

sealed class RefuseAfterRenameBoundary(IFlatMoveBoundary native, bool throws) : IFlatMoveBoundary
{
    private bool _renamed;
    public MoveTree ReadExclusiveOrdinaryFlatSource() => native.ReadExclusiveOrdinaryFlatSource();
    public MoveTree CopyAndHoldDestination(MoveTree original) => native.CopyAndHoldDestination(original);
    public void HoldAndRecheckDestination(MoveTree destination) => native.HoldAndRecheckDestination(destination);
    public MoveWitness ReconcileSource(MoveTree original, Guid operation)
    {
        if (!_renamed) return native.ReconcileSource(original, operation);
        if (throws) throw new IOException("Requested native test refusal in the catch route after rename.");
        return new(TreeLocation.Ambiguous, -1);
    }
    public void RenameToQuarantine(MoveTree original, Guid operation)
    {
        native.RenameToQuarantine(original, operation);
        _renamed = true;
    }
    public void HoldVerifiedQuarantine(MoveTree t, Guid o, int n) => native.HoldVerifiedQuarantine(t, o, n);
    public void RetireExactHeldEntry(MoveTree t, int i) => native.RetireExactHeldEntry(t, i);
    public void RetireEmptyHeldDirectory(MoveTree t) => native.RetireEmptyHeldDirectory(t);
    public void Dispose() { }
}

sealed class RollbackBoundary(MoveTree original) : IVerifiedMoveRollbackBoundary
{
    public bool FailReconstruct, FailAfterPublish, BlockPublish, OriginalPublished;
    public bool RetainedQuarantine = true, RetainedVault = true;
    public int PublishCount, OriginalVerifications;
    private ulong _next = 1000;
    private MoveTree? _ready;
    public bool TryRestoreUnretired(MoveTree tree, Guid operation) => false;
    public int ObserveRollbackPrefix(FolderMoveState state) => 1;
    public RollbackStageIdentity ReserveRollbackStage(MoveTree tree) =>
        new("WinVal-RB-" + Guid.NewGuid().ToString("N"), original.VolumeSerial, _next++);
    public MoveTree? InspectCompleteRollbackStage(MoveTree tree, RollbackStageIdentity stage) => _ready;
    public MoveTree ReconstructRollbackStage(FolderMoveState state, RollbackStageIdentity stage)
    {
        if (FailReconstruct) throw new IOException("Synthetic unavailable retired file.");
        return _ready = new MoveTree(original.VolumeSerial, stage.FolderId,
            original.Entries.Select(f => f with { FileId = f.FileId + 100 }).ToArray());
    }
    public void PublishVerifiedRollback(FolderMoveState state)
    {
        if (BlockPublish) throw new IOException("Synthetic occupied original.");
        if (!OriginalPublished)
        {
            OriginalPublished = true;
            PublishCount++;
        }
        if (FailAfterPublish)
        {
            FailAfterPublish = false;
            throw new IOException("Synthetic stop after publish.");
        }
    }
    public void VerifyOriginalAfterRollback(FolderMoveState state)
    {
        if (!OriginalPublished || _ready is null) throw new IOException("No synthetic verified original.");
        VerifiedFlatFolderMove.VerifyRestoredTree(original, _ready);
        OriginalVerifications++;
    }
}

sealed class FailTerminalJournal(IFlatMoveJournal durable) : IFlatMoveJournal
{
    public FolderMoveState? Read() => durable.Read();
    public void Flush(FolderMoveState state)
    {
        if (state.Phase == FolderMovePhase.RolledBack) throw new IOException("Simulated stop after the rollback was published.");
        durable.Flush(state);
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
