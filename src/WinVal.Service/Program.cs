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

    protected override void OnStart(string[] args) => _timer = new Timer(_ => Ensure(), null, 0, 30_000);

    protected override void OnStop() => _timer?.Dispose();

    private static void Ensure()
    {
        if (Process.GetProcessesByName("WinVal").Length > 0) return;

        var sid = WTSGetActiveConsoleSessionId();
        if (sid == 0xFFFFFFFF) return;
        if (!WTSQueryUserToken(sid, out var tok)) return;

        try
        {
            if (!DuplicateTokenEx(tok, 0x02000000, IntPtr.Zero, 2, 1, out var dup)) return;
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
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
        public int cb; public string? r1, r2, r3; public int x, y, w, h, cx, cy, fx, fy, fill;
        public int flags; public short s1, s2; public IntPtr r4, i1, o1, o2; public int cp;
    }
}