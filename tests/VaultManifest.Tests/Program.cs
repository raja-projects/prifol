using System.Text.Json;
using WinVal.Shared;

string root = Path.Combine(Path.GetTempPath(), "prifol-manifest-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int passed = 0;
void Check(bool success, string description)
{
    if (!success) throw new Exception("FAIL: " + description);
    Console.WriteLine("PASS: " + description);
    ++passed;
}
void Refused(Action action, string description)
{
    try { action(); }
    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
    { Check(true, description); return; }
    throw new Exception("FAIL: " + description);
}

try
{
    string original = Path.Combine(root, "source");
    string export = Path.Combine(root, "export");
    string record = Path.Combine(root, "manifest.json");
    Directory.CreateDirectory(Path.Combine(original, "nested"));
    Directory.CreateDirectory(Path.Combine(export, "nested"));
    var timestamp = new DateTime(2024, 12, 2, 18, 39, 15, DateTimeKind.Utc);
    var fixture = new Dictionary<string, byte[]>
    {
        ["nested/data.txt"] = "original text"u8.ToArray(),
        ["zero.bin"] = [],
    };
    foreach (var pair in fixture)
        foreach (var target in new[] { original, export })
        {
            string path = Path.Combine(target, pair.Key);
            File.WriteAllBytes(path, pair.Value);
            File.SetLastWriteTimeUtc(path, timestamp);
        }

    var rows = VaultManifest.Capture(original);
    Check(rows.Length == 2 && rows.Sum(x => x.Size) == 13, "flat snapshot count and byte total");
    VaultManifest.WriteAtomic(record, rows);
    using (var json = JsonDocument.Parse(File.ReadAllBytes(record)))
    {
        var exact = new[] { "relativePath", "size", "modifiedUtc", "sha256" };
        Check(json.RootElement.ValueKind == JsonValueKind.Array && json.RootElement.GetArrayLength() == 2,
            "document is a flat array");
        Check(json.RootElement.EnumerateArray().All(e => e.EnumerateObject().Select(p => p.Name)
            .SequenceEqual(exact)), "exact canonical field spelling and no extra fields");
        Check(json.RootElement[0].GetProperty("modifiedUtc").GetString()!.EndsWith("Z"),
            "timestamps are explicitly UTC");
    }
    Check(VaultManifest.Read(record).SequenceEqual(rows), "canonical serialization round-trips");
    Check(VaultManifest.Verify(export, VaultManifest.Read(record)), "true exact synthetic export passes");
    byte[] committed = File.ReadAllBytes(record);
    Refused(() => VaultManifest.WriteAtomic(record, [rows[0] with { RelativePath = "../outside" }]),
        "traversal input is rejected");
    Check(File.ReadAllBytes(record).SequenceEqual(committed), "failed replacement retains old manifest");
    string malformed = Path.Combine(root, "malformed.json");
    File.WriteAllText(malformed, System.Text.Encoding.UTF8.GetString(committed)
        .Replace("\"relativePath\":", "\"unexpected\": null, \"relativePath\":"));
    Refused(() => VaultManifest.Read(malformed), "unknown field is rejected");
    File.WriteAllText(malformed, System.Text.Encoding.UTF8.GetString(committed)
        .Replace("\"size\":", "\"size\": 123, \"size\":"));
    Refused(() => VaultManifest.Read(malformed), "duplicate field is rejected");
    Refused(() => VaultManifest.WriteAtomic(record, [rows[0], rows[0]]), "duplicate path is rejected");

    string changed = Path.Combine(export, "nested", "data.txt");
    File.WriteAllBytes(changed, "modified text"u8.ToArray());
    File.SetLastWriteTimeUtc(changed, timestamp);
    Check(!VaultManifest.Verify(export, rows), "same-size and same-time content damage fails SHA-256 check");
    Check(File.ReadAllBytes(Path.Combine(original, "nested", "data.txt")).SequenceEqual(fixture["nested/data.txt"]),
        "mismatch leaves the original bytes untouched");
    File.WriteAllBytes(changed, fixture["nested/data.txt"]);
    File.SetLastWriteTimeUtc(changed, timestamp);
    string extra = Path.Combine(export, "extra");
    File.WriteAllText(extra, "extra");
    Check(!VaultManifest.Verify(export, rows), "unexpected extra file fails verification");
    File.Delete(extra);
    File.Delete(Path.Combine(export, "zero.bin"));
    Check(!VaultManifest.Verify(export, rows), "missing entry fails verification");
    if (OperatingSystem.IsWindows())
    {
        using (var holder = new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.Read))
            Refused(() => VaultManifest.WriteAtomic(record, [rows[0]]), "locked old manifest cannot be replaced");
        Check(File.ReadAllBytes(record).SequenceEqual(committed), "locked-target failure keeps previous bytes");
    }
    VaultManifest.WriteAtomic(record, [rows[0]]);
    Check(VaultManifest.Read(record).SequenceEqual(new[] { rows[0] }), "replacement rewrites instead of appending");
    Check(!Directory.EnumerateFiles(root, ".prifol-manifest-*").Any(), "replacement leaves no temporary file");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try { _ = VaultManifest.Capture(original, cancelled.Token); throw new Exception("FAIL: cancellation"); }
    catch (OperationCanceledException) { Check(VaultManifest.Verify(original, rows), "cancellation preserves source"); }
    string link = Path.Combine(original, "linked");
    bool linkCreated = false;
    try { Directory.CreateSymbolicLink(link, export); linkCreated = true; }
    catch (Exception e) when (e is UnauthorizedAccessException or IOException)
    { Console.WriteLine("SKIP: creation of synthetic directory symlink is unavailable"); }
    if (linkCreated)
    {
        try { Refused(() => VaultManifest.Capture(original), "reparse path is not traversed"); }
        finally { Directory.Delete(link); }
    }
    Console.WriteLine($"VaultManifest: {passed} checks");
    return 0;
}
finally
{
    // Cleanup only the random fixture directory created by this process.
    Directory.Delete(root, recursive: true);
}
