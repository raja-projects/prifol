namespace WinVal.App;

internal static class IconLink
{
    private static string Lnk => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WinVal Browser.lnk");

    public static void Add(string target, string args)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell")!;
        dynamic shell = Activator.CreateInstance(t)!;
        dynamic sc = shell.CreateShortcut(Lnk);
        sc.TargetPath = target;
        sc.Arguments = args;
        sc.WorkingDirectory = WinVal.Shared.WinValPaths.Root;
        sc.Description = "Private browser";
        sc.Save();
    }

    public static void Remove() { try { File.Delete(Lnk); } catch { } }
}