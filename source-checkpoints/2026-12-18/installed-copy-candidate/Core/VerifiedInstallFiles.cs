using System.Security.Cryptography;

namespace WinVal.Shared;

/// <summary>Verifies installer payloads and stages a fresh install without touching application data.</summary>
public static class VerifiedInstallFiles
{
    public static readonly string App = "WinVal.exe";
    public static readonly string Launcher = "wv.exe";
    public static readonly string Setup = "WinVal.Setup.exe";
    public static readonly string Engine = "VeraCrypt.exe";
    public static readonly string Formatter = "VeraCrypt Format.exe";

    public static void Verify(string path, string expectedSha256)
    {
        CheckFile(path);
        var expected = Digest(expectedSha256);
        using var input = OpenRead(path);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(input), expected))
            throw new InvalidDataException("An installation file does not match the approved SHA-256 digest.");
    }

    public static void InstallFresh(string root, string payload, string setupExe,
        IReadOnlyDictionary<string, string> trustedPayloadDigests)
    {
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(payload) || !Path.IsPathFullyQualified(setupExe))
            throw new IOException("Installation paths must be absolute.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string parent = Path.GetDirectoryName(root) ?? throw new IOException("Invalid installation directory.");
        CheckDirectoryChain(parent);
        CheckDirectoryChain(payload);
        if (ExistsIncludingLink(root))
            throw new IOException("An existing installation or data folder was found. Nothing was overwritten.");
        var names = new[] { App, Launcher };
        if (trustedPayloadDigests.Count != names.Length || names.Any(n => !trustedPayloadDigests.ContainsKey(n)))
            throw new InvalidDataException("The package does not contain the approved app and launcher digests.");
        foreach (string name in names) Verify(Path.Combine(payload, name), trustedPayloadDigests[name]);
        if (!Path.GetFileName(setupExe).Equals(Setup, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Run the verified setup executable directly.");
        CheckFile(setupExe);

        string stage = Path.Combine(parent, ".winval-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        foreach (string name in names)
            CopyFileAndVerify(Path.Combine(payload, name), Path.Combine(stage, name), Digest(trustedPayloadDigests[name]));
        string repair = Path.Combine(stage, "repair");
        Directory.CreateDirectory(repair);
        foreach (string name in names)
            CopyFileAndVerify(Path.Combine(stage, name), Path.Combine(repair, name), Digest(trustedPayloadDigests[name]));
        CopyFileAndVerify(setupExe, Path.Combine(stage, Setup), null);
        CheckDirectoryChain(parent);
        if (ExistsIncludingLink(root)) throw new IOException("The destination appeared during setup; nothing was overwritten.");
        Directory.Move(stage, root);
    }

    private static byte[] Digest(string hash)
    {
        if (hash is null || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("An installation SHA-256 digest is unavailable or invalid.");
        return Convert.FromHexString(hash);
    }

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    private static void CopyFileAndVerify(string from, string to, byte[]? approved)
    {
        CheckFile(from);
        using var input = OpenRead(from);
        if (input.Length == 0) throw new InvalidDataException("An installation file is empty.");
        byte[] expect = approved ?? SHA256.HashData(input);
        input.Position = 0;
        using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            output.Flush(true);
        }
        using var copy = OpenRead(to);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(copy), expect))
            throw new InvalidDataException("A staged installation file failed its SHA-256 check.");
    }

    public static bool ExistsIncludingLink(string path) => Path.Exists(path) || new FileInfo(path).LinkTarget is not null;

    public static void CheckDirectoryChain(string directory)
    {
        for (DirectoryInfo? item = new(Path.GetFullPath(directory)); item is not null; item = item.Parent)
        {
            if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("An installation directory is missing or uses a link.");
        }
    }

    private static void CheckFile(string path)
    {
        CheckDirectoryChain(Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new IOException("Invalid file location."));
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("Expected an ordinary installation file, not a link or directory.");
    }
}

