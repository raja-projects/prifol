using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WinVal.Shared;

namespace WinVal.VaultOnly;

/// <summary>Candidate native boundary. Do not enable product retirement until independently VM-tested.</summary>
public sealed class WindowsFlatMoveBoundary : IFlatMoveBoundary, IVerifiedMoveRollbackBoundary
{
    private readonly MountedRootLease _mount;
    private readonly string _source, _parent, _final;
    private readonly SafeFileHandle _sourceParent;
    private Snapshot? _destination, _quarantine;
    private readonly Func<string>? _createOwnedStage;
    private readonly Guid _operation;
    private Guid _heldOperation;
    private const uint Read = 0x80000000, ReadAttributes = 0x80, Delete = 0x10000;
    private const uint ShareRead = 1, ShareReadWrite = 3;

    public WindowsFlatMoveBoundary(MountedRootLease mount, string source, Func<string>? createOwnedStage = null, Guid operation = default)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException();
        _mount = mount;
        _createOwnedStage = createOwnedStage;
        _operation = operation;
        _source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        _parent = Path.GetDirectoryName(_source) ?? throw new IOException("Ordinary source required.");
        var sourceRoot = Path.GetPathRoot(_source) ?? throw new IOException("Source volume unavailable.");
        string name = Path.GetFileName(_source);
        if (!VerifiedFlatFolderMove.IsOrdinaryName(name) || name.StartsWith("WinVal-Recovery-", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("WinVal-Move-Journal", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("events.jsonl", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(".prifol-copy-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("WinVal-RB-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("WinVal-Retained-Move-", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sourceRoot, mount.Root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a regular folder on a different local volume than the vault.");
        _final = Path.Combine(mount.Root, name);
        ValidatePath(_source); ValidatePath(_final);
        for (DirectoryInfo? d = new(_parent); d is not null; d = d.Parent)
            if (!d.Exists || (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A source ancestor was missing or redirected.");
        mount.Recheck();
        if (new DriveInfo(sourceRoot).DriveFormat != "NTFS" || new DriveInfo(mount.Root).DriveFormat != "NTFS")
            throw new IOException("Separate confirmed local NTFS volumes are required.");
        _sourceParent = Open(_parent, ReadAttributes, ShareReadWrite, directory: true);
        try { ValidateOrdinary(Metadata(_sourceParent), true); }
        catch { _sourceParent.Dispose(); throw; }
    }

    public MoveTree ReadExclusiveOrdinaryFlatSource()
    {
        CheckParent();
        _mount.Recheck();
        if (Exists(_final)) throw new IOException("The destination already exists.");
        using var original = Acquire(_source, exclusiveSource: true, folderDelete: false);
        RequireSourceNative(original);
        using var root = Open(_mount.Root, ReadAttributes, ShareReadWrite, directory: true);
        VerifyNativeRoot(root);
        if (Metadata(root).Serial == Metadata(original.Directory).Serial)
            throw new IOException("Source and target are the same volume.");
        long needed = original.Files.Values.Aggregate(1_048_576L, (n, file) => checked(n + file.Length));
        if (new DriveInfo(_mount.Root).AvailableFreeSpace < needed)
            throw new IOException("Insufficient verified vault capacity.");
        var snapshot = Prove(original);
        if (_operation != Guid.Empty)
        {
            string quarantine = Quarantine(_operation);
            string staged = EncryptedFlatMoveJournal.StagingDataPath(_mount.Root, _operation);
            string rollback = Path.Combine(_parent, "WinVal-RB-" + new string('1', 32));
            ValidatePath(staged);
            ValidatePath(rollback);
            foreach (var entry in snapshot.Entries)
            {
                _ = Local(quarantine, entry.Name);
                _ = Local(staged, entry.Name);
                _ = Local(rollback, entry.Name);
                _ = Local(_final, entry.Name);
            }
        }
        return snapshot;
    }

    public MoveTree CopyAndHoldDestination(MoveTree original)
    {
        CheckParent();
        _mount.Recheck();
        VerifiedFolderCopy.Copy(_source, _final, targetValidation: _mount.Recheck, createOwnedStage: _createOwnedStage);
        _destination = Acquire(_final, exclusiveSource: false, folderDelete: false);
        var proof = Prove(_destination);
        VerifiedFlatFolderMove.VerifyCopy(original, proof);
        VerifyDestinationNative(_destination);
        return proof;
    }

    public void HoldAndRecheckDestination(MoveTree destination)
    {
        _mount.Recheck();
        _destination ??= Acquire(_final, exclusiveSource: false, folderDelete: false);
        VerifyExactTree(destination, Prove(_destination));
        VerifyDestinationNative(_destination);
        _mount.Recheck();
    }

    public MoveWitness ReconcileSource(MoveTree original, Guid operation)
    {
        CheckParent();
        string quarantine = Quarantine(operation);
        bool before = Exists(_source), after = Exists(quarantine);
        if (before && after) return new(TreeLocation.Ambiguous, -1);
        if (!before && !after) return new(TreeLocation.Absent, original.Entries.Length);
        if (before)
        {
            using var view = Acquire(_source, exclusiveSource: true, folderDelete: false);
            RequireSourceNative(view);
            VerifyExactTree(original, Prove(view));
            return new(TreeLocation.Original, 0);
        }
        if (_quarantine is not null)
        {
            if (_heldOperation != operation) throw new IOException("The held recovery folder belongs to a different operation.");
            RequireSourceNative(_quarantine);
            return new(TreeLocation.Quarantine, MatchSuffix(original, Prove(_quarantine)));
        }
        using var snapshot = Acquire(quarantine, exclusiveSource: true, folderDelete: false);
        RequireSourceNative(snapshot);
        return new(TreeLocation.Quarantine, MatchSuffix(original, Prove(snapshot)));
    }

    public void RenameToQuarantine(MoveTree original, Guid operation)
    {
        string quarantine = Quarantine(operation);
        CheckParent();
        if (Exists(quarantine)) throw new IOException("Recovery name already exists; no overwrite.");
        // Child handles are closed before directory rename. Reacquisition must re-prove the exact tree
        // in HoldVerifiedQuarantine before any retirement; changed entries leave a recoverable quarantine.
        using (var snapshot = Acquire(_source, exclusiveSource: true, folderDelete: false))
        {
            RequireSourceNative(snapshot);
            VerifyExactTree(original, Prove(snapshot));
        }
        using var directory = Open(_source, ReadAttributes | Delete, ShareReadWrite, directory: true);
        var info = Metadata(directory);
        ValidateOrdinary(info, true);
        if (info.Serial != original.VolumeSerial || Id(info) != original.FolderId ||
            !string.Equals(Native(directory), Native(_sourceParent) + "\\" + Path.GetFileName(_source), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The original source directory changed.");
        _mount.Recheck();
        Rename(directory, quarantine);
    }

    public bool TryRestoreUnretired(MoveTree original, Guid operation)
    {
        CheckParent();
        _mount.Recheck();
        string quarantine = Quarantine(operation);
        if (Exists(_source))
        {
            if (Exists(quarantine)) return false;
            using var restored = Acquire(_source, exclusiveSource: true, folderDelete: false);
            RequireSourceNative(restored);
            VerifyExactTree(original, Prove(restored));
            return true; // An earlier no-overwrite restore published before its journal flush.
        }
        if (!Exists(quarantine)) return false;
        _quarantine?.Dispose();
        _quarantine = null;
        using (var snapshot = Acquire(quarantine, exclusiveSource: true, folderDelete: false))
        {
            RequireSourceNative(snapshot);
            if (MatchSuffix(original, Prove(snapshot)) != 0) return false;
        }
        using var dir = Open(quarantine, ReadAttributes | Delete, ShareReadWrite, directory: true);
        var info = Metadata(dir);
        ValidateOrdinary(info, true);
        if (info.Serial != original.VolumeSerial || Id(info) != original.FolderId ||
            !string.Equals(Native(dir), Native(_sourceParent) + "\\" + Path.GetFileName(quarantine), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The exact original recovery folder could not be re-established.");
        _mount.Recheck();
        Rename(dir, _source); // Same-volume, no-overwrite restore. Never guesses or reconstructs source.
        dir.Dispose();
        return ReconcileSource(original, operation) == new MoveWitness(TreeLocation.Original, 0);
    }

    public int ObserveRollbackPrefix(FolderMoveState state)
    {
        CheckParent();
        _mount.Recheck();
        _quarantine?.Dispose();
        _quarantine = null;
        if (Exists(_source)) return -1;
        string quarantine = Quarantine(state.Operation);
        if (!Exists(quarantine))
            return state.Phase == FolderMovePhase.FolderRetireIntent &&
                state.ConfirmedRetired == state.Original.Entries.Length && !state.PendingEntry ?
                state.ConfirmedRetired : -1;
        using var held = Acquire(quarantine, exclusiveSource: true, folderDelete: false);
        RequireSourceNative(held);
        int n = MatchSuffix(state.Original, Prove(held));
        return n >= state.ConfirmedRetired && n <= state.ConfirmedRetired + (state.PendingEntry ? 1 : 0) ? n : -1;
    }

    public RollbackStageIdentity ReserveRollbackStage(MoveTree original)
    {
        CheckParent();
        _mount.Recheck();
        if (Exists(_source)) throw new IOException("The original path is occupied; WinVal did not replace it.");
        var drive = new DriveInfo(Path.GetPathRoot(_parent)!);
        if (drive.AvailableFreeSpace < checked(original.Entries.Sum(f => f.Size) + 1_048_576L))
            throw new IOException("There is not enough space to rebuild the original folder without touching either remaining copy.");
        string name = "WinVal-RB-" + Guid.NewGuid().ToString("N");
        string path = RollbackStagePath(name);
        if (!CreateDirectoryW(path, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        using var root = Open(path, ReadAttributes, ShareReadWrite, directory: true);
        var info = Metadata(root);
        ValidateOrdinary(info, true);
        ValidateStreams(root, true);
        if (info.Serial != original.VolumeSerial ||
            !string.Equals(Native(root), Native(_sourceParent) + "\\" + name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The rollback work folder was not bound to the original local volume.");
        return new(name, info.Serial, Id(info));
    }

    public MoveTree? InspectCompleteRollbackStage(MoveTree original, RollbackStageIdentity stage)
    {
        CheckParent();
        string path = RollbackStagePath(stage.Name);
        if (!Exists(path)) return null;
        using var snapshot = Acquire(path, exclusiveSource: false, folderDelete: false);
        RequireBoundStage(snapshot.Directory, stage);
        var current = Prove(snapshot);
        try { VerifiedFlatFolderMove.VerifyRestoredTree(original, current); }
        catch (IOException) { return null; }
        return current;
    }

    public MoveTree ReconstructRollbackStage(FolderMoveState state, RollbackStageIdentity stage)
    {
        CheckParent();
        _mount.Recheck();
        if (Exists(_source)) throw new IOException("The original path is occupied; WinVal did not replace it.");
        var original = state.Original;
        var evidence = state.Rollback ?? throw new IOException("The rollback intent was not durable.");
        if (evidence.Stages.LastOrDefault() != stage || state.Destination is null)
            throw new IOException("The exact rollback work folder or vault proof was not established.");
        string quarantine = Quarantine(state.Operation);
        using var kept = Exists(quarantine) ? Acquire(quarantine, exclusiveSource: true, folderDelete: false) : null;
        if (kept is not null)
        {
            RequireSourceNative(kept);
            if (MatchSuffix(original, Prove(kept)) != evidence.MissingPrefix)
                throw new IOException("The remaining original data changed; WinVal preserved both copies.");
        }
        else if (evidence.ForwardPhase != FolderMovePhase.FolderRetireIntent ||
                 evidence.MissingPrefix != original.Entries.Length)
            throw new IOException("The original recovery folder could not be verified.");

        string stagePath = RollbackStagePath(stage.Name);
        using var stageRoot = Open(stagePath, ReadAttributes, ShareReadWrite, directory: true);
        RequireBoundStage(stageRoot, stage);
        if (Directory.EnumerateFileSystemEntries(stagePath).Any())
            throw new IOException("The new, reserved rollback work folder is not empty; it was preserved.");
        var workDirectories = new Dictionary<string, SafeFileHandle>(StringComparer.Ordinal);
        try
        {
            foreach (var entry in original.Entries.Where(e => e.Directory)
                         .OrderBy(e => e.Name.Count(c => c == '/')).ThenBy(e => e.Name, StringComparer.Ordinal))
            {
                _mount.Recheck();
                string folder = Local(stagePath, entry.Name);
                if (!CreateDirectoryW(folder, IntPtr.Zero))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                var dir = Open(folder, ReadAttributes, ShareReadWrite, directory: true);
                try
                {
                    _ = ProveDirectory(dir, entry.Name);
                    if (Metadata(dir).Serial != stage.VolumeSerial ||
                        !string.Equals(Native(dir), Native(stageRoot) + "\\" + entry.Name.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("A reconstructed folder was not bound to the owned work folder.");
                    workDirectories.Add(entry.Name, dir);
                }
                catch { dir.Dispose(); throw; }
            }
            for (int index = 0; index < original.Entries.Length; index++)
            {
                var entry = original.Entries[index];
                if (entry.Directory) continue;
                _mount.Recheck();
                string target = Local(stagePath, entry.Name);
                if (index >= evidence.MissingPrefix)
                {
                    if (kept is null || !kept.Files.TryGetValue(entry.Name, out var held) || ProveFile(held, entry.Name) != entry)
                        throw new IOException("A remaining original file changed before reconstruction.");
                    WriteReconstructedFile(held, target, entry);
                }
                else
                {
                    WithProvedVaultEntry(state.Destination, entry.Name, input => WriteReconstructedFile(input, target, entry));
                }
            }
        }
        finally { foreach (var dir in workDirectories.Values.Reverse()) dir.Dispose(); }

        var ready = InspectCompleteRollbackStage(original, stage);
        return ready ?? throw new IOException("The reconstructed original did not pass independent verification.");
    }

    private void WithProvedVaultEntry(MoveTree vault, string relative, Action<FileStream> action)
    {
        _mount.Recheck();
        using var root = Open(_final, ReadAttributes, ShareReadWrite, directory: true);
        var native = Metadata(root);
        ValidateOrdinary(native, true);
        ValidateStreams(root, true);
        if (native.Serial != vault.VolumeSerial || Id(native) != vault.FolderId ||
            !string.Equals(Native(root), @"\Device\VeraCryptVolume" + _mount.Root[0] + "\\" + Path.GetFileName(_final),
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("The exact previously verified vault copy could not be located.");
        var known = vault.Entries.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var heldParents = new List<SafeFileHandle>();
        try
        {
            int slash = relative.IndexOf('/');
            while (slash >= 0)
            {
                string prefix = relative[..slash];
                if (!known.TryGetValue(prefix, out var promised) || !promised.Directory)
                    throw new IOException("The required missing file has no verified parent.");
                var parent = Open(Local(_final, prefix), ReadAttributes, ShareReadWrite, directory: true);
                heldParents.Add(parent);
                if (Metadata(parent).Serial != vault.VolumeSerial || ProveDirectory(parent, prefix) != promised ||
                    !string.Equals(Native(parent), Native(root) + "\\" + prefix.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("A vault ancestor of a required missing file changed.");
                slash = relative.IndexOf('/', slash + 1);
            }
            if (!known.TryGetValue(relative, out var expected) || expected.Directory)
                throw new IOException("A required missing file has no verified vault entry.");
            using var handle = Open(Local(_final, relative), Read, ShareRead, directory: false);
            using var input = new FileStream(handle, FileAccess.Read);
            if (Metadata(handle).Serial != vault.VolumeSerial ||
                !string.Equals(Native(handle), Native(root) + "\\" + relative.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase) ||
                ProveFile(input, relative) != expected)
                throw new IOException("A required missing vault file did not reverify. All existing copies were kept.");
            action(input);
            _mount.Recheck();
        }
        finally { foreach (var parent in heldParents.AsEnumerable().Reverse()) parent.Dispose(); }
    }

    private static void WriteReconstructedFile(FileStream input, string target, MoveFileIdentity expected)
    {
        input.Position = 0;
        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(true);
        }
        File.SetLastWriteTimeUtc(target, new DateTime(expected.ModifiedUtcTicks, DateTimeKind.Utc));
    }

    public void PublishVerifiedRollback(FolderMoveState state)
    {
        CheckParent();
        _mount.Recheck();
        var e = state.Rollback ?? throw new IOException("No verified rollback publication was recorded.");
        var stage = e.Stages.LastOrDefault() ?? throw new IOException("The owned rollback work folder is missing.");
        var expected = e.Ready ?? throw new IOException("The reconstructed contents were not independently verified.");
        string workPath = RollbackStagePath(stage.Name);
        bool workExists = Exists(workPath), originalExists = Exists(_source);
        if (originalExists && !workExists)
        {
            VerifyOriginalAfterRollback(state); // Reopen after publish but before the terminal journal flush.
            return;
        }
        if (originalExists || !workExists)
            throw new IOException("Rollback publication could not prove a vacant original path and the exact work folder.");
        using (var work = Acquire(workPath, exclusiveSource: true, folderDelete: false))
        {
            RequireBoundStage(work.Directory, stage);
            VerifyExactTree(expected, Prove(work));
        }
        using var dir = Open(workPath, ReadAttributes | Delete, ShareReadWrite, directory: true);
        RequireBoundStage(dir, stage);
        CheckParent();
        _mount.Recheck();
        Rename(dir, _source); // Atomic same-volume publish, never overwrites.
    }

    public void VerifyOriginalAfterRollback(FolderMoveState state) => WithRestoredOriginal(state, () => { });

    public void WithRestoredOriginal(FolderMoveState state, Action afterVerification) =>
        HoldAndVerifyRestoredOriginal(state, (_, _) => afterVerification());

    private void HoldAndVerifyRestoredOriginal(FolderMoveState state, Action<Action, Action> action)
    {
        CheckParent();
        _mount.Recheck();
        using var restored = Acquire(_source, exclusiveSource: true, folderDelete: false);
        // Source files are held with share 0 and folders cannot be retired recursively.
        // Keep the boundary checked every file and fully hash at this interval or before any directory retirement.
        const int fullFileInterval = 32;
        int sinceFull = 0;
        void CheckBound()
        {
            CheckParent();
            _mount.Recheck();
            RequireSourceNative(restored);
        }
        void Recheck()
        {
            CheckBound();
            var actual = Prove(restored);
            if (state.Rollback?.Ready is MoveTree reconstructed)
            {
                VerifyExactTree(reconstructed, actual);
                VerifiedFlatFolderMove.VerifyRestoredTree(state.Original, actual);
            }
            else VerifyExactTree(state.Original, actual);
            sinceFull = 0;
        }
        void BeforeFileRemoval()
        {
            CheckBound();
            if (++sinceFull >= fullFileInterval) Recheck();
        }
        Recheck();
        action(Recheck, BeforeFileRemoval);
    }

    public bool CompleteVerifiedRollback(EncryptedFlatMoveJournal journal, Action<string>? reportRetained = null)
    {
        var state = journal.Read();
        if (state?.Phase != FolderMovePhase.RolledBack)
            throw new IOException("The rollback was not durably verified.");
        bool noVaultCopy = false;
        HoldAndVerifyRestoredOriginal(state, (recheck, beforeFileRemoval) =>
        {
            if (state.Rollback is null && state.ConfirmedRetired == 0)
            {
                journal.PruneEmptyTerminalStage();
                RemoveVerifiedVaultDuplicate(state, journal, recheck, beforeFileRemoval);
                noVaultCopy = true;
            }
            else
            {
                foreach (var prior in state.Rollback?.Stages.SkipLast(1) ?? Enumerable.Empty<RollbackStageIdentity>())
                {
                    string path = RollbackStagePath(prior.Name);
                    try
                    {
                        if (Exists(path)) PruneProvedOlderStage(prior, state.Original, recheck, beforeFileRemoval);
                    }
                    catch (Exception ex) when (CopyGateException.IsExpected(ex))
                    {
                        reportRetained?.Invoke(path); // No ownership or full subset proof: never guessed.
                    }
                }
                if (Exists(_final)) reportRetained?.Invoke(_final);
                string quarantine = Quarantine(state.Operation);
                if (Exists(quarantine)) reportRetained?.Invoke(quarantine);
            }
            recheck();
            journal.ClearResolved();
        });
        return noVaultCopy;
    }

    private void RemoveVerifiedVaultDuplicate(FolderMoveState state, IFlatMoveJournal journal,
        Action recheckRestoredOriginal, Action beforeFileRemoval)
    {
        var destination = state.Destination ?? throw new IOException("No exact redundant vault copy was recorded.");
        var cleanup = state.VaultCleanup ?? new VaultRollbackCleanup(0, false, false, false);
        _destination?.Dispose();
        _destination = null;
        recheckRestoredOriginal();
        if (!Exists(_final))
        {
            if (!cleanup.FolderIntent || cleanup.Retired != destination.Entries.Length)
                throw new IOException("The recorded vault copy could not be found or reconciled. The rollback receipt was kept.");
            if (!cleanup.Complete) journal.Flush(state with { VaultCleanup = cleanup with { Complete = true } });
            return;
        }
        if (cleanup.Complete) throw new IOException("A vault folder reappeared after verified removal. It was retained.");

        using var held = Acquire(_final, exclusiveSource: true, folderDelete: true);
        VerifyDestinationNative(held);
        var current = Prove(held);
        if (state.VaultCleanup is null) VerifiedFlatFolderMove.VerifyCopy(state.Original, current);
        int next = MatchSuffix(destination, current); // Binds the exact old vault folder ID and each remaining file.
        if (next < cleanup.Retired || next > cleanup.Retired + (cleanup.Pending ? 1 : 0))
            throw new IOException("The vault duplicate changed or lost unaccounted entries. It was retained.");
        cleanup = cleanup with { Retired = next, Pending = false };
        journal.Flush(state = state with { VaultCleanup = cleanup });
        for (int i = next; i < destination.Entries.Length; i++)
        {
            VerifyDestinationNative(held);
            if (MatchSuffix(destination, Prove(held)) != i)
                throw new IOException("The exact vault duplicate no longer matches its cleanup receipt.");
            cleanup = cleanup with { Pending = true };
            journal.Flush(state = state with { VaultCleanup = cleanup });
            if (destination.Entries[i].Directory) recheckRestoredOriginal(); else beforeFileRemoval();
            RemoveHeldEntry(held, destination.Entries[i]);
            if (MatchSuffix(destination, Prove(held)) != i + 1)
                throw new IOException("A vault duplicate entry was not confirmed absent.");
            cleanup = cleanup with { Retired = i + 1, Pending = false };
            journal.Flush(state = state with { VaultCleanup = cleanup });
        }
        recheckRestoredOriginal();
        VerifyDestinationNative(held);
        if (MatchSuffix(destination, Prove(held)) != destination.Entries.Length)
            throw new IOException("The vault duplicate folder was not verified empty.");
        cleanup = cleanup with { FolderIntent = true };
        journal.Flush(state = state with { VaultCleanup = cleanup });
        recheckRestoredOriginal();
        SetDisposition(held.Directory); // Nonrecursive, on the exact empty verified root handle.
        held.Dispose();
        if (Exists(_final)) throw new IOException("The exact vault duplicate was not confirmed absent.");
        recheckRestoredOriginal();
        journal.Flush(state with { VaultCleanup = cleanup with { Complete = true } });
    }

    private void PruneProvedOlderStage(RollbackStageIdentity stage, MoveTree original,
        Action recheckRestoredOriginal, Action beforeFileRemoval)
    {
        CheckParent();
        string path = RollbackStagePath(stage.Name);
        using var held = Acquire(path, exclusiveSource: true, folderDelete: true);
        RequireBoundStage(held.Directory, stage);
        var content = Prove(held);
        var expected = original.Entries.ToDictionary(e => e.Name, StringComparer.Ordinal);
        foreach (var item in content.Entries)
        {
            if (!expected.TryGetValue(item.Name, out var source) || item.Directory != source.Directory ||
                item.Size != source.Size || item.ModifiedUtcTicks != source.ModifiedUtcTicks || item.Sha256 != source.Sha256)
                throw new IOException("An earlier rollback work folder is not a fully proved subset of the restored original.");
        }
        // An interrupted pruning pass can safely start again with the remaining exact subset.
        foreach (var item in content.Entries)
        {
            RequireBoundStage(held.Directory, stage);
            if (item.Directory) recheckRestoredOriginal(); else beforeFileRemoval();
            RemoveHeldEntry(held, item);
        }
        recheckRestoredOriginal();
        RequireBoundStage(held.Directory, stage);
        if (Prove(held).Entries.Length != 0) throw new IOException("The owned work folder was not empty.");
        recheckRestoredOriginal();
        SetDisposition(held.Directory);
        held.Dispose();
        if (Exists(path)) throw new IOException("The owned work folder was not confirmed absent.");
    }

    private string RollbackStagePath(string name)
    {
        if (!VerifiedMoveRollback.IsOwnedStageName(name)) throw new IOException("Invalid rollback work folder name.");
        string path = Path.Combine(_parent, name);
        ValidatePath(path);
        return path;
    }

    private void RequireBoundStage(SafeFileHandle root, RollbackStageIdentity stage)
    {
        var info = Metadata(root);
        ValidateOrdinary(info, true);
        ValidateStreams(root, true);
        if (!VerifiedMoveRollback.IsOwnedStageName(stage.Name) || info.Serial != stage.VolumeSerial || Id(info) != stage.FolderId ||
            !string.Equals(Native(root), Native(_sourceParent) + "\\" + stage.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The exact owned rollback work folder could not be re-established.");
    }

    public void HoldVerifiedQuarantine(MoveTree original, Guid operation, int missingPrefix)
    {
        CheckParent();
        if (Exists(_source) || _destination is null || _quarantine is not null)
            throw new IOException("The exact isolated recovery state is not established.");
        var view = Acquire(Quarantine(operation), exclusiveSource: true, folderDelete: true);
        try
        {
            RequireSourceNative(view);
            if (MatchSuffix(original, Prove(view)) != missingPrefix)
                throw new IOException("A quarantined entry changed or unexpectedly disappeared.");
            _mount.Recheck();
            _quarantine = view;
            _heldOperation = operation;
        }
        catch { view.Dispose(); throw; }
    }

    public void RetireExactHeldEntry(MoveTree original, int index)
    {
        var q = _quarantine ?? throw new IOException("No quarantined source handles held.");
        if (_destination is null || index < 0 || index >= original.Entries.Length)
            throw new IOException("No independently held exact destination or source entry.");
        _mount.Recheck();
        CheckParent();
        RequireSourceNative(q);
        if (MatchSuffix(original, Prove(q)) != index)
            throw new IOException("The remaining held source entries are no longer exact.");
        RemoveHeldEntry(q, original.Entries[index]);
    }

    private static void RemoveHeldEntry(Snapshot snapshot, MoveFileIdentity expected)
    {
        string path = Local(snapshot.Path, expected.Name);
        if (expected.Directory)
        {
            if (!snapshot.Directories.TryGetValue(expected.Name, out var folder) ||
                ProveDirectory(folder, expected.Name) != expected || Directory.EnumerateFileSystemEntries(path).Any())
                throw new IOException("The exact nested folder is not verified empty.");
            SetDisposition(folder); // No recursive directory deletion.
            folder.Dispose();
            snapshot.Directories.Remove(expected.Name);
        }
        else
        {
            if (!snapshot.Files.TryGetValue(expected.Name, out var file) || ProveFile(file, expected.Name) != expected)
                throw new IOException("The specific file is no longer verified.");
            SetDisposition(file.SafeFileHandle);
            file.Dispose();
            snapshot.Files.Remove(expected.Name);
        }
        if (Exists(path)) throw new IOException("The exact entry is not confirmed absent.");
    }

    public void RetireEmptyHeldDirectory(MoveTree original)
    {
        var q = _quarantine ?? throw new IOException("No exact quarantine directory handle held.");
        _mount.Recheck();
        CheckParent();
        RequireSourceNative(q);
        if (q.Files.Count != 0 || q.Directories.Count != 0 || MatchSuffix(original, Prove(q)) != original.Entries.Length)
            throw new IOException("Quarantined directory is not independently confirmed empty.");
        SetDisposition(q.Directory); // Windows refuses a nonempty directory; no recursion.
        q.Dispose();
        _quarantine = null;
        if (Exists(q.Path) || Exists(_source))
            throw new IOException("The original path was not confirmed absent.");
    }

    private Snapshot Acquire(string path, bool exclusiveSource, bool folderDelete) =>
        MoveSharingRetry.Run(() => AcquireOnce(path, exclusiveSource, folderDelete));

    private static Snapshot AcquireOnce(string path, bool exclusiveSource, bool folderDelete)
    {
        ValidatePath(path);
        var directory = CopyGateException.MoveStep(CopyStage.MoveAcquire, ".",
            () => Open(path, ReadAttributes | (folderDelete ? Delete : 0), ShareReadWrite, directory: true));
        var snapshot = new Snapshot(path, directory);
        try
        {
            void Walk(string at, string prefix, SafeFileHandle held)
            {
                ValidateOrdinary(Metadata(held), true);
                ValidateStreams(held, true);
                foreach (var entry in Level(at, prefix))
                {
                    string relative = prefix + entry.Name;
                    string full = Path.Combine(at, entry.Name);
                    try
                    {
                        if (entry.Directory)
                        {
                            var child = Open(full, ReadAttributes | (folderDelete ? Delete : 0), ShareReadWrite, directory: true);
                            try { snapshot.Directories.Add(relative, child); }
                            catch { child.Dispose(); throw; }
                        }
                        else
                        {
                            var child = Open(full, Read | (exclusiveSource ? Delete : 0),
                                exclusiveSource ? 0 : ShareRead, directory: false);
                            try { snapshot.Files.Add(relative, new FileStream(child, FileAccess.Read)); }
                            catch { child.Dispose(); throw; }
                        }
                    }
                    catch (Exception error) when (CopyGateException.IsExpected(error))
                    {
                        throw CopyGateException.AtEntry(relative, error);
                    }
                    if (entry.Directory) Walk(full, relative + "/", snapshot.Directories[relative]);
                }
            }
            Walk(path, "", directory);
            return snapshot;
        }
        catch
        {
            // Never keep a partially acquired tree locked across retry attempts.
            snapshot.Dispose();
            throw;
        }
    }

    private static MoveTree Prove(Snapshot snapshot)
    {
        var root = Metadata(snapshot.Directory);
        string rootNative = Native(snapshot.Directory);
        var entries = new List<MoveFileIdentity>();
        void Walk(string at, string prefix, SafeFileHandle held)
        {
            ValidateOrdinary(Metadata(held), true);
            ValidateStreams(held, true);
            foreach (var entry in Level(at, prefix))
            {
                string relative = prefix + entry.Name;
                string expectedNative = rootNative + "\\" + relative.Replace('/', '\\');
                if (entry.Directory)
                {
                    if (!snapshot.Directories.TryGetValue(relative, out var child) ||
                        !string.Equals(Native(child), expectedNative, StringComparison.OrdinalIgnoreCase) ||
                        Metadata(child).Serial != root.Serial)
                        throw new IOException("A held folder is not bound to the exact selected tree.");
                    entries.Add(CopyGateException.MoveStep(CopyStage.MoveAcquire, relative, () => ProveDirectory(child, relative)));
                    Walk(Path.Combine(at, entry.Name), relative + "/", child);
                }
                else
                {
                    if (!snapshot.Files.TryGetValue(relative, out var file) ||
                        !string.Equals(Native(file.SafeFileHandle), expectedNative, StringComparison.OrdinalIgnoreCase) ||
                        Metadata(file.SafeFileHandle).Serial != root.Serial)
                        throw new IOException("A held file is not bound to the exact selected tree.");
                    entries.Add(CopyGateException.MoveStep(CopyStage.MoveAcquire, relative, () => ProveFile(file, relative)));
                }
            }
        }
        Walk(snapshot.Path, "", snapshot.Directory);
        if (entries.Count != snapshot.Files.Count + snapshot.Directories.Count)
            throw new IOException("The selected tree changed while its entries were held.");
        return new(root.Serial, Id(root), VerifiedFlatFolderMove.OrderForRetirement(entries).ToArray());
    }

    private static MoveFileIdentity ProveDirectory(SafeFileHandle directory, string relative)
    {
        var info = Metadata(directory);
        ValidateOrdinary(info, true);
        ValidateStreams(directory, true);
        // Directory dates can change as their already-verified children are retired.
        // Directories are matched by identity and path, and retired only when empty.
        return new(relative, Id(info), 0, 1, VerifiedFlatFolderMove.DirectoryDigest, Directory: true);
    }

    private static MoveFileIdentity ProveFile(FileStream file, string name)
    {
        var before = Metadata(file.SafeFileHandle);
        ValidateOrdinary(before, false); ValidateStreams(file.SafeFileHandle, false);
        file.Position = 0;
        long length = file.Length;
        string sha = Convert.ToHexString(SHA256.HashData(file));
        var after = Metadata(file.SafeFileHandle);
        if (before.Serial != after.Serial || Id(before) != Id(after) || before.Modified != after.Modified || length != file.Length)
            throw new IOException("Source contents changed while being observed.");
        return new(name, Id(after), length, DateTime.FromFileTimeUtc((long)after.Modified).Ticks, sha);
    }

    private static (string Name, bool Directory)[] Level(string path, string prefix = "")
    {
        var entries = new List<(string Name, bool Directory)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var full in Directory.EnumerateFileSystemEntries(path))
        {
            string name = Path.GetFileName(full);
            try
            {
                ValidatePath(full);
                var attributes = File.GetAttributes(full);
                if (!VerifiedFlatFolderMove.IsOrdinaryName(name) || !seen.Add(name) ||
                    (attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked, ambiguous, or unsupported entries cannot be moved.");
                entries.Add((name, (attributes & FileAttributes.Directory) != 0));
            }
            catch (Exception error) when (CopyGateException.IsExpected(error))
            {
                throw CopyGateException.AtEntry(prefix + name, error);
            }
        }
        return entries.ToArray();
    }

    private static string Local(string root, string relative)
    {
        if (!VerifiedFlatFolderMove.IsRelativeName(relative)) throw new IOException("Invalid relative move path.");
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        ValidatePath(path);
        return path;
    }

    private void CheckParent()
    {
        using var recheck = Open(_parent, ReadAttributes, ShareReadWrite, directory: true);
        var a = Metadata(_sourceParent); var b = Metadata(recheck);
        ValidateOrdinary(a, true); ValidateOrdinary(b, true);
        if (a.Serial != b.Serial || Id(a) != Id(b) || Native(_sourceParent) != Native(recheck))
            throw new IOException("Original source parent identity changed.");
    }

    private void RequireSourceNative(Snapshot snapshot)
    {
        if (!string.Equals(Native(snapshot.Directory), Native(_sourceParent) + "\\" + Path.GetFileName(snapshot.Path),
            StringComparison.OrdinalIgnoreCase))
            throw new IOException("The held source directory is not the expected original-parent child.");
    }

    private void VerifyDestinationNative(Snapshot snapshot)
    {
        _mount.Recheck();
        string expected = @"\Device\VeraCryptVolume" + _mount.Root[0] + "\\" + Path.GetFileName(snapshot.Path);
        if (!string.Equals(Native(snapshot.Directory), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The held destination directory is not on the exact verified NTFS mount.");
    }

    private void VerifyNativeRoot(SafeFileHandle handle)
    {
        _mount.Recheck();
        if (!string.Equals(Native(handle), @"\Device\VeraCryptVolume" + _mount.Root[0], StringComparison.OrdinalIgnoreCase))
            throw new IOException("The opened destination volume is not bound to the verified provider.");
    }

    // A partial stage may be the only surviving copy after an unrelated source change.
    // Keep the exact original pinned, including its files, until narrow stage cleanup ends.
    public void WithExactUnpublishedSource(MoveTree original, Guid operation, Action cleanup)
    {
        CheckParent();
        _mount.Recheck();
        if (Exists(_final) || Exists(Quarantine(operation)))
            throw new IOException("A vault copy or recovery folder exists. The partial stage was kept for review.");
        if (!Exists(_source))
        {
            CheckParent();
            _mount.Recheck();
            if (!Exists(_source) && !Exists(_final) && !Exists(Quarantine(operation)))
                throw new SourceChangedAfterCopyException();
            throw new IOException("The original location could not be verified.");
        }

        // Opening/proving can still fail on sharing, ACLs or an unsafe entry. Those are
        // not a positive finding of change; retain the active receipt and stage.
        using var source = Acquire(_source, exclusiveSource: true, folderDelete: false);
        RequireSourceNative(source);
        var observed = Prove(source);
        CheckParent();
        _mount.Recheck();
        if (Exists(_final) || Exists(Quarantine(operation)))
            throw new IOException("A vault copy or recovery folder exists. The partial stage was kept for review.");
        if (original.VolumeSerial != observed.VolumeSerial || original.FolderId != observed.FolderId ||
            !original.Entries.SequenceEqual(observed.Entries))
            throw new SourceChangedAfterCopyException();
        cleanup();
    }

    public bool HasPublishedOrQuarantinedCopy(Guid operation)
    {
        CheckParent();
        _mount.Recheck();
        return Exists(_final) || Exists(Quarantine(operation));
    }

    public string DestinationPath => _final;
    public string RecoveryPath(Guid operation) => Quarantine(operation);

    private string Quarantine(Guid operation)
    {
        if (operation == Guid.Empty) throw new IOException("Missing move identity.");
        string path = Path.Combine(_parent, "WinVal-Recovery-" + operation.ToString("N"));
        ValidatePath(path);
        return path;
    }

    private static int MatchSuffix(MoveTree original, MoveTree remaining)
    {
        int missing = original.Entries.Length - remaining.Entries.Length;
        if (original.VolumeSerial != remaining.VolumeSerial || original.FolderId != remaining.FolderId ||
            missing < 0 || !original.Entries.Skip(missing).SequenceEqual(remaining.Entries))
            throw new IOException("Remaining source entries do not exactly match the original journal.");
        return missing;
    }

    private static void VerifyExactTree(MoveTree expected, MoveTree current)
    {
        if (expected.VolumeSerial != current.VolumeSerial || expected.FolderId != current.FolderId)
            throw new IOException("Exact held folder identity changed.");
        for (int i = 0; i < Math.Max(expected.Entries.Length, current.Entries.Length); i++)
        {
            if (i < expected.Entries.Length && i < current.Entries.Length && expected.Entries[i] == current.Entries[i]) continue;
            string entry = i < expected.Entries.Length ? expected.Entries[i].Name : current.Entries[i].Name;
            throw CopyGateException.AtEntry(entry, new IOException("Exact held tree content changed."));
        }
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void ValidatePath(string path) => VerifiedFlatFolderMove.RequireLocalMovePath(path);

    private static SafeFileHandle Open(string path, uint rights, uint share, bool directory)
    {
        ValidatePath(path);
        var h = CreateFileW(path, rights, share, IntPtr.Zero, 3, 0x00200000u | (directory ? 0x02000000u : 0), IntPtr.Zero);
        if (!h.IsInvalid) return h;
        var code = Marshal.GetLastWin32Error();
        h.Dispose();
        throw new System.ComponentModel.Win32Exception(code);
    }

    private static Info Metadata(SafeFileHandle h)
    {
        if (!GetFileInformationByHandle(h, out var i)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return i;
    }

    private static void ValidateOrdinary(Info info, bool dir)
    {
        const uint directory = 0x10, ordinary = 0x20 | 0x80 | 0x2000;
        uint allow = ordinary | (dir ? directory : 0);
        if ((info.Attr & ~allow) != 0 || ((info.Attr & directory) != 0) != dir || !dir && info.Links != 1)
            throw new IOException("Only ordinary entries with no special attributes or additional links are accepted.");
    }

    private static void ValidateStreams(SafeFileHandle h, bool dir)
    {
        byte[] bytes = new byte[16384];
        if (!GetFileInformationByHandleEx(h, 7, bytes, (uint)bytes.Length))
        {
            int code = Marshal.GetLastWin32Error();
            if (dir && code == 38) return;
            throw new System.ComponentModel.Win32Exception(code);
        }
        int n = BitConverter.ToInt32(bytes, 4);
        if (dir && n == 0 && BitConverter.ToInt32(bytes, 0) == 0) return;
        if (dir || n <= 0 || n > 512 || n % 2 != 0 || BitConverter.ToInt32(bytes, 0) != 0 ||
            Encoding.Unicode.GetString(bytes, 24, n) != "::$DATA")
            throw new IOException("Only the unnamed data stream of an ordinary file is supported.");
    }

    private static ulong Id(Info h) => ((ulong)h.IndexHigh << 32) | h.IndexLow;

    private static string Native(SafeFileHandle h)
    {
        var path = new StringBuilder(1024);
        uint result = GetFinalPathNameByHandleW(h, path, 1024, 2 | 8);
        if (result == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if (result >= 1024) throw new IOException("Native path too long.");
        return path.ToString().TrimEnd('\\');
    }

    private static void Rename(SafeFileHandle h, string to)
    {
        byte[] name = Encoding.Unicode.GetBytes(to + "\0");
        byte[] value = new byte[20 + name.Length];
        BitConverter.GetBytes(name.Length - 2).CopyTo(value, 16);
        name.CopyTo(value, 20);
        if (!SetFileInformationByHandle(h, 3, value, (uint)value.Length))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    private static void SetDisposition(SafeFileHandle h)
    {
        if (!SetFileInformationByHandle(h, 4, [1], 1))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose() { _quarantine?.Dispose(); _destination?.Dispose(); _sourceParent.Dispose(); }

    private sealed class Snapshot(string path, SafeFileHandle directory) : IDisposable
    {
        public string Path { get; } = path;
        public SafeFileHandle Directory { get; } = directory;
        public Dictionary<string, FileStream> Files { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, SafeFileHandle> Directories { get; } = new(StringComparer.Ordinal);
        public void Dispose()
        {
            foreach (var file in Files.Values) file.Dispose();
            Files.Clear();
            foreach (var dir in Directories.Values.Reverse()) dir.Dispose();
            Directories.Clear();
            Directory.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Info
    {
        public uint Attr; public ulong Created, Accessed, Modified;
        public uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint rights, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out Info i);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int kind, [Out] byte[] data, uint n);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle h, int kind, [In] byte[] data, uint n);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder path, uint length, uint flags);
}
