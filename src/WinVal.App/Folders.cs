namespace WinVal.App;

public static class Folders
{
    private const FileAttributes Hidden_ =
        FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed;

    private static string List_ => Path.Combine(WinVal.Shared.WinValPaths.Root, "folders.dat");

    public static List<string> Load() =>
        File.Exists(List_)
            ? File.ReadAllLines(List_).Where(l => l.Trim().Length > 0).ToList()
            : new List<string>();

    private static void Save(List<string> l) => File.WriteAllLines(List_, l);

    public static bool Add(string path)
    {
        try { path = Path.GetFullPath(path); } catch { return false; }
        if (!Directory.Exists(path)) return false;
        var l = Load();
        if (!l.Contains(path, StringComparer.OrdinalIgnoreCase)) l.Add(path);
        Save(l);
        Set(path, true);
        return true;
    }

    public static bool Remove(string path)
    {
        try { path = Path.GetFullPath(path); } catch { return false; }
        var l = Load();
        var hit = l.RemoveAll(x => x.Equals(path, StringComparison.OrdinalIgnoreCase));
        Save(l);
        Set(path, false);
        return hit > 0;
    }

    public static void HideAll() { foreach (var p in Load()) Set(p, true); }
    public static void ShowAll() { foreach (var p in Load()) Set(p, false); }

    private static void Set(string p, bool hide)
    {
        try
        {
            var d = new DirectoryInfo(p);
            if (!d.Exists) return;
            if (hide) d.Attributes |= Hidden_;
            else d.Attributes &= ~Hidden_;
        }
        catch { }
    }
}