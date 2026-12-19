namespace WinVal.VaultOnly;

public sealed class SourceChangedAfterCopyException() :
    IOException("This folder changed after the copy started. Add it again.") { }

/// <summary>The same refusal/reopen/rollback decision path used by MainForm and the tests.</summary>
public static class MoveRunOrchestrator
{
    public static void ClearUnpublishedRefusal(IFlatMoveJournal journal, Action clearInterruptedStaging,
        Func<bool> hasPublishedOrQuarantinedCopy, Action clearResolved)
    {
        var state = journal.Read();
        if (state?.Phase == FolderMovePhase.CopyIntent) clearInterruptedStaging();
        if ((state is null || state.Phase == FolderMovePhase.CopyIntent) && !hasPublishedOrQuarantinedCopy())
            clearResolved();
    }

    public static FolderMoveOutcome Run(IFlatMoveBoundary forward, IVerifiedMoveRollbackBoundary rollback,
        IFlatMoveJournal journal, Guid operation, bool existing, Action clearInterruptedStaging,
        Action clearResolved, Action cleanRefused, Func<bool> finishVerifiedRollback, Action archiveChangedCopy,
        Action<CopyGateException>? reportRefusal = null)
    {
        FolderMoveOutcome ArchiveChanged()
        {
            archiveChangedCopy();
            return FolderMoveOutcome.SourceChangedAfterCopy;
        }
        FolderMoveOutcome? TryRollback()
        {
            if (!VerifiedMoveRollback.Execute(rollback, journal)) return null;
            return finishVerifiedRollback() ? FolderMoveOutcome.RolledBackClean : FolderMoveOutcome.RolledBack;
        }

        if (existing && CopyGateException.MoveStep(CopyStage.MoveJournalRead, "movejournal.json", journal.Read)
            is FolderMoveState previous)
        {
            if (VerifiedMoveRollback.IsRollbackPhase(previous.Phase))
                return TryRollback() ?? FolderMoveOutcome.ReviewRequired;
            if (previous.Phase == FolderMovePhase.CopyIntent)
            {
                try { clearInterruptedStaging(); }
                catch (SourceChangedAfterCopyException) { return ArchiveChanged(); }
            }
        }
        var move = new VerifiedFlatFolderMove(forward, journal);
        FolderMoveOutcome outcome;
        try { outcome = move.Execute(operation, userConfirmed: true); }
        catch (Exception ex) when (CopyGateException.IsExpected(ex))
        {
            try
            {
                var recovered = TryRollback();
                if (recovered is not null)
                {
                    reportRefusal?.Invoke(CopyGateException.Move(CopyStage.MoveOverall, ".", ex));
                    return recovered.Value;
                }
                cleanRefused();
            }
            catch (SourceChangedAfterCopyException) { return ArchiveChanged(); }
            catch (Exception recovery) when (CopyGateException.IsExpected(recovery))
            {
                throw CopyGateException.Move(CopyStage.MoveOverall, ".", ex)
                    .WithRecovery("Recovery could not be fully verified. " +
                        CopyGateException.Move(CopyStage.MoveCleanup, ".", recovery).Explain());
            }
            throw;
        }
        if (outcome is FolderMoveOutcome.Moved or FolderMoveOutcome.Recovered)
            CopyGateException.MoveStep(CopyStage.MoveCleanup, "movejournal.json", clearResolved);
        else
        {
            if (move.Refusal is not null) reportRefusal?.Invoke(move.Refusal);
            var recovered = TryRollback();
            if (recovered is not null) return recovered.Value;
            try { cleanRefused(); }
            catch (SourceChangedAfterCopyException) { return ArchiveChanged(); }
        }
        return outcome;
    }
}
