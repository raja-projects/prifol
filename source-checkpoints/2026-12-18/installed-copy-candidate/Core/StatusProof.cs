using System.Text.RegularExpressions;

namespace WinVal.VaultOnly;

public enum VaultStatus { Unknown, Locked, Unlocked }
public sealed record MountedVolume(char Letter, string Path, string Id, bool Hidden, bool ReadOnly);
public sealed record Inventory(IReadOnlyList<MountedVolume> Volumes);
public readonly record struct CommandResult(int ExitCode, string Stdout, bool StderrEmpty = true);
public interface IStatusProbe
{
    // Only /list and one drive argument are issued by this module.
    CommandResult Query(string argument);
}

public readonly record struct VaultObservation(VaultStatus Status, char? Letter = null);
public static class StatusProof
{
    private const int MaxOutput = 65536;
    // This text format is tied to an independently pinned, Authenticode-verified VeraStatus 1.5 binary.
    private const string HelperVersion = "Version 1.5 - Copyright (c) 2016-2025 IDRIX";
    private const string NoMounts = "Mounted volumes: \rNo volumes are currently mounted on this machine.";
    private static readonly Regex ListShape = new(@"^Mounted volumes: (?<list>(?:[A-Z]:, )+)\x08\x08  $", RegexOptions.CultureInvariant);
    private static readonly Regex IdShape = new(@"^[0-9A-F]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex LocalPath = new(@"^[A-Za-z]:\\[!-~ ]+$", RegexOptions.CultureInvariant);

    public static VaultObservation Read(IStatusProbe p, string expectedLocalPath, string expectedId)
    {
        string? target = Normalize(expectedLocalPath);
        if (target is null || !IsId(expectedId)) return new(VaultStatus.Unknown);
        try
        {
            var a = ReadOne(p);
            var b = ReadOne(p);
            return Classify(a, b, target, expectedId);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            return new(VaultStatus.Unknown);
        }
    }

    public static VaultObservation Classify(Inventory? first, Inventory? second, string expectedLocalPath, string expectedId)
    {
        string? target = Normalize(expectedLocalPath);
        if (target is null || !IsId(expectedId) || first is null || second is null ||
            !first.Volumes.SequenceEqual(second.Volumes))
            return new(VaultStatus.Unknown);
        var candidates = first.Volumes.Where(v =>
            string.Equals(target, Normalize(v.Path), StringComparison.OrdinalIgnoreCase) || v.Id == expectedId).ToArray();
        // The driver sometimes reports a native device or a path we cannot losslessly qualify.
        // An unrecognized entry prevents claiming the configured file is absent.
        if (first.Volumes.Any(v => Normalize(v.Path) is null)) return new(VaultStatus.Unknown);
        if (candidates.Length == 0) return new(VaultStatus.Locked);
        if (candidates.Length != 1) return new(VaultStatus.Unknown);
        var owned = candidates[0];
        return string.Equals(target, Normalize(owned.Path), StringComparison.Ordinal) &&
               owned.Id == expectedId && !owned.Hidden && !owned.ReadOnly
            ? new(VaultStatus.Unlocked, owned.Letter)
            : new(VaultStatus.Unknown);
    }

    public static Inventory? ReadOne(IStatusProbe p)
    {
        var list = List(p.Query("/list"));
        if (list is null) return null;
        var rows = new List<MountedVolume>();
        foreach (char l in list)
        {
            var row = Row(p.Query(l + ":"), l);
            if (row is null) return null;
            rows.Add(row);
        }
        return new(rows);
    }

    public static char[]? List(CommandResult result)
    {
        var lines = Lines(result);
        if (lines is null) return null;
        var records = lines.Where(l => l.StartsWith("Mounted volumes:", StringComparison.Ordinal)).ToArray();
        if (records.Length != 1) return null;
        if (records[0] == NoMounts) return Array.Empty<char>();
        var m = ListShape.Match(records[0]);
        if (!m.Success) return null;
        var letters = m.Groups["list"].Value.Chunk(4).Select(chunk => chunk[0]).ToArray();
        return letters.Length == letters.Distinct().Count() && letters.SequenceEqual(letters.Order()) ? letters : null;
    }

    public static MountedVolume? Row(CommandResult result, char expectedLetter)
    {
        var lines = Lines(result);
        if (lines is null) return null;
        string? Get(string prefix)
        {
            var records = lines.Where(l => l.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            return records.Length == 1 ? records[0][prefix.Length..] : null;
        }
        string? letter = Get("Drive Letter: "), device = Get("Virtual Device: "), path = Get("Volume: "),
            id = Get("Volume ID: "), hidden = Get("Hidden Volume: "), ro = Get("Read Only: ");
        if (letter != expectedLetter.ToString() || device != @"\Device\VeraCryptVolume" + expectedLetter ||
            path is null || Normalize(path) is null || !IsId(id) ||
            hidden is not ("Yes" or "No") || ro is not ("Yes" or "No"))
            return null;
        return new(expectedLetter, path, id!, hidden == "Yes", ro == "Yes");
    }

    public static bool IsId(string? id) => id is not null && IdShape.IsMatch(id) && id.Any(c => c != '0');

    // Deliberately narrow preview support. Do not fold case, substitute a short name,
    // resolve a network path, replace unreadable bytes, or confuse an NT device and a DOS file.
    public static string? Normalize(string value)
    {
        if (value.StartsWith(@"\??\", StringComparison.Ordinal) || value.StartsWith(@"\\?\", StringComparison.Ordinal))
            value = value[4..];
        if (!LocalPath.IsMatch(value) || value.IndexOfAny(['"', '<', '>', '|', '?', '*', '/'], 2) >= 0 ||
            value.AsSpan(2).Contains(':'))
            return null;
        var parts = value[3..].Split('\\');
        if (parts.Any(s => s.Length == 0 || s is "." or ".." || s.EndsWith('.') || s.EndsWith(' ')))
            return null;
        return char.ToUpperInvariant(value[0]) + value[1..];
    }

    private static string[]? Lines(CommandResult result)
    {
        if (result.ExitCode != 0 || !result.StderrEmpty || string.IsNullOrEmpty(result.Stdout) ||
            result.Stdout.Length > MaxOutput ||
            result.Stdout.Any(c => c is not ('\r' or '\n' or '\b') && (c < ' ' || c > '~')))
            return null;
        var lines = result.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return lines.Count(l => l == HelperVersion) == 1 &&
               lines.Count(l => l == "VeraCrypt driver version: 1.26") == 1 ? lines : null;
    }
}

