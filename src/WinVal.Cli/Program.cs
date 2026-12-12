using System.Diagnostics;
using WinVal.App;
using WinVal.Shared;

if (args.Length == 0) { Usage(); return 1; }

switch (args[0].ToLowerInvariant())
{
    case "unlock":  return Unlock();
    case "lock":    Lock(); return 0;
    case "browser": return Browser();
    case "status":
        Console.WriteLine(Code.IsSet ? "WinVal ready. Folder locked." : "WinVal not set up.");
        return 0;
    default: Usage(); return 1;
}

static int Unlock()
{
    if (!Ask()) return 1;
    var d = new DirectoryInfo(WinValPaths.StoreDir);
    if (d.Exists) d.Attributes &= ~(FileAttributes.Hidden | FileAttributes.System);
    Process.Start(new ProcessStartInfo("explorer.exe", WinValPaths.StoreDir) { UseShellExecute = true });
    return 0;
}

static void Lock()
{
    var d = new DirectoryInfo(WinValPaths.StoreDir);
    if (d.Exists) d.Attributes |= FileAttributes.Hidden | FileAttributes.System;
    IconLink.Remove();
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
    Console.WriteLine("wv unlock   open the folder");
    Console.WriteLine("wv lock     hide the folder");
    Console.WriteLine("wv browser  open the private browser");
    Console.WriteLine("wv status   show state");
}