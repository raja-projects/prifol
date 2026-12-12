using System.Diagnostics;
using WinVal.App;
using WinVal.Shared;

if (args.Length == 0) { Usage(); return 1; }

switch (args[0].ToLowerInvariant())
{
    case "unlock":  return Unlock();
    case "lock":    Folders.HideAll(); IconLink.Remove(); return 0;
    case "browser": return Browser();
    case "add":     return Add(args);
    case "remove":  return Remove(args);
    case "list":    return ListAll();
    case "status":
        Console.WriteLine(Code.IsSet ? "WinVal ready. Locked." : "WinVal not set up.");
        return 0;
    default: Usage(); return 1;
}

static int Unlock()
{
    if (!Ask()) return 1;
    Folders.ShowAll();
    foreach (var p in Folders.Load())
        if (Directory.Exists(p))
            Process.Start(new ProcessStartInfo("explorer.exe", p) { UseShellExecute = true });
    return 0;
}

static int Add(string[] a)
{
    if (a.Length < 2) { Console.WriteLine("Usage: wv add \"D:\\Folder\""); return 1; }
    if (!Ask()) return 1;
    Console.WriteLine(Folders.Add(a[1]) ? "Added and hidden." : "Folder not found.");
    return 0;
}

static int Remove(string[] a)
{
    if (a.Length < 2) { Console.WriteLine("Usage: wv remove \"D:\\Folder\""); return 1; }
    if (!Ask()) return 1;
    Console.WriteLine(Folders.Remove(a[1]) ? "Removed and shown." : "Not in the list.");
    return 0;
}

static int ListAll()
{
    var l = Folders.Load();
    if (l.Count == 0) { Console.WriteLine("No folders."); return 0; }
    foreach (var p in l) Console.WriteLine((Directory.Exists(p) ? "ok   " : "gone ") + p);
    return 0;
}

static int Browser()
{
    if (!Ask()) return 1;
    Directory.CreateDirectory(WinValPaths.BrowserDir);

    var exe = new[]
    {
        @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        @"C:\Program Files\Google\Chrome\Application\chrome.exe"
    }.FirstOrDefault(File.Exists);

    if (exe is null) { Console.WriteLine("No browser found."); return 1; }

    Process.Start(new ProcessStartInfo(exe,
        "--user-data-dir=\"" + WinValPaths.BrowserDir + "\" --no-first-run --no-default-browser-check")
    { UseShellExecute = false });

    IconLink.Add(Environment.ProcessPath!, "browser");
    return 0;
}

static bool Ask()
{
    if (!Code.IsSet) { Console.WriteLine("WinVal is not set up."); return false; }
    Console.Write("Code: ");
    var sb = new System.Text.StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(true);
        if (k.Key == ConsoleKey.Enter) break;
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; }
        else sb.Append(k.KeyChar);
        Console.Write("\rCode: " + new string('*', sb.Length) + " ");
    }
    Console.WriteLine();
    if (Code.Verify(sb.ToString())) return true;
    Console.WriteLine("Wrong code.");
    return false;
}

static void Usage()
{
    Console.WriteLine("wv unlock          unlock all folders");
    Console.WriteLine("wv lock            hide all folders");
    Console.WriteLine("wv add \"D:\\X\"     add a folder");
    Console.WriteLine("wv remove \"D:\\X\"  remove a folder");
    Console.WriteLine("wv list            show the list");
    Console.WriteLine("wv browser         private browser");
    Console.WriteLine("wv status          state");
}