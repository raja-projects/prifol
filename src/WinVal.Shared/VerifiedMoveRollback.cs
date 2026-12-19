namespace WinVal.VaultOnly;

public sealed record RollbackStageIdentity(string Name, uint VolumeSerial, ulong FolderId);
public sealed record VaultRollbackCleanup(int Retired, bool Pending, bool FolderIntent, bool Complete);
public sealed record MoveRollbackEvidence(FolderMovePhase ForwardPhase, int MissingPrefix, RollbackStageIdentity[] Stages, MoveTree? Ready);

public interface IVerifiedMoveRollbackBoundary
{
    bool TryRestoreUnretired(MoveTree original, Guid operation);
    int ObserveRollbackPrefix(FolderMoveState state);
    RollbackStageIdentity ReserveRollbackStage(MoveTree original);
    MoveTree? InspectCompleteRollbackStage(MoveTree original, RollbackStageIdentity stage);
    MoveTree ReconstructRollbackStage(FolderMoveState state, RollbackStageIdentity stage);
    void PublishVerifiedRollback(FolderMoveState state);
    void VerifyOriginalAfterRollback(FolderMoveState state);
}

public static class VerifiedMoveRollback
{
    public static bool IsRollbackPhase(FolderMovePhase phase) =>
        phase is FolderMovePhase.RollbackIntent or FolderMovePhase.RollbackProved or FolderMovePhase.RolledBack;

    public static int PhaseOrder(FolderMovePhase phase) => phase switch
    {
        FolderMovePhase.RollbackIntent => 7,
        FolderMovePhase.RollbackProved => 8,
        FolderMovePhase.RolledBack => 9,
        _ => (int)phase
    };

    public static bool Execute(IVerifiedMoveRollbackBoundary boundary, IFlatMoveJournal journal)
    {
        var state = journal.Read();
        if (state is null) return false;
        if (state.Phase == FolderMovePhase.RolledBack)
        {
            boundary.VerifyOriginalAfterRollback(state);
            return true;
        }
        if (!IsRollbackPhase(state.Phase))
        {
            if (state.Phase is not (FolderMovePhase.CopyProved or FolderMovePhase.RenameIntent or FolderMovePhase.Quarantined or
                FolderMovePhase.Retiring or FolderMovePhase.FolderRetireIntent) || state.Destination is null)
                return false;
            // CopyProved precedes the rename intent. Only clean the duplicate if the
            // exact original is still at its original name; don't infer a quarantine.
            if (state.Phase == FolderMovePhase.CopyProved &&
                (boundary is not IFlatMoveBoundary forward ||
                 forward.ReconcileSource(state.Original, state.Operation) != new MoveWitness(TreeLocation.Original, 0)))
                return false;
            if (state.ConfirmedRetired == 0 && boundary.TryRestoreUnretired(state.Original, state.Operation))
            {
                state = state with { Phase = FolderMovePhase.RolledBack, PendingEntry = false };
                boundary.VerifyOriginalAfterRollback(state);
                journal.Flush(state);
                return true;
            }
            if (state.Phase == FolderMovePhase.CopyProved) return false;
            int missing = boundary.ObserveRollbackPrefix(state);
            if (missing < 0) return false;
            state = state with { Phase = FolderMovePhase.RollbackIntent,
                Rollback = new(state.Phase, missing, [], null) };
            journal.Flush(state);
        }

        ValidateEvidence(state);
        if (state.Phase == FolderMovePhase.RollbackIntent)
        {
            var evidence = state.Rollback!;
            var existing = evidence.Stages.LastOrDefault();
            MoveTree? ready = existing is null ? null : boundary.InspectCompleteRollbackStage(state.Original, existing);
            if (ready is null)
            {
                // An interrupted partial sibling is never overwritten. Allocate a create-new
                // sibling and bind its actual identity durably before writing user bytes.
                var stage = boundary.ReserveRollbackStage(state.Original);
                state = state with { Rollback = evidence with { Stages = [.. evidence.Stages, stage] } };
                journal.Flush(state);
                ready = boundary.ReconstructRollbackStage(state, stage);
            }
            VerifiedFlatFolderMove.VerifyRestoredTree(state.Original, ready);
            state = state with { Phase = FolderMovePhase.RollbackProved, Rollback = state.Rollback! with { Ready = ready } };
            ValidateEvidence(state);
            journal.Flush(state);
        }

        // Publication handles both cuts: stage still at its work name, or the exact
        // stage identity already at the original name after the no-overwrite rename.
        boundary.PublishVerifiedRollback(state);
        boundary.VerifyOriginalAfterRollback(state);
        state = state with { Phase = FolderMovePhase.RolledBack, PendingEntry = false };
        journal.Flush(state);
        boundary.VerifyOriginalAfterRollback(state);
        return true;
    }

    public static void ValidateEvidence(FolderMoveState state)
    {
        if (!Enum.IsDefined(state.Phase)) throw new IOException("Unknown move phase.");
        if (state.VaultCleanup is VaultRollbackCleanup v &&
            (state.Phase != FolderMovePhase.RolledBack || state.Rollback is not null || state.Destination is null ||
             v.Retired < 0 || v.Retired > state.Destination.Entries.Length ||
             v.Pending && (v.FolderIntent || v.Retired == state.Destination.Entries.Length) ||
             v.FolderIntent && v.Retired != state.Destination.Entries.Length || v.Complete && !v.FolderIntent))
            throw new IOException("Invalid vault duplicate cleanup evidence.");
        var e = state.Rollback;
        if (e is null)
        {
            if (state.Phase is FolderMovePhase.RollbackIntent or FolderMovePhase.RollbackProved)
                throw new IOException("Missing rollback evidence.");
            return;
        }
        if (!IsRollbackPhase(state.Phase) || state.Destination is null || e.Stages is null ||
            e.ForwardPhase is not (FolderMovePhase.RenameIntent or FolderMovePhase.Quarantined or
                FolderMovePhase.Retiring or FolderMovePhase.FolderRetireIntent) ||
            e.MissingPrefix < state.ConfirmedRetired || e.MissingPrefix > state.Original.Entries.Length ||
            e.MissingPrefix > state.ConfirmedRetired + (state.PendingEntry || state.Phase == FolderMovePhase.RolledBack ? 1 : 0) ||
            e.Stages.Any(s => s is null || !IsOwnedStageName(s.Name) || s.VolumeSerial != state.Original.VolumeSerial || s.FolderId == 0) ||
            e.Stages.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != e.Stages.Length ||
            e.Stages.Select(s => s.FolderId).Distinct().Count() != e.Stages.Length)
            throw new IOException("Invalid rollback evidence.");
        if (state.Phase == FolderMovePhase.RollbackIntent)
        {
            if (e.Ready is not null) throw new IOException("A rollback attempt purported to skip verification.");
        }
        else
        {
            if (e.Ready is null || e.Stages.Length == 0 || e.Stages[^1].FolderId != e.Ready.FolderId)
                throw new IOException("Missing exact reconstructed tree identity.");
            VerifiedFlatFolderMove.VerifyRestoredTree(state.Original, e.Ready);
        }
    }

    public static bool IsOwnedStageName(string? name) => name is not null &&
        name.StartsWith("WinVal-RB-", StringComparison.Ordinal) &&
        Guid.TryParseExact(name[10..], "N", out var id) && id != Guid.Empty && name[10..] == id.ToString("N");
}
