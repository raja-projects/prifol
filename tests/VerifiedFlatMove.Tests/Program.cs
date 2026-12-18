using WinVal.VaultOnly;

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

    // The exact output must be checked AGAIN on reopen before source retirement.
    journal = new InMemoryJournal { State = new(1, op, FolderMovePhase.CopyProved, original, destination, 0, false) };
    first = new RecoveryBoundary(original, destination) { Published = true, LostProof = true };
    Refuse(() => new VerifiedFlatFolderMove(first, journal).Execute(op, true));
    Assert(first.Original && first.Retired == 0, "Destination verification failure must preserve original.");
    Console.WriteLine("PASS queued move recovery, idempotent complete, and both-copy preservation on interrupted publication.");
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
