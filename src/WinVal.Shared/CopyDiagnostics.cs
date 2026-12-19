namespace WinVal.VaultOnly;

public enum CopyStage
{
    SourceLocation, SourcePreflight, ProviderIdentity, MountRootAttributes, MountRootOpen,
    MountRootResolve, MountRootMismatch, CopyStageSetup, CopyTransfer, StageVerification,
    CopyPromotion, PostCopyVerification, NtfsRequired, Unknown,
    MovePreflight, MoveSourceRead, MoveResumeSourceRead, MoveAcquire, MoveJournalRead, MoveJournalFlush,
    MoveReconcileSource, MoveRenameToQuarantine, MoveHoldQuarantine, MoveRetireEntry, MoveRetireFolder,
    MoveCleanup, MoveOverall
}

public sealed class CopyGateException : IOException
{
    public CopyStage Stage { get; }
    public int? NativeCode { get; }
    public CopyGateException(CopyStage stage, int? nativeCode = null) : base("Verified copy was refused.")
    {
        Stage = stage;
        NativeCode = nativeCode is >= 0 and <= 65535 ? nativeCode : null;
    }

    public string? RelativePath { get; }
    private readonly string? _recovery;

    private CopyGateException(CopyStage stage, string relativePath, int? nativeCode, string? recovery = null)
        : base($"[{stage}] Add folder stopped at '{relativePath}' (Win32 error: {nativeCode?.ToString() ?? "none reported"})." +
            (nativeCode is 32 or 33 ? " A file is in use or locked." : "") +
            (recovery is null ? "" : " " + recovery))
    {
        Stage = stage;
        RelativePath = relativePath;
        NativeCode = nativeCode;
        _recovery = recovery;
    }

    public string Explain() => RelativePath is null ? Format(Stage, NativeCode) : Message;

    public static int? WindowsError(Exception error)
    {
        if (error is CopyGateException gate) return gate.NativeCode;
        if (error is System.ComponentModel.Win32Exception native) return native.NativeErrorCode;
        uint hr = unchecked((uint)error.HResult);
        return (hr & 0xFFFF0000) == 0x80070000 ? (int)(hr & 0xFFFF) : null;
    }

    public static CopyGateException Move(CopyStage stage, string fallbackPath, Exception error)
    {
        if (error is CopyGateException gate && gate.RelativePath is not null && gate.Stage != CopyStage.MoveAcquire)
            return gate;
        string path = (error as CopyGateException)?.RelativePath ?? fallbackPath;
        // Do not include arbitrary exception messages, absolute paths, or file contents.
        return new CopyGateException(stage, SafePath(path), WindowsError(error));
    }

    internal static CopyGateException AtEntry(string relativePath, Exception error, CopyStage stage = CopyStage.MoveAcquire) =>
        new(stage, SafePath(relativePath), WindowsError(error));

    internal static CopyGateException Unverified(CopyStage stage, string path) =>
        new(stage, SafePath(path), null, "The expected state did not match the verified record.");

    internal CopyGateException WithRecovery(string recovery) =>
        new(Stage, RelativePath ?? ".", NativeCode, _recovery is null ? recovery : _recovery + " " + recovery);

    private static string SafePath(string path)
    {
        path = path.Replace('\\', '/');
        return VerifiedFlatFolderMove.IsRelativeName(path) ? path : ".";
    }

    public static T MoveStep<T>(CopyStage stage, string path, Func<T> work)
    {
        try { return work(); }
        catch (Exception error) when (IsExpected(error)) { throw Move(stage, path, error); }
    }

    public static void MoveStep(CopyStage stage, string path, Action work) =>
        MoveStep(stage, path, () => { work(); return true; });
    public static string Format(CopyStage stage, int? nativeCode = null)
    {
        string reason = stage switch
        {
            CopyStage.SourceLocation => "Source location: choose an ordinary local folder that is separate from the vault.",
            CopyStage.SourcePreflight => "Source preflight: the folder could not be read, or it was not an eligible ordinary local folder.",
            CopyStage.ProviderIdentity => "Provider identity: fresh verification did not confirm this exact mounted vault.",
            CopyStage.MountRootAttributes => "Windows mount root: the drive root was unavailable, redirected, or its attributes could not be read.",
            CopyStage.MountRootOpen => "Windows mount root: the root could not be held open.",
            CopyStage.MountRootResolve => "Windows mount root: Windows could not report the held root's native device.",
            CopyStage.MountRootMismatch => "Windows mount root: its native device did not match the approved provider.",
            CopyStage.CopyStageSetup => "Copy preflight: the destination name, free space, or scratch stage could not be verified.",
            CopyStage.CopyTransfer => "Copy transfer: a file or folder could not be read, written, or flushed.",
            CopyStage.StageVerification => "Staged copy verification: the source or staged files did not match.",
            CopyStage.CopyPromotion => "Copy commit: the verified stage could not be moved into its final folder.",
            CopyStage.NtfsRequired => "NTFS required: the verified vault is not mounted as NTFS.",
            CopyStage.PostCopyVerification => "Final verification: the committed copy or source could not be reverified.",
            _ => "Copy verification: the operation stopped for an unclassified reason."
        };
        string code = nativeCode is >= 1 and <= 65535 ? $" (Windows code {nativeCode})" : "";
        return $"[{stage}] {reason}{code} No original source was removed.";
    }

    public static bool IsExpected(Exception e) => e is IOException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or NotSupportedException or OverflowException
        or System.Security.SecurityException or System.ComponentModel.Win32Exception;

    public static T Run<T>(CopyStage stage, Func<T> work)
    {
        try { return work(); }
        catch (CopyGateException) { throw; }
        catch (Exception e) when (IsExpected(e)) { throw new CopyGateException(stage, WindowsError(e)); }
    }
}

// Use only for native tree handle acquisition and durable journal replacement. The callback
// must unwind/dispose all handles it opened before propagating a failure to this loop.
public static class MoveSharingRetry
{
    public static T Run<T>(Func<T> attempt, Action<TimeSpan>? wait = null, Action? beforeAttempt = null)
    {
        wait ??= Thread.Sleep;
        for (int number = 1; ; number++)
        {
            beforeAttempt?.Invoke();
            try { return attempt(); }
            catch (Exception e) when (number < 5 && CopyGateException.WindowsError(e) is 32 or 33)
            {
                wait(TimeSpan.FromMilliseconds(500));
            }
        }
    }
}

