namespace WinVal.Shared;

public static class WinValPaths
{
    public const string Product = "WinVal";
    public const string Company = "WinVal Labs";
    public const string ServiceName = "WinValSvc";
    public const string ServiceDisplay = "WinVal Protection Service";
    public const string RunValue = "WinVal";

    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Product);

    public static string Backup => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Product);

    public static string AppExe     => Path.Combine(Root, "WinVal.exe");
    public static string CliExe     => Path.Combine(Root, "wv.exe");
    public static string ServiceExe => Path.Combine(Root, "WinValSvc.exe");
    public static string StoreDir   => Path.Combine(Root, "store");
    public static string BrowserDir => Path.Combine(Root, "browse");
    public static string LogsDir    => Path.Combine(Root, "logs");
    public static string StopFlag   => Path.Combine(Root, "stopped.flag");

    public static string VeraCryptDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinVal Engine");

    public static void Ensure()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(StoreDir);
        Directory.CreateDirectory(BrowserDir);
        Directory.CreateDirectory(LogsDir);
        new DirectoryInfo(Root).Attributes |= FileAttributes.Hidden | FileAttributes.System;
    }
}