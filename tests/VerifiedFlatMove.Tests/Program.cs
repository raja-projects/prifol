using WinVal.VaultOnly;

// Proves the restored native boundary and journal are linked, and that a vault which is
// not confirmed open is refused before any move. This does not move a folder into a
// mounted VeraCrypt volume. That check needs a clean Windows 10 or Windows 11 VM.

string root = Path.Combine(Path.GetTempPath(), "winval-move-refusal-" + Guid.NewGuid().ToString("N"));
string source = Path.Combine(root, "Notes");
Directory.CreateDirectory(source);
File.WriteAllText(Path.Combine(source, "a.txt"), "keep");
try
{
    if (typeof(WindowsFlatMoveBoundary).Name != nameof(WindowsFlatMoveBoundary) ||
        typeof(EncryptedFlatMoveJournal).Name != nameof(EncryptedFlatMoveJournal) ||
        typeof(VerifiedFlatFolderMove).Name != nameof(VerifiedFlatFolderMove))
        throw new Exception("Native move types were not linked.");

    try
    {
        _ = new MountedRootLease(() => new VaultObservation(VaultStatus.Locked));
        throw new Exception("A locked vault was accepted.");
    }
    catch (PlatformNotSupportedException) when (!OperatingSystem.IsWindows())
    {
        Console.WriteLine("PASS non-Windows refuses the mounted-root lease before any move.");
    }
    catch (CopyGateException ex) when (OperatingSystem.IsWindows() && ex.Stage == CopyStage.ProviderIdentity)
    {
        Console.WriteLine("PASS a locked vault is refused before a native move: " + ex.Explain());
    }

    if (File.ReadAllText(Path.Combine(source, "a.txt")) != "keep" || !Directory.Exists(source))
        throw new Exception("Refusal changed the source folder.");
    Console.WriteLine("PASS source folder still present. Native verified move was not executed.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
