using System.Security.Cryptography;

namespace WinVal.VaultOnly;

public static class LaunchPlan
{
    public static string[] InteractiveMount(string localPath, char freeLetter)
    {
        string? path = StatusProof.Normalize(localPath);
        if (path is null || freeLetter < 'D' || freeLetter > 'Z')
            throw new ArgumentException("A qualified supported local container and an available drive letter are required.");
        // Explicitly keep provider UI visible and password input there, not in WinVal.
        return ["/v", path, "/l", freeLetter.ToString(), "/a", "/c", "n", "/h", "n", "/secureDesktop", "y"];
    }

    // Both hashes were independently validated against IDRIX-signed vendor files before recording.
    public const string EngineHash = "2C71AC73BA3F0FA0395ECE60C4D2CF2D6AEE8614C1E396952C014B09FA2560A5";
    public const string StatusHash = "218CA3F02962E3CF848B79A4C71E3A1DEA69A54CB08A397033E67FD3356AC939";

    // An intended file must be an ordinary local file, not a junction, symlink or network target.
    public static FileStream HoldVerifiedExecutable(string path, string sha256)
    {
        if (StatusProof.Normalize(path) is null) throw new IOException("Unsupported verified executable path.");
        for (DirectoryInfo? item = Directory.GetParent(path); item is not null; item = item.Parent)
            if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unsafe provider executable directory.");
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Unsafe provider executable.");
        var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(f), Convert.FromHexString(sha256)))
                throw new IOException("The provider binary does not match the approved digest.");
            return f; // Deny modifying or replacing this file until the caller has completed launch.
        }
        catch { f.Dispose(); throw; }
    }

    // No programmatic unmount: upstream accepts a drive letter, not an atomic expected backing ID.
    // A future UI may open the pinned vendor program visibly for the owner to dismount the named file.
}

