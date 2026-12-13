using System.Security.Cryptography;
using WinVal.Shared;

var root = Path.Combine(Path.GetTempPath(), "prifol-copy-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int checks = 0;
void Check(bool pass, string description)
{
    if (!pass) throw new Exception("FAIL: " + description);
    checks++;
    Console.WriteLine("PASS: " + description);
}
void Refused(Action action, string description)
{
    try { action(); }
    catch (IOException) { Check(true, description); return; }
    throw new Exception("FAIL: " + description);
}
string InRoot(string name) => Path.Combine(root, name);

try
{
    string source = InRoot("source");
    string nested = Path.Combine(source, new string('a', 100), new string('b', 100), new string('c', 100));
    Directory.CreateDirectory(nested);
    Directory.CreateDirectory(Path.Combine(source, "empty"));
    var stamp = new DateTime(2024, 3, 12, 4, 56, 8, DateTimeKind.Utc);
    string sample = Path.Combine(nested, "sample.bin");
    byte[] content = RandomNumberGenerator.GetBytes(400_000);
    File.WriteAllBytes(sample, content);
    File.SetLastWriteTimeUtc(sample, stamp);
    File.WriteAllBytes(Path.Combine(source, "zero"), Array.Empty<byte>());

    string backup = InRoot("backup");
    Check(VerifiedFolderCopy.Copy(source, backup) == backup, "returns the final verified destination");
    var copy = Path.Combine(backup, Path.GetRelativePath(source, sample));
    Check(File.ReadAllBytes(copy).SequenceEqual(content), "long-path binary preserved exactly");
    Check(File.GetLastWriteTimeUtc(copy) == stamp, "last-write timestamp preserved");
    Check(Directory.Exists(Path.Combine(backup, "empty")), "empty directory preserved");
    Check(new FileInfo(Path.Combine(backup, "zero")).Length == 0, "zero-byte file preserved");
    Check(File.ReadAllBytes(sample).SequenceEqual(content), "successful copy preserves original");
    Check(!Directory.EnumerateDirectories(root, ".prifol-copy-*").Any(), "completed staging marker removed");
    Refused(() => VerifiedFolderCopy.Copy(source, backup), "existing backup never overwritten");
    Refused(() => VerifiedFolderCopy.Copy(source, Path.Combine(source, "inside")), "nested destination refused");
    Refused(() => VerifiedFolderCopy.Copy(source, root), "ancestor destination refused");

    string mismatch = InRoot("mismatch");
    Refused(() => VerifiedFolderCopy.Copy(source, mismatch, new Callback(path =>
    {
        if (!path.EndsWith("sample.bin", StringComparison.Ordinal)) return;
        var stage = Directory.EnumerateDirectories(root, ".prifol-copy-*").Single();
        using var file = new FileStream(Path.Combine(stage, "data", path), FileMode.Open, FileAccess.Write);
        file.WriteByte((byte)(content[0] ^ 0xff));
    })), "same-length corruption is caught by SHA-256");
    Check(!Directory.Exists(mismatch) && File.ReadAllBytes(sample).SequenceEqual(content),
        "failed verification promotes nothing, source is intact");
    Check(Directory.EnumerateDirectories(root, ".prifol-copy-*")
        .Any(d => File.Exists(Path.Combine(d, "incomplete.txt"))), "interruption marker is retained");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try { VerifiedFolderCopy.Copy(source, InRoot("cancelled"), cancellationToken: cancelled.Token);
        throw new Exception("FAIL: pre-cancellation"); }
    catch (OperationCanceledException) { Check(!Directory.Exists(InRoot("cancelled")), "pre-cancellation creates no export"); }
    Console.WriteLine($"VerifiedFolderCopy: {checks} checks");
    return 0;
}
finally
{
    // This folder was created by this test invocation, using a unique random name.
    Directory.Delete(root, recursive: true);
}

sealed class Callback(Action<string> report) : IProgress<string>
{
    public void Report(string value) => report(value);
}
