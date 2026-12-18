using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace WinVal.VaultOnly;

/// <summary>Private native journal boundary. Stores work only under the held encrypted root.</summary>
public sealed class EncryptedFlatMoveJournal : IFlatMoveJournal, IDisposable
{
    private readonly MountedRootLease _mount;
    private readonly string _operationDirectory, _source;
    private readonly Guid _operation;
    private readonly SafeFileHandle _directory;
    private readonly FileStream _singleWriter;
    private readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12,
    };
    private sealed record Envelope(string Source, FolderMoveState State);
    private string JournalPath => Path.Combine(_operationDirectory, "movejournal.json");

    public EncryptedFlatMoveJournal(MountedRootLease mount, string source, Guid operation, bool existing)
    {
        if (!OperatingSystem.IsWindows() || operation == Guid.Empty) throw new ArgumentException("Verified operation and Windows required.");
        _mount = mount; _source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)); _operation = operation;
        if (_source.Length >= 260 || StatusProof.Normalize(_source) != _source)
            throw new IOException("The move source cannot be bound to this journal.");
        string root = Path.Combine(mount.Root, "WinVal-Move-Journal");
        mount.Recheck();
        if (!Directory.Exists(root) && !CreateDirectoryW(root, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        RequireOrdinaryDirectory(root);
        _operationDirectory = Path.Combine(root, operation.ToString("N"));
        if (!existing && !CreateDirectoryW(_operationDirectory, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        RequireOrdinaryDirectory(_operationDirectory);
        _directory = CreateFileW(_operationDirectory, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (_directory.IsInvalid)
        {
            int number = Marshal.GetLastWin32Error();
            _directory.Dispose();
            throw new System.ComponentModel.Win32Exception(number);
        }
        try
        {
            CheckBoundDirectory();
            string lockPath = Path.Combine(_operationDirectory, "writer.lock");
            if (Path.Exists(lockPath) || new FileInfo(lockPath).LinkTarget is not null) RequireOrdinaryFile(lockPath);
            _singleWriter = new FileStream(lockPath, existing ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                4096, FileOptions.WriteThrough);
            try
            {
                if (_singleWriter.Length != 0) throw new IOException("Unexpected journal writer lock contents.");
                if (existing && Read() is null)
                    throw new IOException("The existing journal has no durable state; original/recovery data retained.");
            }
            catch { _singleWriter.Dispose(); throw; }
        }
        catch { _directory.Dispose(); throw; }
    }

    public FolderMoveState? Read()
    {
        CheckBoundDirectory();
        if (!Path.Exists(JournalPath) && new FileInfo(JournalPath).LinkTarget is null) return null;
        RequireOrdinaryFile(JournalPath);
        using var file = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > 131072) throw new IOException("Unexpected journal contents.");
        Envelope saved = JsonSerializer.Deserialize<Envelope>(file, _json) ?? throw new IOException("Invalid journal.");
        if (saved.Source != _source || saved.State.Operation != _operation || saved.State.Version != 1)
            throw new IOException("Journal is not bound to the exact requested source and move.");
        VerifiedFlatFolderMove.ValidateTree(saved.State.Original);
        if (saved.State.Destination is not null) VerifiedFlatFolderMove.VerifyCopy(saved.State.Original, saved.State.Destination);
        return saved.State;
    }

    public void Flush(FolderMoveState evidence)
    {
        if (evidence.Operation != _operation || evidence.Version != 1)
            throw new IOException("Unexpected move identity.");
        CheckBoundDirectory();
        FolderMoveState? latest = Read();
        if (latest is not null && (latest.Phase > evidence.Phase || latest.ConfirmedRetired > evidence.ConfirmedRetired ||
            !SameTree(latest.Original, evidence.Original) ||
            latest.Destination is not null && (evidence.Destination is null || !SameTree(latest.Destination, evidence.Destination))))
            throw new IOException("Move evidence is not monotonic.");
        string candidate = Path.Combine(_operationDirectory, "journal-" + Guid.NewGuid().ToString("N") + ".tmp");
        using (var file = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(file, new Envelope(_source, evidence), _json);
            file.Flush(true);
        }
        CheckBoundDirectory();
        var readback = Read();
        if (latest is null ? readback is not null : readback is null || !SameState(latest, readback))
            throw new IOException("Journal changed before replacing its exact record.");
        if (!MoveFileExW(candidate, JournalPath, latest is null ? 8u : 9u))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        RequireOrdinaryFile(JournalPath);
        using (var committed = new FileStream(JournalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough))
            committed.Flush(true);
        var confirmed = Read();
        if (confirmed is null || !SameState(evidence, confirmed))
            throw new IOException("The durable journal record could not be reverified.");
    }

    private void CheckBoundDirectory()
    {
        _mount.Recheck();
        RequireOrdinaryDirectory(Path.GetDirectoryName(_operationDirectory)!);
        RequireOrdinaryDirectory(_operationDirectory);
        string expected = @"\Device\VeraCryptVolume" + _mount.Root[0] + "\\WinVal-Move-Journal\\" + _operation.ToString("N");
        var name = new System.Text.StringBuilder(1024);
        uint size = GetFinalPathNameByHandleW(_directory, name, 1024, 2 | 8);
        if (size == 0 || size >= 1024 || !string.Equals(name.ToString().TrimEnd('\\'), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The held journal directory is not bound to the verified encrypted mount.");
    }

    private static bool SameTree(MoveTree a, MoveTree b) => a.VolumeSerial == b.VolumeSerial &&
        a.FolderId == b.FolderId && a.Entries.SequenceEqual(b.Entries);
    private static bool SameState(FolderMoveState a, FolderMoveState b) =>
        a.Version == b.Version && a.Operation == b.Operation && a.Phase == b.Phase &&
        a.ConfirmedRetired == b.ConfirmedRetired && a.PendingEntry == b.PendingEntry && SameTree(a.Original, b.Original) &&
        (a.Destination is null ? b.Destination is null : b.Destination is not null && SameTree(a.Destination, b.Destination));

    private static void RequireOrdinaryDirectory(string p)
    {
        if ((File.GetAttributes(p) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("Unsafe move journal directory.");
    }

    private static void RequireOrdinaryFile(string p)
    {
        if ((File.GetAttributes(p) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Unsafe move journal file.");
    }

    public void Dispose() { _singleWriter.Dispose(); _directory.Dispose(); }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint rights, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr sec);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string from, string to, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, System.Text.StringBuilder path, uint length, uint flags);
}
