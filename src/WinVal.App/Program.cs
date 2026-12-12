using System.Diagnostics;
using WinVal.Shared;

namespace WinVal.App;

internal static class Program
{
    private static NotifyIcon _tray = null!;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--selftest")) return SelfTest();

        using var mutex = new Mutex(true, @"Local\WinVal.Single", out var first);
        if (!first) return 0;

        WinValPaths.Ensure();
        ApplicationConfiguration.Initialize();

        if (!Code.IsSet)
        {
            using var f = new SetupForm();
            if (f.ShowDialog() != DialogResult.OK) return 0;
        }

        var menu = new ContextMenuStrip();
        menu.Items.Add("Unlock folder", null, (_, _) => Run("unlock"));
        menu.Items.Add("Lock folder now", null, (_, _) => Run("lock"));
        menu.Items.Add("Open private browser", null, (_, _) => Run("browser"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Status: Protected", null, (_, _) => { });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Application.Exit());

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "WinVal - Protected",
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.DoubleClick += (_, _) => Run("unlock");

        Application.Run();
        _tray.Visible = false;
        return 0;
    }

    private static void Run(string arg)
    {
        if (!File.Exists(WinValPaths.CliExe)) return;
        Process.Start(new ProcessStartInfo(WinValPaths.CliExe, arg) { UseShellExecute = false });
    }

    private static int SelfTest()
    {
        WinValPaths.Ensure();
        foreach (var p in new[] { WinValPaths.Root, WinValPaths.StoreDir, WinValPaths.LogsDir })
        {
            if (!Directory.Exists(p)) { Console.Error.WriteLine("FAIL " + p); return 1; }
            Console.WriteLine("ok   " + p);
        }
        return 0;
    }
}