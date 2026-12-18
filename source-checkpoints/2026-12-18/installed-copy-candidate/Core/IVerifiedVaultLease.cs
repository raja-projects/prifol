namespace WinVal.VaultOnly;
public interface IVerifiedVaultLease
{
    string Root { get; }
    void Recheck();
}
