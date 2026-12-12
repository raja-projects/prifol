using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using WinVal.Shared;

namespace WinVal.Service;

internal static class Program
{
    private static void Main() => ServiceBase.Run(new Svc());
}

internal sealed class Svc : ServiceBase
{
    private Timer? _timer;

    public Svc() { ServiceName = WinValPaths.ServiceName; }

    protected override void OnStart(string[] args) => _timer = new Timer(_ => Tick(), null, 0, 15_000);

    protected override void OnStop() => _timer?.Dispose();

    private static void Tick()
    {
        Repair();
        if (File.Exists(WinValPaths.StopFlag)) return;
        if (Process.GetProcessesByName("WinVal").Length > 0) return;
        Launch();
    }

    private static void Repair()
    {
        Directory.CreateDirectory(WinValPaths.Backup);
        foreach (var name in new[] { "WinVal.exe", "wv.exe", "WinValSvc.exe" })
        {
            var live = Path.Combine(WinValPaths.Root, name);
            var copy = Path.Combine(WinValPaths.Backup, name);
            if (!File.Exists(copy)) continue;
            if (!File.Exists(live))
                try { File.Copy(copy, live, true); } catch { }
        }
    }

    private static void Launch()
    {
        if (!File.Exists(WinValPaths.AppExe)) return;

        var sid = WTSGetActiveConsoleSessionId();
        if (sid == 0xFFFFFFFF) return;
        if (!WTSQueryUserToken(sid, out var tok)) return;

        try
        {
            if (!DuplicateTokenEx(tok, 0x02000000, IntPtr.Zero, 2, 1, out var dup)) return;
            var si = new STARTUPINFO();
            si.cb = Marshal.SizeOf<STARTUPINFO>();
            si.lpDesktop = "winsta0\\default";
            CreateProcessAsUser(dup, WinValPaths.AppExe, null, IntPtr.Zero, IntPtr.Zero,
                false, 0x00000008, IntPtr.Zero, WinValPaths.Root, ref si, out _);
        }
        finally { CloseHandle(tok); }
    }

    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll")] private static extern bool WTSQueryUserToken(uint s, out IntPtr t);
    [DllImport("advapi32.dll")] private static extern bool DuplicateTokenEx(IntPtr e, uint acc, IntPtr sa, int lvl, int type, out IntPtr n);
    [DllImport("advapi32.dll")] private static extern bool CreateProcessAsUser(IntPtr t, string? app, string? cmd,
        IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string? dir, ref STARTUPINFO si, out IntPtr pi);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public int dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
}