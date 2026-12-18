using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinVal.VaultOnly;

public sealed class MountedRootLease : IDisposable, IVerifiedVaultLease
{
    private readonly SafeFileHandle _heldRoot;
    private readonly Func<VaultObservation> _observe;
    private readonly char _letter;
    private readonly string _nativeRoot;
    public string Root { get; }

    public MountedRootLease(Func<VaultObservation> observe)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        _observe = observe;
        var proof = CopyGateException.Run(CopyStage.ProviderIdentity, _observe);
        if (proof.Status != VaultStatus.Unlocked || proof.Letter is null or < 'D' or > 'Z')
            throw new CopyGateException(CopyStage.ProviderIdentity);
        _letter = proof.Letter.Value;
        Root = _letter + @":\";
        _nativeRoot = @"\Device\VeraCryptVolume" + _letter;
        _heldRoot = OpenRoot();
        try { Recheck(); }
        catch { _heldRoot.Dispose(); throw; }
    }

    public void Recheck()
    {
        if (_heldRoot.IsClosed) throw new ObjectDisposedException(nameof(MountedRootLease));
        var obs = CopyGateException.Run(CopyStage.ProviderIdentity, _observe);
        if (obs.Status != VaultStatus.Unlocked || obs.Letter != _letter)
            throw new CopyGateException(CopyStage.ProviderIdentity);
        CheckNativeRoot(_heldRoot);
        using var current = OpenRoot();
        CheckNativeRoot(current);
    }

    private SafeFileHandle OpenRoot()
    {
        if ((CopyGateException.Run(CopyStage.MountRootAttributes, () => File.GetAttributes(Root)) & FileAttributes.ReparsePoint) != 0)
            throw new CopyGateException(CopyStage.MountRootAttributes);
        const uint ReadAttributes = 0x80, ReadWriteShare = 3, OpenExisting = 3;
        const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        var h = CreateFileW(Root, ReadAttributes, ReadWriteShare, IntPtr.Zero, OpenExisting,
            BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (h.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            h.Dispose();
            throw new CopyGateException(CopyStage.MountRootOpen, error);
        }
        return h;
    }

    private void CheckNativeRoot(SafeFileHandle h)
    {
        const uint VolumeNameNt = 2, FileNameOpened = 8;
        var name = new StringBuilder(1024);
        uint n = GetFinalPathNameByHandleW(h, name, 1024, VolumeNameNt | FileNameOpened);
        if (n == 0) throw new CopyGateException(CopyStage.MountRootResolve, Marshal.GetLastWin32Error());
        if (n >= 1024) throw new CopyGateException(CopyStage.MountRootResolve);
        if (!string.Equals(name.ToString().TrimEnd('\\'), _nativeRoot, StringComparison.OrdinalIgnoreCase))
            throw new CopyGateException(CopyStage.MountRootMismatch);
    }

    public void Dispose() => _heldRoot.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
}



