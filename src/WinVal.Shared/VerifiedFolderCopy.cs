using WinVal.VaultOnly;
using System.Security.Cryptography;

namespace WinVal.Shared;

/// <summary>Copies and verifies ordinary file data. Never deletes or moves the source.</summary>
public static class VerifiedFolderCopy
{
    private record Entry(string RelativePath, long Length, DateTime ModifiedUtc, bool Directory);
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private const int BufferSize = 128 * 1024;

    public static string Copy(string source, string destination, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, Action? targetValidation = null, Func<string>? createOwnedStage = null)
    {
        CopyStage stageCode = CopyStage.CopyStageSetup;
        string relative = ".";
        try
        {
        if (!Path.IsPathFullyQualified(source) || !Path.IsPathFullyQualified(destination))
            throw new IOException("Choose absolute source and destination paths.");
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string parent = Path.GetDirectoryName(destination) ?? throw new IOException("Choose a destination folder name.");
        if (Within(source, destination) || Within(destination, source))
            throw new IOException("Source and destination must be separate folders.");
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The destination already exists. Nothing was overwritten.");
        CheckAncestors(source);
        targetValidation?.Invoke();
        CheckAncestors(parent);

        Entry[] entries = Scan(source, cancellationToken);
        long budget = 0;
        foreach (var entry in entries) budget = checked(budget + entry.Length);
        var drive = new DriveInfo(Path.GetPathRoot(parent)!);
        if (drive.AvailableFreeSpace < budget)
            throw new IOException("There is not enough free space to copy this folder.");

        string stage = createOwnedStage?.Invoke() ?? Path.Combine(parent, ".prifol-copy-" + Guid.NewGuid().ToString("N"));
        if (createOwnedStage is not null)
        {
            CheckAncestors(stage);
            if (Directory.EnumerateFileSystemEntries(stage).Any() ||
                Within(source, stage) || Within(stage, source) || Within(destination, stage) || Within(stage, destination) ||
                !string.Equals(Path.GetPathRoot(stage), Path.GetPathRoot(parent), PathComparison))
                throw new IOException("The operation's staging folder is not safe.");
        }
        string payload = Path.Combine(stage, "data");
        string marker = Path.Combine(stage, "incomplete.txt");
        if (createOwnedStage is null) Directory.CreateDirectory(stage);
        using (var journal = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            journal.Write("Incomplete verified copy. The original was not changed. Do not use this staging folder as a backup.\r\n"u8);
            journal.Flush(true);
        }
        Directory.CreateDirectory(payload);

        stageCode = CopyStage.CopyTransfer;
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            relative = entry.RelativePath;
            cancellationToken.ThrowIfCancellationRequested();
            string input = Path.Combine(source, entry.RelativePath);
            string output = Path.Combine(payload, entry.RelativePath);
            NoLinks(input);
            if (entry.Directory)
            {
                Directory.CreateDirectory(output);
                continue;
            }
            using (var sourceStream = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var stageStream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (sourceStream.Length != entry.Length)
                    throw new IOException("The source file changed during the copy.");
                expected.Add(entry.RelativePath, Hash(sourceStream, stageStream, cancellationToken));
                stageStream.Flush(true);
            }
            File.SetLastWriteTimeUtc(output, entry.ModifiedUtc);
            progress?.Report(entry.RelativePath);
        }
        foreach (var entry in entries.Reverse().Where(e => e.Directory))
            Directory.SetLastWriteTimeUtc(Path.Combine(payload, entry.RelativePath), entry.ModifiedUtc);
        Directory.SetLastWriteTimeUtc(payload, Directory.GetLastWriteTimeUtc(source));

        relative = ".";
        stageCode = CopyStage.StageVerification;
        if (!Scan(source, cancellationToken).SequenceEqual(entries))
            throw new IOException("The source folder changed during the copy.");
        Entry[] staged = Scan(payload, cancellationToken);
        if (!staged.Select(e => (e.RelativePath, e.Length, e.Directory))
                .SequenceEqual(entries.Select(e => (e.RelativePath, e.Length, e.Directory))))
            throw new IOException("Verification failed: staged files differ from the source.");
        foreach (var entry in entries.Where(e => !e.Directory))
        {
            relative = entry.RelativePath;
            cancellationToken.ThrowIfCancellationRequested();
            string input = Path.Combine(source, entry.RelativePath);
            string output = Path.Combine(payload, entry.RelativePath);
            NoLinks(input);
            NoLinks(output);
            using var sourceStream = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var stageStream = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read);
            var reference = expected[entry.RelativePath];
            if (!Hash(sourceStream, null, cancellationToken).AsSpan().SequenceEqual(reference) ||
                !Hash(stageStream, null, cancellationToken).AsSpan().SequenceEqual(reference))
                throw new IOException("Verification failed: file contents changed.");
        }
        relative = ".";
        if (!Scan(source, cancellationToken).SequenceEqual(entries))
            throw new IOException("The source folder changed during verification.");

        stageCode = CopyStage.CopyPromotion;
        targetValidation?.Invoke();
        CheckAncestors(parent);
        NoLinks(payload);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.Move(payload, destination); // A rename beside the final target; does not overwrite it.
        stageCode = CopyStage.CopyPromotion;
        try { if (createOwnedStage is null) { File.Delete(marker); Directory.Delete(stage); } } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return destination;
        }
        catch (CopyGateException) { throw; }
        catch (Exception e) when (CopyGateException.IsExpected(e))
        {
            if (createOwnedStage is not null) throw CopyGateException.Move(stageCode, relative, e);
            throw new CopyGateException(stageCode, CopyGateException.WindowsError(e));
        }
    }

    private static bool Within(string ancestor, string candidate) =>
        candidate.Equals(ancestor, PathComparison) ||
        candidate.StartsWith(Path.EndsInDirectorySeparator(ancestor) ? ancestor : ancestor + Path.DirectorySeparatorChar,
            PathComparison);

    private static void CheckAncestors(string path)
    {
        for (DirectoryInfo? item = new(path); item is not null; item = item.Parent)
        {
            if (!item.Exists) throw new DirectoryNotFoundException("The selected folder is unavailable.");
            NoLinks(item.FullName);
        }
    }

    private static void NoLinks(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Linked folders or files are not copied. The original was not changed.");
    }

    private static Entry[] Scan(string root, CancellationToken cancellationToken)
    {
        var result = new List<Entry>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            NoLinks(directory);
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                NoLinks(path);
                var relative = Path.GetRelativePath(root, path);
                if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                {
                    pending.Push(path);
                    result.Add(new(relative, 0, Directory.GetLastWriteTimeUtc(path), true));
                }
                else
                {
                    var file = new FileInfo(path);
                    result.Add(new(relative, file.Length, file.LastWriteTimeUtc, false));
                }
            }
        }
        return result.OrderBy(e => e.RelativePath, StringComparer.Ordinal).ToArray();
    }

    private static byte[] Hash(Stream input, Stream? copy, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[BufferSize];
        int n;
        while ((n = input.Read(buffer, 0, buffer.Length)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, n);
            copy?.Write(buffer, 0, n);
        }
        return hash.GetHashAndReset();
    }
}


