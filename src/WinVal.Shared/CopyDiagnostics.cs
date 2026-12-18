namespace WinVal.VaultOnly;

public enum CopyStage
{
    SourceLocation, SourcePreflight, ProviderIdentity, MountRootAttributes, MountRootOpen,
    MountRootResolve, MountRootMismatch, CopyStageSetup, CopyTransfer, StageVerification,
    CopyPromotion, PostCopyVerification, NtfsRequired, Unknown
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

    public string Explain() => Format(Stage, NativeCode);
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
        catch (Exception e) when (IsExpected(e)) { throw new CopyGateException(stage); }
    }
}

