using System.Diagnostics;
using WinVal.App;
using WinVal.Shared;

if (args.Length == 0) { return Panel(); }

switch (args[0].ToLowerInvariant())
{
    case "unlock":  return Panel();
    case "lock":    Folders.HideAll(); IconLink.Remove(); return 0;
    case "browser": if (!Ask()) return 1; return Browser.Launch();
    case "add":     return Add(args);
    case "remove":  return Remove(args);
    case "list":    return ListAll();
    case "exit":    return Stop();
    case "status":
        Console.WriteLine(Code.IsSet ? "WinVal ready." : "WinVal not set up.");
        return 0;
    default: Usage(); return 1;
}

static int Panel()
{
    if (!File.Exists(WinValPaths.AppExe))
    {
        Console.Error.WriteLine("WinVal is not installed.");
        return 1;
    }

    if (!WinValRunning())
    {
        try
        {
            Process.Start(new ProcessStartInfo(WinValPaths.AppExe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(WinValPaths.AppExe)!
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine("Could not start WinVal.");
            return 1;
        }
    }

    long deadline = Environment.TickCount64 + 30_000;
    while (Environment.TickCount64 < deadline)
    {
        try
        {
            using var show = EventWaitHandle.OpenExisting(WinValPaths.ShowEvent);
            show.Set();
            if (!WinValRunning())
            {
                Console.Error.WriteLine("WinVal did not stay running.");
                return 1;
            }
            Console.WriteLine("WinVal is open.");
            return 0;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            Thread.Sleep(200);
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine("WinVal is running, but its window event is not available.");
            return 1;
        }
    }

    Console.Error.WriteLine("WinVal did not become ready.");
    return 1;
}

static bool WinValRunning() => Process.GetProcessesByName("WinVal").Length > 0;

static int Stop()
{
    File.WriteAllText(WinValPaths.StopFlag, "1");
    foreach (var p in Process.GetProcessesByName("WinVal"))
        try { p.Kill(); } catch { }
    Console.WriteLine("WinVal stopped. Type wv to start again.");
    return 0;
}

static int Add(string[] a)
{
    if (a.Length < 2) { Console.WriteLine("wv add \"D:\\Folder\""); return 1; }
    if (!Ask()) return 1;
    Console.WriteLine(Folders.Add(a[1]) ? "Added." : "Not found.");
    return 0;
}

static int Remove(string[] a)
{
    if (a.Length < 2) { Console.WriteLine("wv remove \"D:\\Folder\""); return 1; }
    if (!Ask()) return 1;
    Console.WriteLine(Folders.Remove(a[1]) ? "Removed." : "Not in list.");
    return 0;
}

static int ListAll()
{
    var l = Folders.Load();
    if (l.Count == 0) { Console.WriteLine("No folders."); return 0; }
    foreach (var p in l) Console.WriteLine((Directory.Exists(p) ? "ok   " : "gone ") + p);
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
    Console.WriteLine("wv                 open the panel");
    Console.WriteLine("wv lock            hide everything");
    Console.WriteLine("wv exit            stop WinVal");
    Console.WriteLine("wv add \"D:\\X\"     add a folder");
    Console.WriteLine("wv remove \"D:\\X\"  remove a folder");
    Console.WriteLine("wv list            show folders");
    Console.WriteLine("wv browser         private browser");
}