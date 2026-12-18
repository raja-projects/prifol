namespace WinVal.VaultOnly;

public sealed class SourceChangedAfterCopyException() :
    IOException("This folder changed after the copy started. Add it again.") { }

/// <summary>The same refusal/reopen/rollback decision path used by MainForm and the tests.</summary>
public static class MoveRunOrchestrator
{
    public static FolderMoveOutcome Run(IFlatMoveBoundary forward, IVerifiedMoveRollbackBoundary rollback,
        IFlatMoveJournal journal, Guid operation, bool existing, Action clearInterruptedStaging,
        Action clearResolved, Action cleanRefused, Func<bool> finishVerifiedRollback, Action archiveChangedCopy)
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

        if (existing && journal.Read() is FolderMoveState previous)
        {
            if (VerifiedMoveRollback.IsRollbackPhase(previous.Phase))
                return TryRollback() ?? FolderMoveOutcome.ReviewRequired;
            if (previous.Phase == FolderMovePhase.CopyIntent)
            {
                try { clearInterruptedStaging(); }
                catch (SourceChangedAfterCopyException) { return ArchiveChanged(); }
            }
        }
        FolderMoveOutcome outcome;
        try { outcome = new VerifiedFlatFolderMove(forward, journal).Execute(operation, userConfirmed: true); }
        catch (Exception ex) when (CopyGateException.IsExpected(ex))
        {
            try
            {
                var recovered = TryRollback();
                if (recovered is not null) return recovered.Value;
                cleanRefused();
            }
            catch (SourceChangedAfterCopyException) { return ArchiveChanged(); }
            catch (Exception recovery) when (CopyGateException.IsExpected(recovery))
            {
                throw new IOException(ex.Message + " Recovery stopped safely: " + recovery.Message, ex);
            }
            throw;
        }
        if (outcome is FolderMoveOutcome.Moved or FolderMoveOutcome.Recovered) clearResolved();
        else
        {
            var recovered = TryRollback();
            if (recovered is not null) return recovered.Value;
            try { cleanRefused(); }
            catch (SourceChangedAfterCopyException) { return ArchiveChanged(); }
        }
        return outcome;
    }
}
