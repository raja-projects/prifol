namespace WinVal.Shared;
public static class WinValPaths
{
    public const string Product = "WinVal";
    public const string Company = "WinVal Labs";
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Product);
    public static string AppExe => Path.Combine(Root, "WinVal.exe");
    public static string VeraCryptDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VeraCrypt");
}
