namespace WinVal.App;

public static class Licence
{
    private static string Key => Path.Combine(WinVal.Shared.WinValPaths.Root, "licence.key");
    private static string Stamp => Path.Combine(WinVal.Shared.WinValPaths.Root, "installed.dat");

    public static bool IsLicensed => File.Exists(Key);

    public static int DaysLeft
    {
        get
        {
            try
            {
                if (!File.Exists(Stamp)) return 7;
                var start = DateTime.Parse(File.ReadAllText(Stamp).Trim()).ToUniversalTime().Date;
                var used = (int)(DateTime.UtcNow.Date - start).TotalDays;
                return Math.Max(0, 7 - used);
            }
            catch { return 7; }
        }
    }

    public static bool IsFull => IsLicensed || DaysLeft > 0;

    public static string Status =>
        IsLicensed ? "Licensed - unlimited" :
        IsFull ? "Trial - " + DaysLeft + " day(s) left" :
        "Trial ended - 1 folder only, no browser";
}