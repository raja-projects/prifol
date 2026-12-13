namespace WinVal.Shared;

/// <summary>Limits a panel's close operation to a mount it actually started.</summary>
public sealed class VaultCloseGuard
{
    private bool _mountedHere;

    public void RecordSuccessfulMount() => _mountedHere = true;

    public bool TryClose(Func<bool> isMounted, Func<bool> tryDismount)
    {
        if (!_mountedHere) return true;
        if (isMounted() && (!tryDismount() || isMounted())) return false;
        _mountedHere = false;
        return true;
    }
}
