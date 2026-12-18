using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WinVal.Shared;

namespace WinVal.VaultOnly;

/// <summary>Candidate native boundary. Do not enable product retirement until independently VM-tested.</summary>
public sealed class WindowsFlatMoveBoundary : IFlatMoveBoundary
{
    private readonly MountedRootLease _mount;
    private readonly string _source, _parent, _final;
    private readonly SafeFileHandle _sourceParent;
    private Snapshot? _destination, _quarantine;
    private readonly Func<string>? _createOwnedStage;
    private readonly Guid _operation;
    private Guid _heldOperation;
    private const uint Read = 0x80000000, ReadAttributes = 0x80, Delete = 0x10000;
    private const uint ShareRead = 1, ShareReadWrite = 3;

    public WindowsFlatMoveBoundary(MountedRootLease mount, string source, Func<string>? createOwnedStage = null, Guid operation = default)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException();
        _mount = mount;
        _createOwnedStage = createOwnedStage;
        _operation = operation;
        _source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        _parent = Path.GetDirectoryName(_source) ?? throw new IOException("Ordinary source required.");
        var sourceRoot = Path.GetPathRoot(_source) ?? throw new IOException("Source volume unavailable.");
        string name = Path.GetFileName(_source);
        if (!VerifiedFlatFolderMove.IsOrdinaryName(name) || name.StartsWith("WinVal-Recovery-", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("WinVal-Move-Journal", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("events.jsonl", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(".prifol-copy-", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sourceRoot, mount.Root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a regular folder on a different local volume than the vault.");
        _final = Path.Combine(mount.Root, name);
        ValidatePath(_source); ValidatePath(_final);
        for (DirectoryInfo? d = new(_parent); d is not null; d = d.Parent)
            if (!d.Exists || (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A source ancestor was missing or redirected.");
        mount.Recheck();
        if (new DriveInfo(sourceRoot).DriveFormat != "NTFS" || new DriveInfo(mount.Root).DriveFormat != "NTFS")
            throw new IOException("Separate confirmed local NTFS volumes are required.");
        _sourceParent = Open(_parent, ReadAttributes, ShareReadWrite, directory: true);
        try { ValidateOrdinary(Metadata(_sourceParent), true); }
        catch { _sourceParent.Dispose(); throw; }
    }

    public MoveTree ReadExclusiveOrdinaryFlatSource()
    {
        CheckParent();
        _mount.Recheck();
        if (Exists(_final)) throw new IOException("The destination already exists.");
        using var original = Acquire(_source, exclusiveSource: true, folderDelete: false);
        RequireSourceNative(original);
        using var root = Open(_mount.Root, ReadAttributes, ShareReadWrite, directory: true);
        VerifyNativeRoot(root);
        if (Metadata(root).Serial == Metadata(original.Directory).Serial)
            throw new IOException("Source and target are the same volume.");
        long needed = original.Files.Values.Aggregate(1_048_576L, (n, file) => checked(n + file.Length));
        if (new DriveInfo(_mount.Root).AvailableFreeSpace < needed)
            throw new IOException("Insufficient verified vault capacity.");
        var snapshot = Prove(original);
        if (_operation != Guid.Empty)
        {
            string quarantine = Quarantine(_operation);
            string staged = EncryptedFlatMoveJournal.StagingDataPath(_mount.Root, _operation);
            ValidatePath(staged);
            foreach (var entry in snapshot.Entries)
            {
                _ = Local(quarantine, entry.Name);
                _ = Local(staged, entry.Name);
                _ = Local(_final, entry.Name);
            }
        }
        return snapshot;
    }

    public MoveTree CopyAndHoldDestination(MoveTree original)
    {
        CheckParent();
        _mount.Recheck();
        VerifiedFolderCopy.Copy(_source, _final, targetValidation: _mount.Recheck, createOwnedStage: _createOwnedStage);
        _destination = Acquire(_final, exclusiveSource: false, folderDelete: false);
        var proof = Prove(_destination);
        VerifiedFlatFolderMove.VerifyCopy(original, proof);
        VerifyDestinationNative(_destination);
        return proof;
    }

    public void HoldAndRecheckDestination(MoveTree destination)
    {
        _mount.Recheck();
        _destination ??= Acquire(_final, exclusiveSource: false, folderDelete: false);
        VerifyExactTree(destination, Prove(_destination));
        VerifyDestinationNative(_destination);
        _mount.Recheck();
    }

    public MoveWitness ReconcileSource(MoveTree original, Guid operation)
    {
        CheckParent();
        string quarantine = Quarantine(operation);
        bool before = Exists(_source), after = Exists(quarantine);
        if (before && after) return new(TreeLocation.Ambiguous, -1);
        if (!before && !after) return new(TreeLocation.Absent, original.Entries.Length);
        if (before)
        {
            using var view = Acquire(_source, exclusiveSource: true, folderDelete: false);
            RequireSourceNative(view);
            VerifyExactTree(original, Prove(view));
            return new(TreeLocation.Original, 0);
        }
        if (_quarantine is not null)
        {
            if (_heldOperation != operation) throw new IOException("The held recovery folder belongs to a different operation.");
            RequireSourceNative(_quarantine);
            return new(TreeLocation.Quarantine, MatchSuffix(original, Prove(_quarantine)));
        }
        using var snapshot = Acquire(quarantine, exclusiveSource: true, folderDelete: false);
        RequireSourceNative(snapshot);
        return new(TreeLocation.Quarantine, MatchSuffix(original, Prove(snapshot)));
    }

    public void RenameToQuarantine(MoveTree original, Guid operation)
    {
        string quarantine = Quarantine(operation);
        CheckParent();
        if (Exists(quarantine)) throw new IOException("Recovery name already exists; no overwrite.");
        // Child handles are closed before directory rename. Reacquisition must re-prove the exact tree
        // in HoldVerifiedQuarantine before any retirement; changed entries leave a recoverable quarantine.
        using (var snapshot = Acquire(_source, exclusiveSource: true, folderDelete: false))
        {
            RequireSourceNative(snapshot);
            VerifyExactTree(original, Prove(snapshot));
        }
        using var directory = Open(_source, ReadAttributes | Delete, ShareReadWrite, directory: true);
        var info = Metadata(directory);
        ValidateOrdinary(info, true);
        if (info.Serial != original.VolumeSerial || Id(info) != original.FolderId ||
            !string.Equals(Native(directory), Native(_sourceParent) + "\\" + Path.GetFileName(_source), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The original source directory changed.");
        _mount.Recheck();
        Rename(directory, quarantine);
    }

    public bool TryRestoreUnretired(MoveTree original, Guid operation)
    {
        CheckParent();
        _mount.Recheck();
        string quarantine = Quarantine(operation);
        if (Exists(_source) || !Exists(quarantine)) return false;
        _quarantine?.Dispose();
        _quarantine = null;
        using (var snapshot = Acquire(quarantine, exclusiveSource: true, folderDelete: false))
        {
            RequireSourceNative(snapshot);
            VerifyExactTree(original, Prove(snapshot));
        }
        using var dir = Open(quarantine, ReadAttributes | Delete, ShareReadWrite, directory: true);
        var info = Metadata(dir);
        ValidateOrdinary(info, true);
        if (info.Serial != original.VolumeSerial || Id(info) != original.FolderId ||
            !string.Equals(Native(dir), Native(_sourceParent) + "\\" + Path.GetFileName(quarantine), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The exact original recovery folder could not be re-established.");
        _mount.Recheck();
        Rename(dir, _source); // Same-volume, no-overwrite restore. Never guesses or reconstructs source.
        dir.Dispose();
        return ReconcileSource(original, operation) == new MoveWitness(TreeLocation.Original, 0);
    }

    public void HoldVerifiedQuarantine(MoveTree original, Guid operation, int missingPrefix)
    {
        CheckParent();
        if (Exists(_source) || _destination is null || _quarantine is not null)
            throw new IOException("The exact isolated recovery state is not established.");
        var view = Acquire(Quarantine(operation), exclusiveSource: true, folderDelete: true);
        try
        {
            RequireSourceNative(view);
            if (MatchSuffix(original, Prove(view)) != missingPrefix)
                throw new IOException("A quarantined entry changed or unexpectedly disappeared.");
            _mount.Recheck();
            _quarantine = view;
            _heldOperation = operation;
        }
        catch { view.Dispose(); throw; }
    }

    public void RetireExactHeldEntry(MoveTree original, int index)
    {
        var q = _quarantine ?? throw new IOException("No quarantined source handles held.");
        if (_destination is null || index < 0 || index >= original.Entries.Length)
            throw new IOException("No independently held exact destination or source entry.");
        _mount.Recheck();
        CheckParent();
        RequireSourceNative(q);
        if (MatchSuffix(original, Prove(q)) != index)
            throw new IOException("The remaining held source entries are no longer exact.");
        var expected = original.Entries[index];
        string path = Local(q.Path, expected.Name);
        if (expected.Directory)
        {
            if (!q.Directories.TryGetValue(expected.Name, out var folder) ||
                ProveDirectory(folder, expected.Name) != expected || Directory.EnumerateFileSystemEntries(path).Any())
                throw new IOException("The exact nested folder is not verified empty.");
            SetDisposition(folder); // No recursive directory deletion.
            folder.Dispose();
            q.Directories.Remove(expected.Name);
        }
        else
        {
            if (!q.Files.TryGetValue(expected.Name, out var file) || ProveFile(file, expected.Name) != expected)
                throw new IOException("The specific source file is no longer verified.");
            SetDisposition(file.SafeFileHandle);
            file.Dispose();
            q.Files.Remove(expected.Name);
        }
        if (Exists(path)) throw new IOException("The exact source entry is not absent.");
    }

    public void RetireEmptyHeldDirectory(MoveTree original)
    {
        var q = _quarantine ?? throw new IOException("No exact quarantine directory handle held.");
        _mount.Recheck();
        CheckParent();
        RequireSourceNative(q);
        if (q.Files.Count != 0 || q.Directories.Count != 0 || MatchSuffix(original, Prove(q)) != original.Entries.Length)
            throw new IOException("Quarantined directory is not independently confirmed empty.");
        SetDisposition(q.Directory); // Windows refuses a nonempty directory; no recursion.
        q.Dispose();
        _quarantine = null;
        if (Exists(q.Path) || Exists(_source))
            throw new IOException("The original path was not confirmed absent.");
    }

    private Snapshot Acquire(string path, bool exclusiveSource, bool folderDelete)
    {
        ValidatePath(path);
        var directory = Open(path, ReadAttributes | (folderDelete ? Delete : 0), ShareReadWrite, directory: true);
        var snapshot = new Snapshot(path, directory);
        try
        {
            void Walk(string at, string prefix, SafeFileHandle held)
            {
                ValidateOrdinary(Metadata(held), true);
                ValidateStreams(held, true);
                foreach (var entry in Level(at))
                {
                    string relative = prefix + entry.Name;
                    string full = Path.Combine(at, entry.Name);
                    if (entry.Directory)
                    {
                        var child = Open(full, ReadAttributes | (folderDelete ? Delete : 0), ShareReadWrite, directory: true);
                        try { snapshot.Directories.Add(relative, child); }
                        catch { child.Dispose(); throw; }
                        Walk(full, relative + "/", child);
                    }
                    else
                    {
                        var child = Open(full, Read | (exclusiveSource ? Delete : 0),
                            exclusiveSource ? 0 : ShareRead, directory: false);
                        try { snapshot.Files.Add(relative, new FileStream(child, FileAccess.Read)); }
                        catch { child.Dispose(); throw; }
                    }
                }
            }
            Walk(path, "", directory);
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }

    private static MoveTree Prove(Snapshot snapshot)
    {
        var root = Metadata(snapshot.Directory);
        string rootNative = Native(snapshot.Directory);
        var entries = new List<MoveFileIdentity>();
        void Walk(string at, string prefix, SafeFileHandle held)
        {
            ValidateOrdinary(Metadata(held), true);
            ValidateStreams(held, true);
            foreach (var entry in Level(at))
            {
                string relative = prefix + entry.Name;
                string expectedNative = rootNative + "\\" + relative.Replace('/', '\\');
                if (entry.Directory)
                {
                    if (!snapshot.Directories.TryGetValue(relative, out var child) ||
                        !string.Equals(Native(child), expectedNative, StringComparison.OrdinalIgnoreCase) ||
                        Metadata(child).Serial != root.Serial)
                        throw new IOException("A held folder is not bound to the exact selected tree.");
                    entries.Add(ProveDirectory(child, relative));
                    Walk(Path.Combine(at, entry.Name), relative + "/", child);
                }
                else
                {
                    if (!snapshot.Files.TryGetValue(relative, out var file) ||
                        !string.Equals(Native(file.SafeFileHandle), expectedNative, StringComparison.OrdinalIgnoreCase) ||
                        Metadata(file.SafeFileHandle).Serial != root.Serial)
                        throw new IOException("A held file is not bound to the exact selected tree.");
                    entries.Add(ProveFile(file, relative));
                }
            }
        }
        Walk(snapshot.Path, "", snapshot.Directory);
        if (entries.Count != snapshot.Files.Count + snapshot.Directories.Count)
            throw new IOException("The selected tree changed while its entries were held.");
        return new(root.Serial, Id(root), VerifiedFlatFolderMove.OrderForRetirement(entries).ToArray());
    }

    private static MoveFileIdentity ProveDirectory(SafeFileHandle directory, string relative)
    {
        var info = Metadata(directory);
        ValidateOrdinary(info, true);
        ValidateStreams(directory, true);
        // Directory dates can change as their already-verified children are retired.
        // Directories are matched by identity and path, and retired only when empty.
        return new(relative, Id(info), 0, 1, VerifiedFlatFolderMove.DirectoryDigest, Directory: true);
    }

    private static MoveFileIdentity ProveFile(FileStream file, string name)
    {
        var before = Metadata(file.SafeFileHandle);
        ValidateOrdinary(before, false); ValidateStreams(file.SafeFileHandle, false);
        file.Position = 0;
        long length = file.Length;
        string sha = Convert.ToHexString(SHA256.HashData(file));
        var after = Metadata(file.SafeFileHandle);
        if (before.Serial != after.Serial || Id(before) != Id(after) || before.Modified != after.Modified || length != file.Length)
            throw new IOException("Source contents changed while being observed.");
        return new(name, Id(after), length, DateTime.FromFileTimeUtc((long)after.Modified).Ticks, sha);
    }

    private static (string Name, bool Directory)[] Level(string path)
    {
        var entries = new List<(string Name, bool Directory)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var full in Directory.EnumerateFileSystemEntries(path))
        {
            ValidatePath(full);
            string name = Path.GetFileName(full);
            var attributes = File.GetAttributes(full);
            if (!VerifiedFlatFolderMove.IsOrdinaryName(name) || !seen.Add(name) ||
                (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked, ambiguous, or unsupported entries cannot be moved.");
            entries.Add((name, (attributes & FileAttributes.Directory) != 0));
        }
        return entries.ToArray();
    }

    private static string Local(string root, string relative)
    {
        if (!VerifiedFlatFolderMove.IsRelativeName(relative)) throw new IOException("Invalid relative move path.");
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        ValidatePath(path);
        return path;
    }

    private void CheckParent()
    {
        using var recheck = Open(_parent, ReadAttributes, ShareReadWrite, directory: true);
        var a = Metadata(_sourceParent); var b = Metadata(recheck);
        ValidateOrdinary(a, true); ValidateOrdinary(b, true);
        if (a.Serial != b.Serial || Id(a) != Id(b) || Native(_sourceParent) != Native(recheck))
            throw new IOException("Original source parent identity changed.");
    }

    private void RequireSourceNative(Snapshot snapshot)
    {
        if (!string.Equals(Native(snapshot.Directory), Native(_sourceParent) + "\\" + Path.GetFileName(snapshot.Path),
            StringComparison.OrdinalIgnoreCase))
            throw new IOException("The held source directory is not the expected original-parent child.");
    }

    private void VerifyDestinationNative(Snapshot snapshot)
    {
        _mount.Recheck();
        string expected = @"\Device\VeraCryptVolume" + _mount.Root[0] + "\\" + Path.GetFileName(snapshot.Path);
        if (!string.Equals(Native(snapshot.Directory), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The held destination directory is not on the exact verified NTFS mount.");
    }

    private void VerifyNativeRoot(SafeFileHandle handle)
    {
        _mount.Recheck();
        if (!string.Equals(Native(handle), @"\Device\VeraCryptVolume" + _mount.Root[0], StringComparison.OrdinalIgnoreCase))
            throw new IOException("The opened destination volume is not bound to the verified provider.");
    }

    // A partial stage may be the only surviving copy after an unrelated source change.
    // Keep the exact original pinned, including its files, until narrow stage cleanup ends.
    public void WithExactUnpublishedSource(MoveTree original, Guid operation, Action cleanup)
    {
        CheckParent();
        _mount.Recheck();
        if (Exists(_final) || Exists(Quarantine(operation)))
            throw new IOException("A vault copy or recovery folder exists. The partial stage was kept for review.");
        using var source = Acquire(_source, exclusiveSource: true, folderDelete: false);
        RequireSourceNative(source);
        VerifyExactTree(original, Prove(source));
        CheckParent();
        _mount.Recheck();
        if (Exists(_final) || Exists(Quarantine(operation)))
            throw new IOException("A vault copy or recovery folder exists. The partial stage was kept for review.");
        cleanup();
    }

    public bool HasPublishedOrQuarantinedCopy(Guid operation)
    {
        CheckParent();
        _mount.Recheck();
        return Exists(_final) || Exists(Quarantine(operation));
    }

    public string DestinationPath => _final;
    public string RecoveryPath(Guid operation) => Quarantine(operation);

    private string Quarantine(Guid operation)
    {
        if (operation == Guid.Empty) throw new IOException("Missing move identity.");
        string path = Path.Combine(_parent, "WinVal-Recovery-" + operation.ToString("N"));
        ValidatePath(path);
        return path;
    }

    private static int MatchSuffix(MoveTree original, MoveTree remaining)
    {
        int missing = original.Entries.Length - remaining.Entries.Length;
        if (original.VolumeSerial != remaining.VolumeSerial || original.FolderId != remaining.FolderId ||
            missing < 0 || !original.Entries.Skip(missing).SequenceEqual(remaining.Entries))
            throw new IOException("Remaining source entries do not exactly match the original journal.");
        return missing;
    }

    private static void VerifyExactTree(MoveTree expected, MoveTree current)
    {
        if (expected.VolumeSerial != current.VolumeSerial || expected.FolderId != current.FolderId ||
            !expected.Entries.SequenceEqual(current.Entries)) throw new IOException("Exact held tree identity or content changed.");
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void ValidatePath(string path) => VerifiedFlatFolderMove.RequireLocalMovePath(path);

    private static SafeFileHandle Open(string path, uint rights, uint share, bool directory)
    {
        ValidatePath(path);
        var h = CreateFileW(path, rights, share, IntPtr.Zero, 3, 0x00200000u | (directory ? 0x02000000u : 0), IntPtr.Zero);
        if (!h.IsInvalid) return h;
        var code = Marshal.GetLastWin32Error();
        h.Dispose();
        throw new System.ComponentModel.Win32Exception(code);
    }

    private static Info Metadata(SafeFileHandle h)
    {
        if (!GetFileInformationByHandle(h, out var i)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return i;
    }

    private static void ValidateOrdinary(Info info, bool dir)
    {
        const uint directory = 0x10, ordinary = 0x20 | 0x80 | 0x2000;
        uint allow = ordinary | (dir ? directory : 0);
        if ((info.Attr & ~allow) != 0 || ((info.Attr & directory) != 0) != dir || !dir && info.Links != 1)
            throw new IOException("Only ordinary entries with no special attributes or additional links are accepted.");
    }

    private static void ValidateStreams(SafeFileHandle h, bool dir)
    {
        byte[] bytes = new byte[16384];
        if (!GetFileInformationByHandleEx(h, 7, bytes, (uint)bytes.Length))
        {
            int code = Marshal.GetLastWin32Error();
            if (dir && code == 38) return;
            throw new System.ComponentModel.Win32Exception(code);
        }
        int n = BitConverter.ToInt32(bytes, 4);
        if (dir && n == 0 && BitConverter.ToInt32(bytes, 0) == 0) return;
        if (dir || n <= 0 || n > 512 || n % 2 != 0 || BitConverter.ToInt32(bytes, 0) != 0 ||
            Encoding.Unicode.GetString(bytes, 24, n) != "::$DATA")
            throw new IOException("Only the unnamed data stream of an ordinary file is supported.");
    }

    private static ulong Id(Info h) => ((ulong)h.IndexHigh << 32) | h.IndexLow;

    private static string Native(SafeFileHandle h)
    {
        var path = new StringBuilder(1024);
        uint result = GetFinalPathNameByHandleW(h, path, 1024, 2 | 8);
        if (result == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if (result >= 1024) throw new IOException("Native path too long.");
        return path.ToString().TrimEnd('\\');
    }

    private static void Rename(SafeFileHandle h, string to)
    {
        byte[] name = Encoding.Unicode.GetBytes(to + "\0");
        byte[] value = new byte[20 + name.Length];
        BitConverter.GetBytes(name.Length - 2).CopyTo(value, 16);
        name.CopyTo(value, 20);
        if (!SetFileInformationByHandle(h, 3, value, (uint)value.Length))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    private static void SetDisposition(SafeFileHandle h)
    {
        if (!SetFileInformationByHandle(h, 4, [1], 1))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose() { _quarantine?.Dispose(); _destination?.Dispose(); _sourceParent.Dispose(); }

    private sealed class Snapshot(string path, SafeFileHandle directory) : IDisposable
    {
        public string Path { get; } = path;
        public SafeFileHandle Directory { get; } = directory;
        public Dictionary<string, FileStream> Files { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, SafeFileHandle> Directories { get; } = new(StringComparer.Ordinal);
        public void Dispose()
        {
            foreach (var file in Files.Values) file.Dispose();
            Files.Clear();
            foreach (var dir in Directories.Values.Reverse()) dir.Dispose();
            Directories.Clear();
            Directory.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Info
    {
        public uint Attr; public ulong Created, Accessed, Modified;
        public uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint rights, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out Info i);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int kind, [Out] byte[] data, uint n);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle h, int kind, [In] byte[] data, uint n);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder path, uint length, uint flags);
}
