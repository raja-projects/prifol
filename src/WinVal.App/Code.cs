using System.Security.Cryptography;

namespace WinVal.App;

internal static class Code
{
    private static string Store => Path.Combine(WinVal.Shared.WinValPaths.Root, "code.dat");
    public static bool IsSet => File.Exists(Store);

    public static void Set(string code)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(code, salt, 210_000, HashAlgorithmName.SHA256, 32);
        File.WriteAllBytes(Store, salt.Concat(hash).ToArray());
        File.SetAttributes(Store, FileAttributes.Hidden);
    }

    public static bool Verify(string code)
    {
        if (!IsSet) return false;
        var raw = File.ReadAllBytes(Store);
        if (raw.Length != 48) return false;
        var salt = raw[..16];
        var want = raw[16..];
        var got = Rfc2898DeriveBytes.Pbkdf2(code, salt, 210_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(got, want);
    }

    public static string NewRecoveryKey()
    {
        const string abc = "ACDEFGHJKLMNPQRTUVWXY34679";
        var r = RandomNumberGenerator.GetBytes(16);
        var s = new string(r.Select(b => abc[b % abc.Length]).ToArray());
        return $"{s[..4]}-{s[4..8]}-{s[8..12]}-{s[12..16]}";
    }
}