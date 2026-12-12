using System.Diagnostics;
using WinVal.Shared;

namespace WinVal.App;

internal static class Program
{
    private static NotifyIcon _tray = null!;
    private static MainForm? _panel;
    private static volatile bool _want;
    private static EventWaitHandle _show = null!;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--selftest")) return SelfTest();

        WinValPaths.Ensure();

        if (args.Contains("--panel"))
        {
            try { EventWaitHandle.OpenExisting(@"Local\WinVal.Show").Set(); return 0; } catch { }
        }

        using var mutex = new Mutex(true, @"Local\WinVal.Single", out var first);
        if (!first) return 0;

        ApplicationConfiguration.Initialize();

        _show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\WinVal.Show");
        new Thread(() => { while (true) { _show.WaitOne(); _want = true; } }) { IsBackground = true }.Start();

        var pump = new System.Windows.Forms.Timer { Interval = 400 };
        pump.Tick += (_, _) => { if (!_want) return; _want = false; ShowPanel(); };
        pump.Start();

        if (!Code.IsSet)
        {
            using var f = new SetupForm();
            if (f.ShowDialog() != DialogResult.OK) return 0;
        }

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open panel", null, (_, _) => ShowPanel());
        menu.Items.Add("Lock all now", null, (_, _) => { Folders.HideAll(); IconLink.Remove(); });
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
        _tray.DoubleClick += (_, _) => ShowPanel();

        Application.Run();
        _tray.Visible = false;
        return 0;
    }

    private static void ShowPanel()
    {
        if (_panel is null || _panel.IsDisposed) { _panel = new MainForm(); _panel.Show(); }
        else { _panel.Activate(); }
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