using System.Diagnostics;
using System.Runtime.InteropServices;
using WinVal.Shared;
using WinVal.VaultOnly;

// Full packaged Windows test: install as administrator, create and mount a vault, add a folder,
// lock/unlock, uninstall from Settings, and verify the export and container choice. Then run this
// supplementary opt-in native fixture on a snapshotted guest with its own marked disposable W:.
if (args is ["--native-windows-vault-fixture"]) return NativeFixtures();
if (args is ["--native-kill-after-rollback-publish", var fixtureSource, var fixtureOperation, var fixtureNonce])
    return NativeRollbackCrashChild(fixtureSource, fixtureOperation, fixtureNonce);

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

    CheckSharingRefusals();
    CheckRecovery();
    CheckNestedRoundTrip();
    CheckPartialRollback();
    CheckRealOrchestrationBothRefusals();
    CheckCopyProvedRollback();
    CheckChangedCopyIntentArchive();
    CheckInstallerHandoffContracts();
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

static void CheckSharingRefusals()
{
    foreach (int code in new[] { 32, 33, 5, 0 })
    foreach (bool persistent in code is 32 or 33 ? new[] { false, true } : new[] { true })
    {
        string work = Directory.CreateTempSubdirectory("winval-sharing-").FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(work, "Original")).FullName;
            string dir = Directory.CreateDirectory(Path.Combine(source, "nested")).FullName;
            string file = Path.Combine(dir, "notes.txt");
            File.WriteAllText(file, "original fixture");
            var bytes = File.ReadAllBytes(file);
            var modified = File.GetLastWriteTimeUtc(file);
            string relative = "nested/notes.txt";
            var fileEntry = new MoveFileIdentity(relative, 12, bytes.Length, modified.Ticks,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
            var nested = new MoveFileIdentity("nested", 13, 0, 1, VerifiedFlatFolderMove.DirectoryDigest, true);
            var original = new MoveTree(1, 11, [fileEntry, nested]);
            var dest = new MoveTree(2, 21, [fileEntry with { FileId = 22 }, nested with { FileId = 23 }]);
            string vaultRoot = Directory.CreateDirectory(Path.Combine(work, "Vault")).FullName;
            Guid operation = Guid.NewGuid();
            var journal = new SharingFixtureJournal(vaultRoot, operation);
            int attempts = 0, waits = 0;
            bool held = false;
            using var fake = new RecoveryBoundary(original, dest)
            {
                SourceRead = () => MoveSharingRetry.Run(() =>
                {
                    if (held) throw new Exception("The previous attempt left a handle open.");
                    held = true;
                    try
                    {
                        attempts++;
                        using var otherEntry = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
                        if (attempts == 1 || persistent)
                        {
                            Exception injected = code == 0 ? new IOException("Verification mismatch.") :
                                new System.ComponentModel.Win32Exception(code);
                            throw CopyGateException.Move(CopyStage.MoveAcquire, relative, injected);
                        }
                        return original;
                    }
                    finally { held = false; }
                }, delay =>
                {
                    if (held || delay != TimeSpan.FromMilliseconds(500)) throw new Exception("Invalid retry pacing or handle lifetime.");
                    using var released = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    waits++;
                })
            };
            using var rollback = new UiRouteFixtureBoundary(source, Path.Combine(work, "NoQuarantine"), false);
            int cleanup = 0;
            FolderMoveOutcome? result = null;
            CopyGateException? refusal = null;
            try
            {
                result = MoveRunOrchestrator.Run(fake, rollback, journal, operation, existing: false,
                    () => throw new Exception("No interrupted copy was expected."),
                    () =>
                    {
                        if (!fake.Published || fake.Original || fake.Retired != 2 ||
                            journal.Read()?.Phase != FolderMovePhase.Complete)
                            throw new Exception("The move did not complete with verified retirement.");
                        Directory.Move(source, Path.Combine(vaultRoot, "Original"));
                        journal.Clear();
                    },
                    () => MoveRunOrchestrator.ClearUnpublishedRefusal(journal,
                        () => throw new Exception("An acquisition refusal should not have staged a payload."),
                        () => fake.Published || File.Exists(Path.Combine(work, "NoQuarantine")),
                        () => { cleanup++; journal.Clear(); }),
                    () => throw new Exception("The source was never quarantined for this refusal."),
                    () => throw new Exception("No changed-source archive was expected."));
            }
            catch (CopyGateException error) { refusal = error; }

            int expected = code is 32 or 33 ? persistent ? 5 : 2 : 1;
            if (attempts != expected || waits != expected - 1 || held || journal.Read() is not null ||
                Directory.Exists(journal.Root) || Directory.Exists(journal.OperationPath) || Directory.Exists(journal.TombstonePath) ||
                Directory.EnumerateFileSystemEntries(vaultRoot, ".prifol-copy-*", SearchOption.AllDirectories).Any() ||
                Directory.EnumerateFileSystemEntries(vaultRoot, "copy-stage", SearchOption.AllDirectories).Any())
                throw new Exception("The attempt bound, disposal, or journal/staging cleanup was wrong.");
            if (persistent)
            {
                if (result is not null || refusal?.Stage != CopyStage.MoveSourceRead ||
                    refusal.RelativePath != relative || refusal.NativeCode != (code == 0 ? (int?)null : code) ||
                    cleanup != 1 || !fake.Original || fake.Published || fake.Retired != 0 ||
                    Directory.EnumerateFileSystemEntries(vaultRoot).Any() ||
                    !File.ReadAllBytes(file).SequenceEqual(bytes) || File.GetLastWriteTimeUtc(file) != modified)
                    throw new Exception("An acquisition refusal did not preserve the exact original or report its cause.");
            }
            else if (result != FolderMoveOutcome.Moved || refusal is not null || cleanup != 0 ||
                Directory.Exists(source) || !File.ReadAllBytes(Path.Combine(vaultRoot, "Original", "nested", "notes.txt")).SequenceEqual(bytes))
                throw new Exception("A released sharing conflict did not complete the move.");
        }
        finally { Directory.Delete(work, recursive: true); }
    }
    Console.WriteLine("PASS transient/persistent Win32 32/33 acquire, immediate non-sharing refusal, released handles and clean refused move.");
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
    using var initial = new RollbackBoundary(original) { FailReconstruct = true };
    var io = initial;
    Refuse(() => VerifiedMoveRollback.Execute(io, journal));
    Assert(journal.State?.Phase == FolderMovePhase.RollbackIntent && journal.State.Rollback?.Stages.Length == 1 &&
        !io.OriginalPublished && io.RetainedQuarantine && io.RetainedVault, "An interrupted rebuild did not preserve both inputs.");
    io.FailReconstruct = false;
    io.FailAfterPublish = true;
    Refuse(() => VerifiedMoveRollback.Execute(io, journal));
    Assert(journal.State?.Phase == FolderMovePhase.RollbackProved && journal.State.Rollback?.Stages.Length == 2 &&
        io.OriginalPublished && io.PublishCount == 1 && io.PhysicalStageCount == 1,
        "The work root was not bound durably or the first publication failed.");
    Assert(VerifiedMoveRollback.Execute(io, journal) && journal.State?.Phase == FolderMovePhase.RolledBack &&
        io.PublishCount == 1 && io.RetainedQuarantine && io.RetainedVault,
        "A retry after atomic publication did not verify the original idempotently.");
    Assert(VerifiedMoveRollback.Execute(io, journal) && io.PublishCount == 1 && io.OriginalVerifications >= 3,
        "A terminal rollback was not independently reverified before retirement.");

    journal = new InMemoryJournal { State = pending };
    using var unavailable = new RollbackBoundary(original) { FailReconstruct = true };
    io = unavailable;
    Refuse(() => VerifiedMoveRollback.Execute(io, journal));
    Assert(journal.State?.Phase == FolderMovePhase.RollbackIntent && !io.OriginalPublished &&
        io.RetainedQuarantine && io.RetainedVault,
        "An unavailable required missing file did not leave the inputs protected.");

    journal = new InMemoryJournal { State = pending };
    using var occupied = new RollbackBoundary(original) { BlockPublish = true };
    io = occupied;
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
                }, () => throw new Exception("No uncommitted source change was expected."));
            if (result != FolderMoveOutcome.RolledBackClean || journal.Read() is not null || File.Exists(receipt) ||
                Directory.Exists(vault) || Directory.Exists(quarantined) ||
                File.ReadAllText(Path.Combine(source, "a.txt")) != "typed immutable bytes")
                throw new Exception("ConfirmedRetired=0 did not restore and clean both receipt and staged copy.");
        }
        finally { Directory.Delete(temp, recursive: true); }
    }
    Console.WriteLine("PASS MainForm's shared non-exception and catch orchestration after rename: exact source restored, verified duplicate and journal retired.");
}

static void CheckCopyProvedRollback()
{
    string work = Directory.CreateTempSubdirectory("winval-copy-proved-").FullName;
    try
    {
        string source = Directory.CreateDirectory(Path.Combine(work, "Original")).FullName;
        string vault = Directory.CreateDirectory(Path.Combine(work, "Vault")).FullName;
        string duplicate = Directory.CreateDirectory(Path.Combine(vault, "Original")).FullName;
        string originalFile = Path.Combine(source, "verified.bin");
        string duplicateFile = Path.Combine(duplicate, "verified.bin");
        byte[] expected = [0, 1, 127, 128, 255, 0];
        File.WriteAllBytes(originalFile, expected);
        var manifest = VaultManifest.Capture(source);
        File.Copy(originalFile, duplicateFile);
        File.SetLastWriteTimeUtc(duplicateFile, File.GetLastWriteTimeUtc(originalFile));
        var entry = new MoveFileIdentity("verified.bin", 12, expected.Length, File.GetLastWriteTimeUtc(originalFile).Ticks,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected)));
        var original = new MoveTree(1, 11, [entry]);
        var copied = new MoveTree(2, 21, [entry with { FileId = 22 }]);
        var op = Guid.NewGuid();
        var journal = new SharingFixtureJournal(vault, op);
        journal.Flush(new(1, op, FolderMovePhase.CopyProved, original, copied, 0, false));
        using var boundary = new CopyProvedFixtureBoundary(() =>
            VaultManifest.Verify(source, manifest) && File.ReadAllBytes(originalFile).SequenceEqual(expected));
        int cleanupCalls = 0;
        var result = MoveRunOrchestrator.Run(boundary, boundary, journal, op, existing: true,
            () => throw new Exception("CopyProved must not resume a partial copy."),
            () => throw new Exception("CopyProved refusal must not run successful-move cleanup."),
            () => throw new Exception("CopyProved refusal must take the verified rollback route."),
            () =>
            {
                // This fixture models the terminal filesystem operations without mounting a vault.
                // The real rollback must first verify the original and durably enter RolledBack.
                if (journal.Read() is not { Phase: FolderMovePhase.RolledBack, ConfirmedRetired: 0, PendingEntry: false } ||
                    boundary.RestoreChecks != 1 || boundary.OriginalVerifications != 1 ||
                    !VaultManifest.Verify(source, manifest) || !VaultManifest.Verify(duplicate, manifest))
                    throw new Exception("The duplicate was not eligible for verified cleanup.");
                File.Delete(duplicateFile);
                Directory.Delete(duplicate);
                journal.Clear();
                cleanupCalls++;
                return true;
            },
            () => throw new Exception("The unchanged source must not be archived."));

        if (result != FolderMoveOutcome.RolledBackClean || cleanupCalls != 1 ||
            !VaultManifest.Verify(source, manifest) || !File.ReadAllBytes(originalFile).SequenceEqual(expected) ||
            Directory.Exists(duplicate) || journal.Read() is not null || Directory.Exists(journal.OperationPath) ||
            Directory.Exists(journal.TombstonePath) || Directory.Exists(journal.Root) ||
            Directory.EnumerateFileSystemEntries(vault).Any())
            throw new Exception("CopyProved rollback did not preserve the original and leave an empty vault.");
        Console.WriteLine("PASS CopyProved rollback preserves the original byte-for-byte and removes the exact vault duplicate, journal, tombstone and empty root.");
    }
    finally { Directory.Delete(work, recursive: true); }
}

static void CheckChangedCopyIntentArchive()
{
    string temp = Directory.CreateTempSubdirectory("wv-copy-intent-").FullName;
    try
    {
        var op = Guid.NewGuid();
        var original = new MoveTree(1, 10, [new("a.txt", 11, 21, 1000, new string('A', 64))]);
        string active = Directory.CreateDirectory(Path.Combine(temp, "active")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(active, "copy-stage")).FullName;
        File.WriteAllText(Path.Combine(stage, "a.txt"), "partial bytes");
        string empty = "journal-" + Guid.NewGuid().ToString("N") + ".tmp";
        string nonempty = "journal-" + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(Path.Combine(active, "writer.lock"), []);
        File.WriteAllBytes(Path.Combine(active, empty), []);
        File.WriteAllText(Path.Combine(active, nonempty), "nonempty receipt bytes");
        File.WriteAllBytes(Path.Combine(active, "movejournal.json"), []);
        string preserved = Path.Combine(temp, "retained-" + op.ToString("N"));
        string source = Directory.CreateDirectory(Path.Combine(temp, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "externally changed");
        var journal = new InMemoryJournal { State = new(1, op, FolderMovePhase.CopyIntent, original, null, 0, false) };
        using var boundary = new UiRouteFixtureBoundary(source, Path.Combine(temp, "no-quarantine"), false);
        int archives = 0;
        var result = MoveRunOrchestrator.Run(boundary, boundary, journal, op, existing: true,
            () => throw new SourceChangedAfterCopyException(),
            () => throw new Exception("Changed source must not run completed cleanup."),
            () => throw new Exception("Changed source must not discard its partial stage."),
            () => throw new Exception("Uncommitted copy must not be rolled back."),
            () =>
            {
                Directory.Move(active, preserved);
                foreach (string entry in Directory.EnumerateFiles(preserved))
                    if (EncryptedFlatMoveJournal.CanPruneEmptyArchiveMetadata(Path.GetFileName(entry), new FileInfo(entry).Length))
                        File.Delete(entry);
                journal.State = null;
                archives++;
            });
        if (archives != 1 || result != FolderMoveOutcome.SourceChangedAfterCopy ||
            Directory.Exists(active) || journal.Read() is not null ||
            File.ReadAllText(Path.Combine(source, "a.txt")) != "externally changed" ||
            File.ReadAllText(Path.Combine(preserved, "copy-stage", "a.txt")) != "partial bytes" ||
            File.Exists(Path.Combine(preserved, "writer.lock")) || File.Exists(Path.Combine(preserved, empty)) ||
            !File.Exists(Path.Combine(preserved, "movejournal.json")) ||
            File.ReadAllText(Path.Combine(preserved, nonempty)) != "nonempty receipt bytes")
            throw new Exception("Changed CopyIntent must retire once, without deleting either set of bytes.");
        Console.WriteLine("PASS changed CopyIntent leaves its stage bytes discoverable outside active recovery.");
    }
    finally { Directory.Delete(temp, recursive: true); }
}

static void CheckInstallerHandoffContracts()
{
    string root = Directory.CreateTempSubdirectory("wv-setup-contract-").FullName;
    try
    {
        string image = Path.Combine(root, "original.exe");
        File.WriteAllBytes(image, [77, 90, 1, 2, 3, 4]); // Non-executable synthetic byte fixture.
        string local = Directory.CreateDirectory(Path.Combine(root, "Local")).FullName;
        string cli = Path.Combine(local, "WinVal", "wv.exe");
        byte[] shim = System.Text.Encoding.UTF8.GetBytes(SetupSelfCopy.OwnedShimText);
        if (!SetupSelfCopy.IsOwnedShim(shim, local, cli) ||
            SetupSelfCopy.IsOwnedShim(shim, local, Path.Combine(local, "Foreign", "wv.exe")) ||
            SetupSelfCopy.IsOwnedShim(System.Text.Encoding.UTF8.GetBytes("rem " + SetupSelfCopy.OwnedShimText), local, cli) ||
            SetupSelfCopy.IsOwnedShim(System.Text.Encoding.UTF8.GetBytes(SetupSelfCopy.OwnedShimText + "echo foreign"), local, cli))
            throw new Exception("The owned command shim was not distinguished from unowned content.");
        string work = SetupSelfCopy.NewTempPath(root);
        if (!SetupSelfCopy.IsExactTempImage(work, root) ||
            SetupSelfCopy.IsExactTempImage(work, local) || SetupSelfCopy.IsExactTempImage(work + ".bak", root) ||
            SetupSelfCopy.IsExactTempImage(Path.Combine(root, "WinVal-Uninstall-" + new string('0', 32) + ".exe"), root))
            throw new Exception("The temp-uninstall identity did not reject other paths.");
        var proof = SetupSelfCopy.CopyCreateNew(image, work);
        if (proof.Bytes != 6 || proof != SetupSelfCopy.ReadImage(image) || proof != SetupSelfCopy.ReadImage(work))
            throw new Exception("The self-copy did not retain exact length and SHA-256.");
        try { SetupSelfCopy.CopyCreateNew(image, work); throw new Exception("The copy overwrote an existing temp image."); }
        catch (IOException) { }
        if (SetupSelfCopy.ReadImage(work) != proof)
            throw new Exception("A refused overwrite changed the fixture image.");
        using (SetupSelfCopy.HoldVerifiedLaunchImage(work, proof))
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var bad = new FileStream(work, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    throw new Exception("A write handle replaced the held launch image.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                try
                {
                    File.Move(work, work + ".replacement");
                    throw new Exception("A rename replaced the held launch image.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        File.WriteAllBytes(work, [77, 90, 1, 2, 3, 0]);
        try
        {
            using var unverified = SetupSelfCopy.HoldVerifiedLaunchImage(work, proof);
            throw new Exception("A same-length replacement passed held launch image verification.");
        }
        catch (IOException) { }
        Console.WriteLine("PASS exact setup self-copy length/SHA, held launch image, no overwrite, strict self-temp identity, and owned-shim matching.");
    }
    finally { Directory.Delete(root, recursive: true); }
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
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                if (hold is not null && (e is not CopyGateException gate ||
                    gate.NativeCode is not (32 or 33) || gate.RelativePath != "seed.txt"))
                    throw new Exception("Native held-file refusal did not identify the entry and Windows sharing error.", e);
            }
        }
        string journalFolder = Path.Combine(drive, "WinVal-Move-Journal");
        if (!VaultManifest.Verify(source, before) ||
            Directory.Exists(Path.Combine(journalFolder, op.ToString("N"))) ||
            Directory.Exists(Path.Combine(journalFolder, "resolved-" + op.ToString("N"))) ||
            Directory.Exists(Path.Combine(Path.GetDirectoryName(source)!, "WinVal-Recovery-" + op.ToString("N"))) ||
            Directory.EnumerateFileSystemEntries(workspace, "WinVal-RB-*").Any() ||
            Directory.EnumerateFileSystemEntries(drive, ".prifol-copy-*").Any() ||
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
            Directory.Exists(journalRoot))
            throw new Exception("Native nested recovery, hash, empty folder, or journal cleanup failed.");
        string changedSource = Seed("ArchiveChanged");
        var changedOp = Guid.NewGuid();
        string retainedArchive = EncryptedFlatMoveJournal.RetainedArchivePath(drive, changedOp);
        inVault.Add(retainedArchive);
        string emptyTempReceipt = "journal-" + Guid.NewGuid().ToString("N") + ".tmp";
        string nonemptyTempReceipt = "journal-" + Guid.NewGuid().ToString("N") + ".tmp";
        {
            using var journal = new EncryptedFlatMoveJournal(lease, changedSource, changedOp, existing: false);
            using var boundary = new WindowsFlatMoveBoundary(lease, changedSource, journal.BeginStaging, changedOp);
            var proven = boundary.ReadExclusiveOrdinaryFlatSource();
            journal.Flush(new(1, changedOp, FolderMovePhase.CopyIntent, proven, null, 0, false));
            string data = Directory.CreateDirectory(Path.Combine(journal.BeginStaging(), "data")).FullName;
            File.WriteAllText(Path.Combine(data, "seed.txt"), "partial native bytes");
            string activeDirectory = Path.GetDirectoryName(data) is string stage ? Path.GetDirectoryName(stage)! :
                throw new Exception("The stage had no verified parent.");
            File.WriteAllBytes(Path.Combine(activeDirectory, emptyTempReceipt), []);
            File.WriteAllText(Path.Combine(activeDirectory, nonemptyTempReceipt), "native nonempty receipt");
        }
        File.WriteAllText(Path.Combine(changedSource, "seed.txt"), "externally changed");
        {
            using var journal = new EncryptedFlatMoveJournal(lease, changedSource, changedOp, existing: true);
            using var boundary = new WindowsFlatMoveBoundary(lease, changedSource, journal.BeginStaging, changedOp);
            var result = MoveRunOrchestrator.Run(boundary, boundary, journal, changedOp, existing: true,
                () => journal.ClearInterruptedStaging(boundary), journal.ClearResolved,
                () => throw new Exception("A positively changed source must not discard its stage."),
                () => throw new Exception("Uncommitted copy must not enter terminal rollback cleanup."), journal.ArchiveChangedCopyIntent);
            if (result != FolderMoveOutcome.SourceChangedAfterCopy)
                throw new Exception("The original change was not reported.");
        }
        if (File.ReadAllText(Path.Combine(changedSource, "seed.txt")) != "externally changed" ||
            File.ReadAllText(Path.Combine(retainedArchive, "copy-stage", "data", "seed.txt")) != "partial native bytes" ||
            !File.Exists(Path.Combine(retainedArchive, "movejournal.json")) ||
            File.Exists(Path.Combine(retainedArchive, "writer.lock")) ||
            File.Exists(Path.Combine(retainedArchive, emptyTempReceipt)) ||
            File.ReadAllText(Path.Combine(retainedArchive, nonemptyTempReceipt)) != "native nonempty receipt" ||
            EncryptedFlatMoveJournal.FindOperationDirectories(lease).Any(p => Path.GetFileName(p) == changedOp.ToString("N")))
            throw new Exception("The native archive did not retain the exact stage and retire active recovery.");
        var expandedArchive = Path.Combine(workspace, "archive-export");
        _ = UninstallTree.Export(retainedArchive, expandedArchive);
        if (File.ReadAllText(Path.Combine(expandedArchive, "copy-stage", "data", "seed.txt")) != "partial native bytes")
            throw new Exception("The retained archive could not be verified through the mirrored export.");
        Console.WriteLine("PASS actual W: changed source, one-off active receipt retirement, retained encrypted stage, mirrored export.");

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
        string? safelyPruned = null, preservedOlder = null;
        foreach (bool leaveUnknownData in new[] { false, true })
        {
            using var journal = new EncryptedFlatMoveJournal(lease, rollbackSource, rollbackOp, existing: true);
            using var boundary = new WindowsFlatMoveBoundary(lease, rollbackSource, journal.BeginStaging, rollbackOp);
            var fault = new FaultedRollbackAttempt(boundary, workspace, leaveUnknownData);
            try
            {
                MoveRunOrchestrator.Run(boundary, fault, journal, rollbackOp, existing: true,
                    () => journal.ClearInterruptedStaging(boundary), journal.ClearResolved,
                    () => throw new Exception("Partial retirement must not use refusal-only cleanup."),
                    () => boundary.CompleteVerifiedRollback(journal), journal.ArchiveChangedCopyIntent);
                throw new Exception("An interrupted older attempt was not stopped.");
            }
            catch (IOException ex) when (ex.Message == FaultedRollbackAttempt.Stop || ex.InnerException?.Message == FaultedRollbackAttempt.Stop) { }
            if (journal.Read()?.Phase != FolderMovePhase.RollbackIntent || fault.CreatedPath is null ||
                !Directory.Exists(fault.CreatedPath) || Directory.Exists(rollbackSource))
                throw new Exception("The interrupted attempt was not durably associated with its exact stage.");
            if (leaveUnknownData) preservedOlder = fault.CreatedPath; else safelyPruned = fault.CreatedPath;
        }
        RunRollbackCrashChild(rollbackSource, rollbackOp, workspace);
        {
            using var journal = new EncryptedFlatMoveJournal(lease, rollbackSource, rollbackOp, existing: true);
            if (journal.Read()?.Phase != FolderMovePhase.RollbackProved || !VaultManifest.Verify(rollbackSource, rollbackExpected))
                throw new Exception("A terminated post-publish process lost exact original data or durable evidence.");
        }
        {
            using var journal = new EncryptedFlatMoveJournal(lease, rollbackSource, rollbackOp, existing: true);
            using var boundary = new WindowsFlatMoveBoundary(lease, rollbackSource, journal.BeginStaging, rollbackOp);
            var retained = new List<string>();
            var result = MoveRunOrchestrator.Run(boundary, boundary, journal, rollbackOp, existing: true,
                () => journal.ClearInterruptedStaging(boundary), journal.ClearResolved,
                () => throw new Exception("A published rollback must resume rather than use refusal-only cleanup."),
                () => boundary.CompleteVerifiedRollback(journal, retained.Add), journal.ArchiveChangedCopyIntent);
            if (result != FolderMoveOutcome.RolledBack || !retained.Contains(rollbackVault) || !retained.Contains(quarantine) ||
                safelyPruned is null || Directory.Exists(safelyPruned) || preservedOlder is null ||
                !retained.Contains(preservedOlder) || File.ReadAllText(Path.Combine(preservedOlder, "unproved.txt")) != "Do not erase")
                throw new Exception("Rollback did not safely prune only proven stages and identify the exact retained paths.");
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
                    () => boundary.CompleteVerifiedRollback(journal), journal.ArchiveChangedCopyIntent);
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

static void RunRollbackCrashChild(string source, Guid operation, string workspace)
{
    string nonce = Guid.NewGuid().ToString("N");
    string token = Path.Combine(workspace, ".winval-native-rollback-crash-fixture");
    using (var tokenFile = new FileStream(token, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
        tokenFile.Write(System.Text.Encoding.UTF8.GetBytes(nonce));
        tokenFile.Flush(true);
    }
    string host = Environment.ProcessPath ?? throw new IOException("The native fixture executable path was not available.");
    var start = new ProcessStartInfo(host)
    {
        RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
    };
    if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(KillTerminalJournal).Assembly.Location);
    foreach (string arg in new[] { "--native-kill-after-rollback-publish", source, operation.ToString("N"), nonce })
        start.ArgumentList.Add(arg);
    using var child = Process.Start(start) ?? throw new IOException("The exact disposable rollback child did not start.");
    var output = child.StandardOutput.ReadToEndAsync();
    var errors = child.StandardError.ReadToEndAsync();
    if (!child.WaitForExit(60_000))
    {
        child.Kill(entireProcessTree: false);
        child.WaitForExit();
        throw new IOException("The disposable test child did not reach its expected cut within 60 seconds.");
    }
    if (child.ExitCode != KillTerminalJournal.ExpectedExitCode || !output.GetAwaiter().GetResult().Split('\n').Any(line => line.TrimEnd('\r') == "READY-TO-KILL:" + nonce))
        throw new IOException("The child process did not verify and reach the intended crash cut: " + errors.GetAwaiter().GetResult());
    File.Delete(token);
}

static int NativeRollbackCrashChild(string source, string opName, string nonce)
{
    // Bound tuple: the marked small W: VeraCrypt volume; fresh wv-native temp parent and
    // its nonce; this exact Rollback-* source, operation, two files, and partial-retirement receipt.
    // This proves an abrupt process termination after publication, not a power-loss model.
    const string drive = @"W:\";
    const string marker = @"W:\.WinVal-Disposable-Test-Only";
    if (!OperatingSystem.IsWindows() || !File.Exists(marker) ||
        File.ReadAllText(marker).Trim() != "WINVAL DISPOSABLE TEST VOLUME" ||
        !Guid.TryParseExact(opName, "N", out var op) || op == Guid.Empty ||
        !Guid.TryParseExact(nonce, "N", out var challenge) || challenge == Guid.Empty)
        throw new IOException("The process-cut child is only for the exact opted-in disposable fixture.");
    if (new DriveInfo(drive).TotalSize > 256L * 1024 * 1024)
        throw new IOException("The opted-in disposable fixture volume must not exceed 256 MiB.");
    string full = Path.GetFullPath(source);
    string workspace = Path.GetDirectoryName(full) ?? throw new IOException("The source fixture is not in a test workspace.");
    if (!Path.GetFileName(full).StartsWith("Rollback-", StringComparison.Ordinal) ||
        !Path.GetFileName(workspace).StartsWith("wv-native-", StringComparison.Ordinal) ||
        !string.Equals(Path.GetDirectoryName(workspace), Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
            StringComparison.OrdinalIgnoreCase) || Path.Exists(full))
        throw new IOException("The source is not the vacant slot in the fresh local test workspace.");
    for (DirectoryInfo? d = new(workspace); d is not null; d = d.Parent)
        if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A disposable fixture parent is redirected.");
    string token = Path.Combine(workspace, ".winval-native-rollback-crash-fixture");
    if ((File.GetAttributes(token) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
        File.ReadAllText(token) != nonce)
        throw new IOException("The parent's exact fixture nonce could not be verified.");

    using var lease = new MountedRootLease(() => new VaultObservation(VaultStatus.Unlocked, 'W'));
    using var journal = new EncryptedFlatMoveJournal(lease, full, op, existing: true);
    using var boundary = new WindowsFlatMoveBoundary(lease, full, journal.BeginStaging, op);
    var state = journal.Read();
    if (state?.Phase != FolderMovePhase.RollbackIntent || state.Rollback?.ForwardPhase != FolderMovePhase.Retiring ||
        state.Rollback.MissingPrefix != 1 || state.Rollback.Stages.Length != 2 ||
        !state.Original.Entries.Select(e => e.Name).SequenceEqual(new[] { "b.txt", "seed.txt" }))
        throw new IOException("The exact two-file partial-retirement fixture did not match.");
    MoveRunOrchestrator.Run(boundary, boundary, new KillTerminalJournal(journal, nonce), op, existing: true,
        () => journal.ClearInterruptedStaging(boundary), journal.ClearResolved,
        () => throw new Exception("This child must never use refusal-only cleanup."),
        () => throw new Exception("This child must stop before terminal cleanup."), journal.ArchiveChangedCopyIntent);
    throw new Exception("The child returned without the expected process termination.");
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

sealed class FaultedRollbackAttempt(IVerifiedMoveRollbackBoundary native, string sourceParent, bool leaveUnknownData)
    : IVerifiedMoveRollbackBoundary
{
    public const string Stop = "Simulated interruption in the older rollback work folder.";
    public string? CreatedPath { get; private set; }
    public bool TryRestoreUnretired(MoveTree o, Guid g) => native.TryRestoreUnretired(o, g);
    public int ObserveRollbackPrefix(FolderMoveState s) => native.ObserveRollbackPrefix(s);
    public RollbackStageIdentity ReserveRollbackStage(MoveTree o) => native.ReserveRollbackStage(o);
    public MoveTree? InspectCompleteRollbackStage(MoveTree o, RollbackStageIdentity a) => native.InspectCompleteRollbackStage(o, a);
    public MoveTree ReconstructRollbackStage(FolderMoveState s, RollbackStageIdentity a)
    {
        CreatedPath = Path.Combine(sourceParent, a.Name);
        if (leaveUnknownData) File.WriteAllText(Path.Combine(CreatedPath, "unproved.txt"), "Do not erase");
        throw new IOException(Stop);
    }
    public void PublishVerifiedRollback(FolderMoveState s) => native.PublishVerifiedRollback(s);
    public void VerifyOriginalAfterRollback(FolderMoveState s) => native.VerifyOriginalAfterRollback(s);
}

sealed class RollbackBoundary : IVerifiedMoveRollbackBoundary, IDisposable
{
    public bool FailReconstruct, FailAfterPublish, BlockPublish;
    private readonly MoveTree _original;
    private readonly string _workspace, _quarantine, _vault, _restored;
    public bool OriginalPublished => File.Exists(Path.Combine(_restored, "restored-proof"));
    public bool RetainedQuarantine => File.Exists(Path.Combine(_quarantine, "retained")) &&
        File.ReadAllText(Path.Combine(_quarantine, "retained")) == "remaining original";
    public bool RetainedVault => File.Exists(Path.Combine(_vault, "retained")) &&
        File.ReadAllText(Path.Combine(_vault, "retained")) == "vault evidence";
    public int PhysicalStageCount => Directory.EnumerateDirectories(_workspace, "WinVal-RB-*").Count();
    public int PublishCount, OriginalVerifications;
    private ulong _next = 1000;
    private MoveTree? _ready;
    public RollbackBoundary(MoveTree original)
    {
        _original = original;
        _workspace = Directory.CreateTempSubdirectory("wv-rollback-evidence-").FullName;
        _quarantine = Directory.CreateDirectory(Path.Combine(_workspace, "quarantine")).FullName;
        _vault = Directory.CreateDirectory(Path.Combine(_workspace, "vault")).FullName;
        _restored = Path.Combine(_workspace, "original");
        File.WriteAllText(Path.Combine(_quarantine, "retained"), "remaining original");
        File.WriteAllText(Path.Combine(_vault, "retained"), "vault evidence");
    }
    public bool TryRestoreUnretired(MoveTree tree, Guid operation) => false;
    public int ObserveRollbackPrefix(FolderMoveState state) => 1;
    public RollbackStageIdentity ReserveRollbackStage(MoveTree tree)
    {
        string name = "WinVal-RB-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(_workspace, name));
        return new(name, _original.VolumeSerial, _next++);
    }
    public MoveTree? InspectCompleteRollbackStage(MoveTree tree, RollbackStageIdentity stage) =>
        File.Exists(Path.Combine(_workspace, stage.Name, "restored-proof")) ? _ready : null;
    public MoveTree ReconstructRollbackStage(FolderMoveState state, RollbackStageIdentity stage)
    {
        string path = Path.Combine(_workspace, stage.Name);
        if (FailReconstruct)
        {
            File.WriteAllText(Path.Combine(path, "incomplete"), "partial proof");
            throw new IOException("Synthetic unavailable retired file.");
        }
        File.WriteAllText(Path.Combine(path, "restored-proof"), "reconstructed contents");
        return _ready = new MoveTree(_original.VolumeSerial, stage.FolderId,
            _original.Entries.Select(f => f with { FileId = f.FileId + 100 }).ToArray());
    }
    public void PublishVerifiedRollback(FolderMoveState state)
    {
        if (BlockPublish) throw new IOException("Synthetic occupied original.");
        if (!OriginalPublished)
        {
            string name = state.Rollback!.Stages[^1].Name;
            Directory.Move(Path.Combine(_workspace, name), _restored);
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
        if (!OriginalPublished || _ready is null ||
            File.ReadAllText(Path.Combine(_restored, "restored-proof")) != "reconstructed contents")
            throw new IOException("No synthetic verified original.");
        VerifiedFlatFolderMove.VerifyRestoredTree(_original, _ready);
        OriginalVerifications++;
    }
    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}

sealed class KillTerminalJournal(IFlatMoveJournal durable, string nonce) : IFlatMoveJournal
{
    public const int ExpectedExitCode = 71;
    public FolderMoveState? Read() => durable.Read();
    public void Flush(FolderMoveState state)
    {
        if (state.Phase == FolderMovePhase.RolledBack)
        {
            if (durable.Read()?.Phase != FolderMovePhase.RollbackProved)
                throw new IOException("The disposable child did not have the exact durable pre-terminal receipt.");
            // The actual rollback orchestrator has published and independently reverified
            // the original at this point. Terminate this process before terminal journal
            // publication, without a managed catch/finally unwind.
            Console.WriteLine("READY-TO-KILL:" + nonce);
            Console.Out.Flush();
            if (!TerminateProcess(GetCurrentProcess(), ExpectedExitCode))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            throw new Exception("The test child could not terminate itself.");
        }
        durable.Flush(state);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}

sealed class CopyProvedFixtureBoundary(Func<bool> originalIsExact) : IFlatMoveBoundary, IVerifiedMoveRollbackBoundary
{
    public int RestoreChecks { get; private set; }
    public int OriginalVerifications { get; private set; }
    public void HoldAndRecheckDestination(MoveTree destination) => throw new IOException("Injected refusal before source rename.");
    public MoveWitness ReconcileSource(MoveTree original, Guid operation) =>
        originalIsExact() ? new(TreeLocation.Original, 0) : new(TreeLocation.Ambiguous, -1);
    public bool TryRestoreUnretired(MoveTree original, Guid operation)
    {
        RestoreChecks++;
        return originalIsExact();
    }
    public void VerifyOriginalAfterRollback(FolderMoveState state)
    {
        if (!originalIsExact() || state.Phase != FolderMovePhase.RolledBack)
            throw new Exception("CopyProved rollback did not verify the unchanged original.");
        OriginalVerifications++;
    }

    // Crossing any of these boundaries would mean the pre-rename rollback took the wrong route.
    public MoveTree ReadExclusiveOrdinaryFlatSource() => throw new NotSupportedException();
    public MoveTree CopyAndHoldDestination(MoveTree original) => throw new NotSupportedException();
    public void RenameToQuarantine(MoveTree original, Guid operation) => throw new NotSupportedException();
    public void HoldVerifiedQuarantine(MoveTree original, Guid operation, int missingPrefix) => throw new NotSupportedException();
    public void RetireExactHeldEntry(MoveTree original, int index) => throw new NotSupportedException();
    public void RetireEmptyHeldDirectory(MoveTree original) => throw new NotSupportedException();
    public int ObserveRollbackPrefix(FolderMoveState state) => throw new NotSupportedException();
    public RollbackStageIdentity ReserveRollbackStage(MoveTree original) => throw new NotSupportedException();
    public MoveTree? InspectCompleteRollbackStage(MoveTree original, RollbackStageIdentity stage) => throw new NotSupportedException();
    public MoveTree ReconstructRollbackStage(FolderMoveState state, RollbackStageIdentity stage) => throw new NotSupportedException();
    public void PublishVerifiedRollback(FolderMoveState state) => throw new NotSupportedException();
    public void Dispose() { }
}

sealed class SharingFixtureJournal : IFlatMoveJournal
{
    public string Root { get; }
    public string OperationPath { get; }
    public string TombstonePath { get; }
    private FolderMoveState? _state;
    public SharingFixtureJournal(string vault, Guid id)
    {
        Root = Path.Combine(vault, "WinVal-Move-Journal");
        OperationPath = Directory.CreateDirectory(Path.Combine(Root, id.ToString("N"))).FullName;
        TombstonePath = Path.Combine(Root, "resolved-" + id.ToString("N"));
        File.WriteAllBytes(Path.Combine(OperationPath, "writer.lock"), []);
    }
    public FolderMoveState? Read() => _state;
    public void Flush(FolderMoveState evidence)
    {
        _state = evidence;
        File.WriteAllText(Path.Combine(OperationPath, "movejournal.json"), evidence.Phase.ToString());
    }
    public void Clear()
    {
        Directory.Move(OperationPath, TombstonePath);
        foreach (string entry in Directory.EnumerateFiles(TombstonePath)) File.Delete(entry);
        Directory.Delete(TombstonePath);
        if (!Directory.EnumerateFileSystemEntries(Root).Any()) Directory.Delete(Root);
        _state = null;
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
    public Func<MoveTree>? SourceRead { get; init; }
    public MoveTree ReadExclusiveOrdinaryFlatSource() =>
        Original && !Published ? (SourceRead?.Invoke() ?? original) : throw new IOException("Synthetic refused preflight");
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
