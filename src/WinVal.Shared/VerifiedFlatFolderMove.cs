namespace WinVal.VaultOnly;

public enum FolderMovePhase { CopyIntent, CopyProved, RenameIntent, Quarantined, Retiring, FolderRetireIntent, Complete }

public sealed record MoveFileIdentity(string Name, ulong FileId, long Size, long ModifiedUtcTicks, string Sha256);
public sealed record MoveTree(uint VolumeSerial, ulong FolderId, MoveFileIdentity[] Entries);
public sealed record FolderMoveState(int Version, Guid Operation, FolderMovePhase Phase,
    MoveTree Original, MoveTree? Destination, int ConfirmedRetired, bool PendingEntry);

public enum TreeLocation { Original, Quarantine, Absent, Ambiguous }
public sealed record MoveWitness(TreeLocation Location, int MissingPrefix);
public interface IFlatMoveJournal
{
    FolderMoveState? Read();
    void Flush(FolderMoveState evidence);
}

// Implementations must refuse absent native identity, ineligible streams/links/attributes and unsafe locks.
public interface IFlatMoveBoundary : IDisposable
{
    MoveTree ReadExclusiveOrdinaryFlatSource();
    MoveTree CopyAndHoldDestination(MoveTree original);
    void HoldAndRecheckDestination(MoveTree destination);
    MoveWitness ReconcileSource(MoveTree original, Guid operation);
    void RenameToQuarantine(MoveTree original, Guid operation);
    void HoldVerifiedQuarantine(MoveTree original, Guid operation, int missingPrefix);
    void RetireExactHeldEntry(MoveTree original, int index);
    void RetireEmptyHeldDirectory(MoveTree original);
}

public enum FolderMoveOutcome { Moved, Recovered, ReviewRequired }

public sealed class VerifiedFlatFolderMove(IFlatMoveBoundary boundary, IFlatMoveJournal journal)
{
    public const int MaxEntries = 64;
    public FolderMoveOutcome Execute(Guid operation, bool userConfirmed)
    {
        if (!userConfirmed || operation == Guid.Empty) throw new InvalidOperationException("Explicit move confirmation is required.");
        FolderMoveState? state = journal.Read();
        bool resume = state is not null;
        if (state is null)
        {
            var original = boundary.ReadExclusiveOrdinaryFlatSource();
            ValidateTree(original);
            state = new(1, operation, FolderMovePhase.CopyIntent, original, null, 0, false);
            journal.Flush(state);
        }
        if (state.Version != 1 || state.Operation != operation || !Enum.IsDefined(state.Phase))
            return FolderMoveOutcome.ReviewRequired;
        if (state.Phase == FolderMovePhase.CopyIntent)
        {
            // A destination not yet proved by the journal is never adopted automatically.
            // Retry a partial copy only if the original is still exact and there is no published copy.
            if (state.Destination is not null || state.ConfirmedRetired != 0 || state.PendingEntry)
                return FolderMoveOutcome.ReviewRequired;
            if (resume)
            {
                var current = boundary.ReadExclusiveOrdinaryFlatSource();
                if (current.VolumeSerial != state.Original.VolumeSerial || current.FolderId != state.Original.FolderId ||
                    !current.Entries.SequenceEqual(state.Original.Entries) ||
                    boundary.ReconcileSource(state.Original, operation) != new MoveWitness(TreeLocation.Original, 0))
                    return FolderMoveOutcome.ReviewRequired;
            }
            var destination = boundary.CopyAndHoldDestination(state.Original);
            VerifyCopy(state.Original, destination);
            state = state with { Phase = FolderMovePhase.CopyProved, Destination = destination };
            journal.Flush(state);
        }
        else
        {
            if (state.Destination is null) return FolderMoveOutcome.ReviewRequired;
            VerifyCopy(state.Original, state.Destination);
        }
        if (state.ConfirmedRetired < 0 || state.ConfirmedRetired > state.Original.Entries.Length ||
            state.PendingEntry && (state.Phase != FolderMovePhase.Retiring || state.ConfirmedRetired == state.Original.Entries.Length))
            return FolderMoveOutcome.ReviewRequired;

        MoveTree copy = state.Destination!;
        boundary.HoldAndRecheckDestination(copy);
        var witness = boundary.ReconcileSource(state.Original, operation);
        if (state.Phase == FolderMovePhase.Complete)
            return witness.Location == TreeLocation.Absent && state.ConfirmedRetired == state.Original.Entries.Length
                ? FolderMoveOutcome.Recovered : FolderMoveOutcome.ReviewRequired;

        if (witness.Location == TreeLocation.Original)
        {
            if (state.Phase > FolderMovePhase.RenameIntent || witness.MissingPrefix != 0)
                return FolderMoveOutcome.ReviewRequired;
            state = state with { Phase = FolderMovePhase.RenameIntent };
            journal.Flush(state);
            boundary.HoldAndRecheckDestination(copy);
            boundary.RenameToQuarantine(state.Original, operation);
            state = state with { Phase = FolderMovePhase.Quarantined };
            journal.Flush(state);
            witness = boundary.ReconcileSource(state.Original, operation);
        }
        if (witness.Location == TreeLocation.Absent)
        {
            if (state.Phase != FolderMovePhase.FolderRetireIntent ||
                state.ConfirmedRetired != state.Original.Entries.Length || state.PendingEntry)
                return FolderMoveOutcome.ReviewRequired;
            return Complete(state, copy, resume);
        }
        if (witness.Location != TreeLocation.Quarantine || state.Phase < FolderMovePhase.RenameIntent)
            return FolderMoveOutcome.ReviewRequired;
        int maxRecoverable = state.ConfirmedRetired + (state.PendingEntry ? 1 : 0);
        if (witness.MissingPrefix < state.ConfirmedRetired || witness.MissingPrefix > maxRecoverable)
            return FolderMoveOutcome.ReviewRequired;
        int count = state.Original.Entries.Length;
        boundary.HoldVerifiedQuarantine(state.Original, operation, witness.MissingPrefix);
        int start = witness.MissingPrefix;
        if (start != state.ConfirmedRetired)
        {
            state = state with { ConfirmedRetired = start, PendingEntry = false };
            journal.Flush(state);
        }
        for (int i = start; i < count; i++)
        {
            state = state with { Phase = FolderMovePhase.Retiring, PendingEntry = true, ConfirmedRetired = i };
            journal.Flush(state);
            boundary.HoldAndRecheckDestination(copy);
            boundary.RetireExactHeldEntry(state.Original, i);
            witness = boundary.ReconcileSource(state.Original, operation);
            if (witness.Location != TreeLocation.Quarantine || witness.MissingPrefix != i + 1)
                return FolderMoveOutcome.ReviewRequired;
            state = state with { PendingEntry = false, ConfirmedRetired = i + 1 };
            journal.Flush(state);
        }
        state = state with { Phase = FolderMovePhase.FolderRetireIntent, PendingEntry = false };
        journal.Flush(state);
        boundary.HoldAndRecheckDestination(copy);
        boundary.RetireEmptyHeldDirectory(state.Original);
        if (boundary.ReconcileSource(state.Original, operation).Location != TreeLocation.Absent)
            return FolderMoveOutcome.ReviewRequired;
        return Complete(state, copy, resume);
    }

    private FolderMoveOutcome Complete(FolderMoveState state, MoveTree copy, bool resume)
    {
        boundary.HoldAndRecheckDestination(copy);
        journal.Flush(state with { Phase = FolderMovePhase.Complete });
        return resume ? FolderMoveOutcome.Recovered : FolderMoveOutcome.Moved;
    }

    public static void VerifyCopy(MoveTree original, MoveTree destination)
    {
        ValidateTree(original); ValidateTree(destination);
        if (original.VolumeSerial == destination.VolumeSerial ||
            original.Entries.Length != destination.Entries.Length)
            throw new IOException("Separate volumes/complete file list not confirmed.");
        for (int i = 0; i < original.Entries.Length; i++)
        {
            var a = original.Entries[i]; var b = destination.Entries[i];
            if (a.Name != b.Name || a.Size != b.Size || a.ModifiedUtcTicks != b.ModifiedUtcTicks ||
                !string.Equals(a.Sha256, b.Sha256, StringComparison.Ordinal))
                throw new IOException("Exact file name, timestamp, size and SHA-256 did not match.");
        }
    }

    public static void ValidateTree(MoveTree tree)
    {
        if (tree.VolumeSerial == 0 || tree.FolderId == 0 || tree.Entries.Length is < 1 or > MaxEntries)
            throw new IOException("Tree identity or eligible file count was not established.");
        if (tree.Entries.Select(e => e.FileId).Distinct().Count() != tree.Entries.Length ||
            tree.Entries.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tree.Entries.Length ||
            !tree.Entries.Select(e => e.Name).SequenceEqual(tree.Entries.Select(e => e.Name).Order(StringComparer.Ordinal)))
            throw new IOException("Entries were not ordinary, unique and in exact canonical order.");
        foreach (var f in tree.Entries)
        {
            if (!IsOrdinaryName(f.Name) || f.FileId == 0 || f.Size < 0 ||
                f.ModifiedUtcTicks <= 0 || f.ModifiedUtcTicks > DateTime.MaxValue.Ticks ||
                f.Sha256.Length != 64 || !f.Sha256.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
                throw new IOException("An entry is not supported by the verified flat move.");
        }
    }

    public static bool IsOrdinaryName(string value)
    {
        if (value.Length is < 1 or > 100 || value.StartsWith('.') || value.StartsWith(' ') ||
            value.EndsWith('.') || value.EndsWith(' ') || value.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not ('.' or '-' or '_' or ' ')))
            return false;
        string first = value.Split('.')[0].TrimEnd().ToUpperInvariant();
        return first is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(first.Length == 4 && (first.StartsWith("COM", StringComparison.Ordinal) || first.StartsWith("LPT", StringComparison.Ordinal))
              && first[3] is >= '0' and <= '9');
    }
}
