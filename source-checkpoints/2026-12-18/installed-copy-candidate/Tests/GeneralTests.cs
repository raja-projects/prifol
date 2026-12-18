using WinVal.VaultOnly;

public static class GeneralTests
{
    public static void Run()
    {
        void Check(bool pass, string name) { if (!pass) throw new Exception(name); Console.WriteLine("PASS " + name); }
        void Refuses(Action invoke, string name)
        {
            try { invoke(); } catch (IOException) { Console.WriteLine("PASS " + name); return; }
            throw new Exception("Failure was not refused: " + name);
        }

        string root = Path.Combine(Path.GetTempPath(), "WinVal-Integration-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "outside", "Seed");
        string target = Path.Combine(root, "Vault");
        Directory.CreateDirectory(source); Directory.CreateDirectory(target);
        try
        {
            var checker = new FlatChecks(target);
            var compare = new LocalVerifiedCopy(new FakeLease(target), checker);
            string sample = Path.Combine(source, "a.txt");
            File.WriteAllText(sample, "fresh test data");
            using (var held = new FileStream(sample, FileMode.Open, FileAccess.Read, FileShare.None))
                Refuses(() => compare.CopyRetainingSource(source), "actual held synthetic file refuses copy");
            Refuses(() => compare.CopyRetainingSource(@"C:\Qa\" + new string('a', 255)), ">260-character path refuses before opening");
            checker.Same = true;
            Refuses(() => compare.CopyRetainingSource(source), "same independently identified volume refuses operation");
            checker.Same = false; checker.Capacity = 1;
            Refuses(() => compare.CopyRetainingSource(source), "insufficient mounted capacity refuses before stage write");
            checker.Capacity = 4_000_000;
            string nested = Path.Combine(source, "nested");
            Directory.CreateDirectory(nested);
            Refuses(() => compare.CopyRetainingSource(source), "flat contract refuses subfolders before stage write");
            Directory.Delete(nested);
            Check(!Directory.EnumerateFileSystemEntries(target).Any() && File.Exists(sample),
                "refusals left original intact and target empty");
            File.WriteAllText(Path.Combine(source, "b.txt"), "second fresh test file");
            Check(compare.CopyRetainingSource(source) == 2 &&
                File.ReadAllText(Path.Combine(target, "Seed", "b.txt")) == "second fresh test file"
                && File.Exists(sample), "general product copy entry point retains original and verifies two files");
        }
        finally
        {
            foreach (string f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.Delete(f);
            foreach (string d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(s => s.Length)) Directory.Delete(d);
            Directory.Delete(root);
        }

        var files = new[] { new MoveFileIdentity("first.txt", 1, 4, 100, new string('A',64)),
                            new MoveFileIdentity("second.txt", 3, 4, 100, new string('B',64)) };
        var orig = new MoveTree(7, 11, files);
        var dest = new MoveTree(9, 13, files.Select(x => x with { FileId = x.FileId + 100 }).ToArray());
        var id = Guid.NewGuid();
        var boundary = new FakeBoundary(orig, dest);
        var log = new FakeJournal();
        var app = new VerifiedFlatFolderMove(boundary, log);
        try { app.Execute(id, false); throw new Exception("confirmation not enforced"); }
        catch (InvalidOperationException) { }
        Check(log.State is null && boundary.Location == TreeLocation.Original,
            "destructive coordinator cannot run without explicit consent");
        boundary.CrashAfterFirst = true;
        Refuses(() => app.Execute(id, true), "synthetic crash after first exact entry retirement");
        Check(log.State?.ConfirmedRetired == 0 && log.State.PendingEntry && boundary.Missing == 1 && boundary.Location == TreeLocation.Quarantine,
            "durable per-entry intent detects first-file retirement before receipt update");
        boundary.CrashAfterFirst = false;
        Check(app.Execute(id, true) == FolderMoveOutcome.Recovered && boundary.Location == TreeLocation.Absent &&
            log.State?.Phase == FolderMovePhase.Complete && log.State.ConfirmedRetired == 2,
            "bounded multi-file protocol recovers without retiring an unexpected entry");
        Check(!VerifiedFlatFolderMove.IsOrdinaryName("nul.txt") &&
            !VerifiedFlatFolderMove.IsOrdinaryName(@"..\foo") &&
            !VerifiedFlatFolderMove.IsOrdinaryName("sample:other"),
            "reserved, traversal and stream name syntax refused");
        Refuses(() => VerifiedFlatFolderMove.VerifyCopy(orig,
            dest with { Entries = [dest.Entries[0], dest.Entries[1] with { ModifiedUtcTicks = 97 }] }),
            "multi-file timestamps must match exactly before original mutation");
    }

    private sealed class FakeLease(string root) : IVerifiedVaultLease
    {
        public string Root => root;
        public void Recheck() { }
    }

    private sealed class FlatChecks(string root) : IFlatCopyChecks
    {
        private int _serial;
        public bool Same;
        public long Capacity;
        public uint VolumeSerial(string p) => Same ? 91u : (++_serial % 2) == 1 ? 91u : 92u;
        public long Available(string p) => p == root ? Capacity : 0;
        public void CheckOrdinaryFile(FileStream file) { }
        public void CheckOrdinaryFolder(string path) { }
    }

    private sealed class FakeJournal : IFlatMoveJournal
    {
        public FolderMoveState? State { get; private set; }
        public FolderMoveState? Read() => State;
        public void Flush(FolderMoveState x) => State = x;
    }

    private sealed class FakeBoundary(MoveTree source, MoveTree copy) : IFlatMoveBoundary
    {
        public TreeLocation Location = TreeLocation.Original;
        public int Missing;
        public bool CrashAfterFirst;
        public MoveTree ReadExclusiveOrdinaryFlatSource() => source;
        public MoveTree CopyAndHoldDestination(MoveTree original) => copy;
        public void HoldAndRecheckDestination(MoveTree destination) { if (destination != copy) throw new IOException(); }
        public MoveWitness ReconcileSource(MoveTree original, Guid operation) => new(Location, Missing);
        public void RenameToQuarantine(MoveTree original, Guid operation) => Location = TreeLocation.Quarantine;
        public void HoldVerifiedQuarantine(MoveTree original, Guid operation, int missingPrefix)
        {
            if (Location != TreeLocation.Quarantine || Missing != missingPrefix) throw new IOException();
        }
        public void RetireExactHeldEntry(MoveTree original, int index)
        {
            if (Location != TreeLocation.Quarantine || index != Missing) throw new IOException();
            Missing++;
            if (CrashAfterFirst && Missing == 1) throw new IOException("Crash injection.");
        }
        public void RetireEmptyHeldDirectory(MoveTree original)
        {
            if (Missing != original.Entries.Length) throw new IOException();
            Location = TreeLocation.Absent;
        }
        public void Dispose() { }
    }
}
