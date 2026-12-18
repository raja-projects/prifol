using System.Security.Cryptography;

namespace WinVal.VaultOnly;

public interface IPackageSignature
{
    // True only when platform trust and an independently approved signer both match.
    bool IsApproved(string stagedFile);
}

public sealed class ExplicitRepair
{
    private readonly string _root;
    private readonly IReadOnlyDictionary<string, string> _pins;
    private readonly IPackageSignature _signatures;
    private static readonly string[] Names = ["WinVal.exe", "wv.exe"];

    public ExplicitRepair(string installRoot, IReadOnlyDictionary<string, string> pins, IPackageSignature signatures)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        if (Path.GetFileName(_root) != "WinVal") throw new ArgumentException("The registered WinVal root is required.");
        _pins = new Dictionary<string, string>(pins, StringComparer.Ordinal);
        _signatures = signatures;
    }

    // Deliberately no filename argument or generic copy/delete surface.
    public void RestoreMissingInstalledBinaries()
    {
        if (_pins.Count != Names.Length || Names.Any(n => !_pins.ContainsKey(n)))
            throw new InvalidDataException("No approved WinVal repair manifest is available.");
        CheckDirectory(_root);
        string cache = Path.Combine(_root, "repair");
        CheckDirectory(cache);
        var staged = new List<(string stage, string target)>();
        try
        {
            foreach (string name in Names)
            {
                string source = Path.Combine(cache, name), target = Path.Combine(_root, name);
                CheckOrdinary(source);
                if (Path.Exists(target) || new FileInfo(target).LinkTarget is not null)
                {
                    CheckOrdinary(target);
                    // Never overwrite existing binaries; direct the owner to a trusted installer when corrupted.
                    if (!HashMatches(target, _pins[name]))
                        throw new IOException("An existing WinVal executable does not match. Repair did not replace it.");
                    continue;
                }
                string temp = Path.Combine(_root, ".winval-repair-" + Guid.NewGuid().ToString("N") + ".exe");
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    staged.Add((temp, target));
                    input.CopyTo(output);
                    output.Flush(true);
                }

                if (!HashMatches(temp, _pins[name]) || !_signatures.IsApproved(temp))
                    throw new InvalidDataException("The repair backup did not match the approved hash and publisher signature.");
            }

            foreach (var (stage, target) in staged)
            {
                CheckDirectory(_root);
                File.Move(stage, target, overwrite: false);
            }
        }
        finally
        {
            foreach (var (stage, _) in staged)
            {
                try { if (File.Exists(stage)) File.Delete(stage); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool HashMatches(string path, string hex)
    {
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit)) return false;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(hex));
    }

    private static void CheckDirectory(string path)
    {
        for (DirectoryInfo? dir = new(path); dir is not null; dir = dir.Parent)
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Repair requires an existing ordinary WinVal directory.");
    }

    private static void CheckOrdinary(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Repair requires ordinary WinVal files.");
    }
}

