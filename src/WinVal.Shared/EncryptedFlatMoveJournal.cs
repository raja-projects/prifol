using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace WinVal.VaultOnly;

/// <summary>Private native journal boundary. Stores work only under the held encrypted root.</summary>
public sealed class EncryptedFlatMoveJournal : IFlatMoveJournal, IDisposable
{
    private readonly MountedRootLease _mount;
    private readonly string _operationDirectory, _source;
    private readonly Guid _operation;
    private readonly SafeFileHandle _directory;
    private readonly FileStream _singleWriter;
    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12,
    };
    private sealed record Envelope(string Source, FolderMoveState State);
    private string StagePath => Path.Combine(_operationDirectory, "copy-stage");
    internal static string StagingDataPath(string mount, Guid operation) =>
        Path.Combine(mount, "WinVal-Move-Journal", operation.ToString("N"), "copy-stage", "data");
    private string JournalPath => Path.Combine(_operationDirectory, "movejournal.json");

    public EncryptedFlatMoveJournal(MountedRootLease mount, string source, Guid operation, bool existing)
    {
        if (!OperatingSystem.IsWindows() || operation == Guid.Empty) throw new ArgumentException("Verified operation and Windows required.");
        _mount = mount; _source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)); _operation = operation;
        VerifiedFlatFolderMove.RequireLocalMovePath(_source);
        string root = Path.Combine(mount.Root, "WinVal-Move-Journal");
        mount.Recheck();
        if (!Directory.Exists(root) && !CreateDirectoryW(root, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        RequireOrdinaryDirectory(root);
        _operationDirectory = Path.Combine(root, operation.ToString("N"));
        if (!existing && !CreateDirectoryW(_operationDirectory, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        RequireOrdinaryDirectory(_operationDirectory);
        _directory = CreateFileW(_operationDirectory, 0x10080, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (_directory.IsInvalid)
        {
            int number = Marshal.GetLastWin32Error();
            _directory.Dispose();
            throw new System.ComponentModel.Win32Exception(number);
        }
        try
        {
            CheckBoundDirectory();
            string lockPath = Path.Combine(_operationDirectory, "writer.lock");
            if (Path.Exists(lockPath) || new FileInfo(lockPath).LinkTarget is not null) RequireOrdinaryFile(lockPath);
            _singleWriter = new FileStream(lockPath, existing ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                4096, FileOptions.WriteThrough);
            try
            {
                if (_singleWriter.Length != 0) throw new IOException("Unexpected journal writer lock contents.");
                if (existing && Read() is null)
                    throw new IOException("The existing journal has no durable state; original/recovery data retained.");
            }
            catch { _singleWriter.Dispose(); throw; }
        }
        catch { _directory.Dispose(); throw; }
    }

    public FolderMoveState? Read()
    {
        CheckBoundDirectory();
        if (!Path.Exists(JournalPath) && new FileInfo(JournalPath).LinkTarget is null) return null;
        RequireOrdinaryFile(JournalPath);
        Envelope saved = ReadEnvelope(JournalPath);
        if (saved.Source != _source || saved.State.Operation != _operation || saved.State.Version != 1)
            throw new IOException("Journal is not bound to the exact requested source and move.");
        VerifiedFlatFolderMove.ValidateTree(saved.State.Original);
        if (saved.State.Destination is not null) VerifiedFlatFolderMove.VerifyCopy(saved.State.Original, saved.State.Destination);
        VerifiedMoveRollback.ValidateEvidence(saved.State);
        return saved.State;
    }

    public static string[] FindOperationDirectories(MountedRootLease mount)
    {
        mount.Recheck();
        string root = Path.Combine(mount.Root, "WinVal-Move-Journal");
        if (!EntryExists(root)) return [];
        RequireOrdinaryDirectory(root);
        using var parent = OpenBound(mount, root, directory: true, access: 0x80, share: 3);
        var unresolved = new List<string>();
        foreach (string path in Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            bool resolved = name.StartsWith("resolved-", StringComparison.Ordinal);
            string raw = resolved ? name[9..] : name;
            if (!Guid.TryParseExact(raw, "N", out Guid operation) || operation == Guid.Empty ||
                raw != operation.ToString("N") || !TryPruneShell(mount, root, operation, resolved))
                unresolved.Add(path);
        }
        mount.Recheck();
        return unresolved.ToArray();
    }

    public static string ReadRecoverySource(MountedRootLease mount, string operationDirectory, Guid operation)
    {
        mount.Recheck();
        string root = Path.Combine(mount.Root, "WinVal-Move-Journal");
        string expected = Path.Combine(root, operation.ToString("N"));
        if (operation == Guid.Empty || !string.Equals(expected, operationDirectory, StringComparison.Ordinal))
            throw new IOException("Unexpected move journal name.");
        RequireOrdinaryDirectory(root);
        RequireOrdinaryDirectory(expected);
        var saved = ReadEnvelope(Path.Combine(expected, "movejournal.json"));
        if (saved.State.Operation != operation || saved.State.Version != 1)
            throw new IOException("The move journal identity does not match.");
        mount.Recheck();
        return saved.Source;
    }

    private static Envelope ReadEnvelope(string path)
    {
        RequireOrdinaryFile(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length < 1) throw new IOException("Unexpected journal contents.");
        var envelope = JsonSerializer.Deserialize<Envelope>(file, _json);
        if (envelope is null || string.IsNullOrWhiteSpace(envelope.Source) || envelope.State is null ||
            envelope.State.Original is null || envelope.State.Original.Entries is null)
            throw new IOException("Invalid move journal.");
        return envelope;
    }

    public string BeginStaging()
    {
        CheckBoundDirectory();
        if (!CreateDirectoryW(StagePath, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        RequireOrdinaryDirectory(StagePath);
        return StagePath;
    }

    public void ClearInterruptedStaging(WindowsFlatMoveBoundary boundary)
    {
        CheckBoundDirectory();
        var state = Read();
        if (state?.Phase != FolderMovePhase.CopyIntent || state.Destination is not null ||
            state.PendingEntry || state.ConfirmedRetired != 0)
            throw new IOException("No exact uncommitted move proves this staging path. WinVal kept it for review.");
        // No payload was created if acquisition or journal replacement failed first.
        // Don't require opening the very file that caused the refusal to clear empty bookkeeping.
        if (!EntryExists(StagePath)) return;
        boundary.WithExactUnpublishedSource(state.Original, _operation, () => ClearStaging());
    }

    public static string RetainedArchivePath(string vaultRoot, Guid operation) =>
        Path.Combine(vaultRoot, "WinVal-Retained-Move-" + operation.ToString("N"));

    // A positively changed source cannot safely resume. Preserve the exact active record
    // and its owned stage bytes by one no-overwrite rename into the visible encrypted root.
    // It is no longer an active operation and is included by the mirrored uninstall export.
    public void ArchiveChangedCopyIntent()
    {
        CheckBoundDirectory();
        var state = Read();
        if (state?.Phase != FolderMovePhase.CopyIntent || state.Destination is not null ||
            state.PendingEntry || state.ConfirmedRetired != 0)
            throw new IOException("The active record was not an exact uncommitted copy intent; it was retained.");
        string target = RetainedArchivePath(_mount.Root, _operation);
        var expected = FileInformation(_directory);
        _singleWriter.Dispose();
        CheckBoundDirectory();
        RenameHeldDirectory(_directory, target);
        _directory.Dispose();
        using var archive = OpenBound(_mount, target, directory: true, access: 0x80, share: 3);
        var actual = FileInformation(archive);
        if (actual.Volume != expected.Volume || actual.IndexHigh != expected.IndexHigh || actual.IndexLow != expected.IndexLow)
            throw new IOException("The encrypted archive identity could not be reverified.");

        // The archive is now durable and independently bound. Removing redundant
        // zero-byte metadata here is best-effort; no payload or nonempty file is erased.
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(target))
            {
                if (!CanPruneEmptyArchiveMetadata(Path.GetFileName(entry), 0)) continue;
                try
                {
                    using var file = OpenBound(_mount, entry, directory: false, access: 0x10080, share: 0);
                    var info = FileInformation(file);
                    if (CanPruneEmptyArchiveMetadata(Path.GetFileName(entry),
                        (long)(((ulong)info.SizeHigh << 32) | info.SizeLow)))
                        MarkForRemoval(_mount, file);
                }
                catch (Exception ex) when (CopyGateException.IsExpected(ex)) { }
            }
        }
        catch (Exception ex) when (CopyGateException.IsExpected(ex)) { }
    }

    public static bool CanPruneEmptyArchiveMetadata(string? name, long length) =>
        length == 0 && IsUnstartedShellEntry(name);

    private void ClearStaging(bool onlyEmptyPayload = false)
    {
        CheckBoundDirectory();
        if (!EntryExists(StagePath)) return;
        var state = Read() ?? throw new IOException("Staging has no bound move journal.");
        using var stage = HoldForRemoval(StagePath, directory: true);
        var contents = Directory.GetFileSystemEntries(StagePath).Select(p => Path.GetFileName(p)!).ToArray();
        if (contents.Any(p => p is not ("data" or "incomplete.txt")))
            throw new IOException("Unexpected copy staging contents; WinVal left them in place.");
        string dataPath = Path.Combine(StagePath, "data");
        if (contents.Contains("data"))
        {
            using var data = HoldForRemoval(dataPath, directory: true);
            if (onlyEmptyPayload && Directory.EnumerateFileSystemEntries(dataPath).Any())
                throw new IOException("The resolved move still has staged data. WinVal kept it for review.");
            var known = state.Original.Entries.ToDictionary(f => f.Name, StringComparer.Ordinal);
            var held = new Dictionary<string, (MoveFileIdentity Proof, SafeFileHandle Handle)>(StringComparer.Ordinal);
            try
            {
                void Collect(string at, string prefix)
                {
                    foreach (string path in Directory.EnumerateFileSystemEntries(at))
                    {
                        string relative = prefix + Path.GetFileName(path);
                        if (!known.TryGetValue(relative, out var proof))
                            throw new IOException("Unexpected staged entry; WinVal left the staging tree in place.");
                        var handle = HoldForRemoval(path, proof.Directory);
                        held.Add(relative, (proof, handle));
                        if (proof.Directory) Collect(path, relative + "/");
                    }
                }
                Collect(dataPath, "");
                foreach (var entry in VerifiedFlatFolderMove.OrderForRetirement(held.Values.Select(e => e.Proof)))
                {
                    var handle = held[entry.Name].Handle;
                    MarkForRemoval(handle);
                    handle.Dispose();
                }
            }
            finally { foreach (var item in held.Values) item.Handle.Dispose(); }
            MarkForRemoval(data);
        }
        if (contents.Contains("incomplete.txt"))
        {
            using var marker = HoldForRemoval(Path.Combine(StagePath, "incomplete.txt"), directory: false);
            MarkForRemoval(marker);
        }
        MarkForRemoval(stage);
    }

    // No partial user files are ever removed by terminal marker cleanup.
    public void PruneEmptyTerminalStage()
    {
        if (Read()?.Phase != FolderMovePhase.RolledBack)
            throw new IOException("A verified rollback is required before pruning terminal staging.");
        ClearStaging(onlyEmptyPayload: true);
    }

    public static bool IsKnownResolvedTombstone(string path)
    {
        string name = Path.GetFileName(path);
        return name.StartsWith("resolved-", StringComparison.Ordinal) &&
            Guid.TryParseExact(name[9..], "N", out Guid id) && id != Guid.Empty && name[9..] == id.ToString("N");
    }

    // The caller has verified completion or established that no destination or recovery folder exists.
    public void ClearResolved()
    {
        CheckBoundDirectory();
        var terminal = Read();
        if (terminal?.Phase == FolderMovePhase.RolledBack && terminal.Rollback is null &&
            terminal.VaultCleanup?.Complete != true)
            throw new IOException("The exact redundant vault copy was not confirmed gone; the rollback receipt was retained.");
        ClearStaging(onlyEmptyPayload: true);
        if (Directory.GetFileSystemEntries(_operationDirectory).Any(p => !IsResolvedShellEntry(Path.GetFileName(p))))
            throw new IOException("Unexpected move journal contents; WinVal left them in place.");

        // Retire the active name atomically before deleting the durable record. A crash
        // during cleanup cannot turn a previously active move into an apparent pre-state shell.
        string root = Path.GetDirectoryName(_operationDirectory)!;
        string tomb = Path.Combine(root, "resolved-" + _operation.ToString("N"));
        _singleWriter.Dispose();
        CheckBoundDirectory();
        RenameHeldDirectory(_directory, tomb);
        _directory.Dispose();
        if (TryPruneShell(_mount, root, _operation, resolved: true))
            TryPruneEmptyRoot(_mount, root);
    }

    private static void TryPruneEmptyRoot(MountedRootLease mount, string root)
    {
        try
        {
            using var held = OpenBound(mount, root, directory: true, access: 0x10080, share: 3);
            if (!Directory.EnumerateFileSystemEntries(root).Any())
                MarkForRemoval(mount, held); // Nonrecursive; Windows refuses a concurrent new entry.
        }
        catch (Exception error) when (CopyGateException.IsExpected(error))
        {
            // Best-effort empty bookkeeping cleanup; a live or nonempty root must be kept.
        }
    }

    private static bool TryPruneShell(MountedRootLease mount, string root, Guid operation, bool resolved)
    {
        string path = Path.Combine(root, (resolved ? "resolved-" : "") + operation.ToString("N"));
        // The older mover wrote random root stages, not operation-owned stages. Never infer
        // that an unclaimed older stage was unrelated to a bare journal; keep both for review.
        bool NoLegacyStages() => !Directory.EnumerateFileSystemEntries(mount.Root, ".prifol-copy-*",
            SearchOption.TopDirectoryOnly).Any();
        try
        {
            if (!resolved && !NoLegacyStages()) return false;
            using var parent = OpenBound(mount, root, directory: true, access: 0x80, share: 3);
            using var dir = OpenBound(mount, path, directory: true, access: 0x10080, share: 3);
            bool KnownOnly() => Directory.EnumerateFileSystemEntries(path).All(p => resolved
                ? IsResolvedShellEntry(Path.GetFileName(p)) : IsUnstartedShellEntry(Path.GetFileName(p)));
            if (!KnownOnly()) return false;

            // Acquire the exact existing writer lock exclusively, or create it exclusively.
            // The move has no source/destination changes before durable CopyIntent. With an
            // active name, no durable state, no stage and no legacy root stage, this
            // can only be the initialization shell. A live writer prevents acquisition.
            string writerPath = Path.Combine(path, "writer.lock");
            using (var writer = OpenBound(mount, writerPath, directory: false, access: 0x10080, share: 0,
                       create: EntryExists(writerPath) ? 3u : 1u))
            {
                var lockInfo = FileInformation(writer);
                if (lockInfo.SizeHigh != 0 || lockInfo.SizeLow != 0 || !KnownOnly() || !resolved && !NoLegacyStages())
                    return false;
                var entries = Directory.GetFileSystemEntries(path)
                    .Where(p => Path.GetFileName(p) != "writer.lock").ToArray();
                if (entries.Any(p => !(resolved ? IsResolvedShellEntry(Path.GetFileName(p)) :
                    IsUnstartedShellEntry(Path.GetFileName(p))))) return false;
                var files = new List<SafeFileHandle>();
                try
                {
                    foreach (var entry in entries) files.Add(OpenBound(mount, entry, directory: false, access: 0x10080, share: 3));
                    foreach (var file in files) MarkForRemoval(mount, file);
                }
                finally { foreach (var file in files) file.Dispose(); }
                MarkForRemoval(mount, writer);
            }
            // The OS refuses a nonempty directory, including an entry created after release.
            MarkForRemoval(mount, dir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool IsUnstartedShellEntry(string? name) =>
        name != "movejournal.json" && IsResolvedShellEntry(name);

    private static bool IsResolvedShellEntry(string? name) =>
        name is "movejournal.json" or "writer.lock" ||
        name is not null && name.StartsWith("journal-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
            Guid.TryParseExact(name[8..^4], "N", out _);

    private SafeFileHandle HoldForRemoval(string path, bool directory)
    {
        CheckBoundDirectory();
        return OpenBound(_mount, path, directory, 0x10080, 3);
    }

    private static SafeFileHandle OpenBound(MountedRootLease mount, string path, bool directory, uint access, uint share, uint create = 3)
    {
        mount.Recheck();
        var handle = CreateFileW(path, access, share, IntPtr.Zero, create, directory ? 0x02200000u : 0x00200000u, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var info = FileInformation(handle);
            const uint reparse = 0x400, dir = 0x10;
            var final = new System.Text.StringBuilder(1024);
            uint n = GetFinalPathNameByHandleW(handle, final, 1024, 2 | 8);
            string expected = @"\Device\VeraCryptVolume" + mount.Root[0] + path[2..];
            if (n is 0 or >= 1024 || !string.Equals(expected, final.ToString().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                (info.Attributes & reparse) != 0 || ((info.Attributes & dir) != 0) != directory || !directory && info.Links != 1)
                throw new IOException("Move cleanup cannot establish the exact ordinary path.");
            CheckUnnamedDataOnly(handle, directory);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static void CheckUnnamedDataOnly(SafeFileHandle handle, bool directory)
    {
        byte[] info = new byte[16384];
        if (!GetFileInformationByHandleEx(handle, 7, info, (uint)info.Length))
        {
            int error = Marshal.GetLastWin32Error();
            if (directory && error == 38) return;
            throw new System.ComponentModel.Win32Exception(error);
        }
        int n = BitConverter.ToInt32(info, 4);
        if (directory && n == 0 && BitConverter.ToInt32(info, 0) == 0) return;
        if (directory || n <= 0 || n > 512 || n % 2 != 0 || BitConverter.ToInt32(info, 0) != 0 ||
            System.Text.Encoding.Unicode.GetString(info, 24, n) != "::$DATA")
            throw new IOException("Move cleanup found an unsupported data stream.");
    }

    private static NativeInfo FileInformation(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return info;
    }

    private void MarkForRemoval(SafeFileHandle handle) => MarkForRemoval(_mount, handle);

    private static void MarkForRemoval(MountedRootLease mount, SafeFileHandle handle)
    {
        mount.Recheck();
        if (!SetFileInformationByHandle(handle, 4, [1], 1))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    private static void RenameHeldDirectory(SafeFileHandle handle, string destination)
    {
        var name = System.Text.Encoding.Unicode.GetBytes(destination + "\0");
        int lengthOffset = IntPtr.Size == 8 ? 16 : 8;
        int nameOffset = lengthOffset + sizeof(int);
        var data = new byte[nameOffset + name.Length];
        BitConverter.GetBytes(name.Length - sizeof(char)).CopyTo(data, lengthOffset);
        name.CopyTo(data, nameOffset);
        if (!SetFileInformationByHandle(handle, 3, data, (uint)data.Length))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    private static bool EntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public void Flush(FolderMoveState evidence) =>
        CopyGateException.MoveStep(CopyStage.MoveJournalFlush, "movejournal.json", () => FlushCore(evidence));

    private void FlushCore(FolderMoveState evidence)
    {
        if (evidence.Operation != _operation || evidence.Version != 1)
            throw new IOException("Unexpected move identity.");
        VerifiedMoveRollback.ValidateEvidence(evidence);
        CheckBoundDirectory();
        FolderMoveState? latest = Read();
        if (latest is not null && (VerifiedMoveRollback.PhaseOrder(latest.Phase) > VerifiedMoveRollback.PhaseOrder(evidence.Phase) ||
            latest.ConfirmedRetired > evidence.ConfirmedRetired || !SameTree(latest.Original, evidence.Original) ||
            latest.Destination is not null && (evidence.Destination is null || !SameTree(latest.Destination, evidence.Destination)) ||
            !RollbackIsMonotonic(latest.Rollback, evidence.Rollback) || !VaultCleanupIsMonotonic(latest.VaultCleanup, evidence.VaultCleanup)))
            throw new IOException("Move evidence is not monotonic.");
        string candidate = Path.Combine(_operationDirectory, "journal-" + Guid.NewGuid().ToString("N") + ".tmp");
        CopyGateException.MoveStep(CopyStage.MoveJournalFlush, Path.GetFileName(candidate), () =>
        {
            using var file = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            JsonSerializer.Serialize(file, new Envelope(_source, evidence), _json);
            file.Flush(true);
        });
        MoveSharingRetry.Run(() =>
        {
            if (!MoveFileExW(candidate, JournalPath, latest is null ? 8u : 9u))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return true;
        }, beforeAttempt: () =>
        {
            CheckBoundDirectory();
            var readback = Read(); // Its file handle has closed before the replacement attempt.
            if (latest is null ? readback is not null : readback is null || !SameState(latest, readback))
                throw new IOException("Journal changed before replacing its exact record.");
        });
        RequireOrdinaryFile(JournalPath);
        using (var committed = new FileStream(JournalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough))
            committed.Flush(true);
        var confirmed = Read();
        if (confirmed is null || !SameState(evidence, confirmed))
            throw new IOException("The durable journal record could not be reverified.");
    }

    private void CheckBoundDirectory()
    {
        _mount.Recheck();
        RequireOrdinaryDirectory(Path.GetDirectoryName(_operationDirectory)!);
        RequireOrdinaryDirectory(_operationDirectory);
        string expected = @"\Device\VeraCryptVolume" + _mount.Root[0] + "\\WinVal-Move-Journal\\" + _operation.ToString("N");
        var name = new System.Text.StringBuilder(1024);
        uint size = GetFinalPathNameByHandleW(_directory, name, 1024, 2 | 8);
        if (size == 0 || size >= 1024 || !string.Equals(name.ToString().TrimEnd('\\'), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The held journal directory is not bound to the verified encrypted mount.");
    }

    private static bool SameTree(MoveTree a, MoveTree b) => a.VolumeSerial == b.VolumeSerial &&
        a.FolderId == b.FolderId && a.Entries.SequenceEqual(b.Entries);
    private static bool SameState(FolderMoveState a, FolderMoveState b) =>
        a.Version == b.Version && a.Operation == b.Operation && a.Phase == b.Phase &&
        a.ConfirmedRetired == b.ConfirmedRetired && a.PendingEntry == b.PendingEntry && SameTree(a.Original, b.Original) &&
        (a.Destination is null ? b.Destination is null : b.Destination is not null && SameTree(a.Destination, b.Destination)) &&
        RollbackIsMonotonic(a.Rollback, b.Rollback) && RollbackIsMonotonic(b.Rollback, a.Rollback) &&
        a.VaultCleanup == b.VaultCleanup;

    private static bool VaultCleanupIsMonotonic(VaultRollbackCleanup? a, VaultRollbackCleanup? b) =>
        a is null || b is not null && a.Retired <= b.Retired &&
            (!a.FolderIntent || b.FolderIntent) && (!a.Complete || b.Complete);

    private static bool RollbackIsMonotonic(MoveRollbackEvidence? a, MoveRollbackEvidence? b)
    {
        if (a is null) return true;
        return b is not null && a.ForwardPhase == b.ForwardPhase && a.MissingPrefix == b.MissingPrefix &&
            a.Stages.SequenceEqual(b.Stages.Take(a.Stages.Length)) &&
            (a.Ready is null || b.Ready is not null && SameTree(a.Ready, b.Ready));
    }

    public static bool TryPruneVerifiedRollback(MountedRootLease mount, string directory)
    {
        if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out Guid operation) || operation == Guid.Empty)
            return false;
        try
        {
            string source = ReadRecoverySource(mount, directory, operation);
            using var journal = new EncryptedFlatMoveJournal(mount, source, operation, existing: true);
            var state = journal.Read();
            if (state?.Phase != FolderMovePhase.RolledBack) return false;
            using var boundary = new WindowsFlatMoveBoundary(mount, source);
            _ = boundary.CompleteVerifiedRollback(journal);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or ArgumentException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static void RequireOrdinaryDirectory(string p)
    {
        if ((File.GetAttributes(p) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("Unsafe move journal directory.");
    }

    private static void RequireOrdinaryFile(string p)
    {
        if ((File.GetAttributes(p) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Unsafe move journal file.");
    }

    public void Dispose() { _singleWriter.Dispose(); _directory.Dispose(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInfo
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, ModifiedLow, ModifiedHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out NativeInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, [Out] byte[] info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle h, int kind, byte[] info, uint size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint rights, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr sec);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string from, string to, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, System.Text.StringBuilder path, uint length, uint flags);
}
