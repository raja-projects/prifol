using System.Diagnostics;
using WinVal.Shared;

namespace WinVal.App;

public static class Browser
{
    public static int Launch()
    {
        Directory.CreateDirectory(WinValPaths.BrowserDir);

        var exe = new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe"
        }.FirstOrDefault(File.Exists);

        if (exe is null) return 1;

        Process.Start(new ProcessStartInfo(exe,
            "--user-data-dir=\"" + WinValPaths.BrowserDir + "\" --no-first-run --no-default-browser-check")
        { UseShellExecute = false });

        IconLink.Add(WinValPaths.CliExe, "browser");
        return 0;
    }
}