using System.Diagnostics;
using System.Text;

namespace WinVal.VaultOnly;

// Thin runner for the independently verified read-only vendor diagnostic, not a driver/API hook.
public sealed class PinnedStatusProbe(string fullProgramPath) : IStatusProbe
{
    public CommandResult Query(string argument)
    {
        if (argument != "/list" && (argument.Length != 2 || argument[0] is < 'A' or > 'Z' || argument[1] != ':'))
            throw new ArgumentException("Unsupported diagnostic operation.", nameof(argument));
        using var verified = LaunchPlan.HoldVerifiedExecutable(fullProgramPath, LaunchPlan.StatusHash);
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo(fullProgramPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false, true),
                StandardErrorEncoding = new UTF8Encoding(false, true),
            }
        };
        p.StartInfo.ArgumentList.Add(argument);
        if (!p.Start()) throw new IOException("Unable to start the approved status diagnostic.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            return CompleteAsync(p, deadline.Token).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is OperationCanceledException or DecoderFallbackException or InvalidDataException)
        {
            if (!p.HasExited)
            {
                try { p.Kill(); } // Only this read-only helper instance; never the app, vendor UI, or driver.
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            throw new IOException("The status diagnostic did not provide safe output.", e);
        }
    }

    private static async Task<CommandResult> CompleteAsync(Process p, CancellationToken token)
    {
        var result = ReadBounded(p.StandardOutput, token);
        var errors = ReadBounded(p.StandardError, token);
        await p.WaitForExitAsync(token).ConfigureAwait(false);
        return new(p.ExitCode, await result.ConfigureAwait(false), (await errors.ConfigureAwait(false)).Length == 0);
    }

    private static async Task<string> ReadBounded(StreamReader input, CancellationToken token)
    {
        var data = new StringBuilder();
        var buffer = new char[4096];
        for (;;)
        {
            int n = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (n == 0) return data.ToString();
            if (data.Length + n > 65536) throw new InvalidDataException("Oversized diagnostic output.");
            data.Append(buffer, 0, n);
        }
    }
}
