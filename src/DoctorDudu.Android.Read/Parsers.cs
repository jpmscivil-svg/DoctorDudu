using System.Globalization;
using System.Text.RegularExpressions;
using DoctorDudu.Domain;

namespace DoctorDudu.Android.Read;

internal static class Lines
{
    public static string[] Split(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }
}

public static class GetPropParser
{
    /// <summary>getprop prints the value and a newline; an unset property prints an empty line.</summary>
    public static (ObservationStatus Status, string? Value) Parse(string stdout)
    {
        if (stdout.Contains('\0')) return (ObservationStatus.ParseError, null);
        var lines = Lines.Split(stdout);
        if (lines.Length > 1) return (ObservationStatus.ParseError, null);
        var value = lines.Length == 0 ? "" : lines[0];
        return value.Length == 0 ? (ObservationStatus.Absent, null) : (ObservationStatus.Observed, value);
    }
}

public static class PackageListParser
{
    public sealed record Result(IReadOnlyList<string> Packages, int RejectedLines);

    public static Result Parse(string stdout)
    {
        var packages = new List<string>();
        var rejected = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in Lines.Split(stdout))
        {
            if (line.Length == 0) continue;
            if (!line.StartsWith("package:", StringComparison.Ordinal)) { rejected++; continue; }
            var id = line["package:".Length..];
            if (!PackageId.IsValid(id) || !seen.Add(id)) { rejected++; continue; }
            packages.Add(id);
        }
        return new Result(packages, rejected);
    }
}

public sealed record PackageDumpResult(ObservationStatus Status, PackageObservation? Package, string? Problem);

/// <summary>
/// Strict parser for "dumpsys package &lt;id&gt;" (architecture 15 §4, finding DD-049):
/// only the top-level "Packages:" section; exactly one "  Package [id] (hash):" block for the exact id;
/// exactly one "    User N:" line for the requested user; key=value tokens with unknown keys ignored;
/// "enabled" and "installed" required. Anything else fails closed.
/// </summary>
public static partial class PackageDumpParser
{
    [GeneratedRegex(@"^  Package \[(?<id>[^\]]+)\] \([0-9a-fA-F]+\):$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageHeader();

    [GeneratedRegex(@"^    User (?<user>\d+): (?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex UserLine();

    public static PackageDumpResult Parse(string stdout, string packageId, int userId, string source, DateTimeOffset at)
    {
        PackageId.Require(packageId);
        if (stdout.Contains('\0')) return Fail(ObservationStatus.ParseError, "Output contains NUL.");
        var lines = Lines.Split(stdout);

        var sectionStart = Array.IndexOf(lines, "Packages:");
        if (sectionStart < 0) return new(ObservationStatus.Absent, null, "No Packages: section (package not installed).");
        if (Array.IndexOf(lines, "Packages:", sectionStart + 1) >= 0) return Fail(ObservationStatus.Ambiguous, "More than one Packages: section.");

        var sectionEnd = lines.Length;
        for (var i = sectionStart + 1; i < lines.Length; i++)
        {
            if (lines[i].Length > 0 && lines[i][0] != ' ') { sectionEnd = i; break; }
        }

        var blocks = new List<int>();
        for (var i = sectionStart + 1; i < sectionEnd; i++)
        {
            var m = PackageHeader().Match(lines[i]);
            if (m.Success && m.Groups["id"].Value == packageId) blocks.Add(i);
        }
        if (blocks.Count == 0) return new(ObservationStatus.Absent, null, "Package not listed.");
        if (blocks.Count > 1) return Fail(ObservationStatus.Ambiguous, "Package listed more than once.");

        var start = blocks[0] + 1;
        var end = sectionEnd;
        for (var i = start; i < sectionEnd; i++)
        {
            if (lines[i].StartsWith("  Package [", StringComparison.Ordinal)) { end = i; break; }
        }

        string? versionName = null;
        long? versionCode = null;
        bool? isSystem = null;
        Dictionary<string, string>? user = null;
        var userLines = 0;

        for (var i = start; i < end; i++)
        {
            var line = lines[i];
            if (line.StartsWith("    versionName=", StringComparison.Ordinal))
                versionName = line["    versionName=".Length..];
            else if (line.StartsWith("    versionCode=", StringComparison.Ordinal))
            {
                var token = line["    versionCode=".Length..].Split(' ')[0];
                if (long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var vc)) versionCode = vc;
            }
            else if (line.StartsWith("    pkgFlags=[", StringComparison.Ordinal))
                isSystem = line.Contains(" SYSTEM ", StringComparison.Ordinal);
            else
            {
                var m = UserLine().Match(line);
                if (!m.Success || !int.TryParse(m.Groups["user"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) || uid != userId) continue;
                userLines++;
                user = ParseKeyValues(m.Groups["rest"].Value);
                if (user is null) return Fail(ObservationStatus.Ambiguous, "Duplicate or malformed keys in user line.");
            }
        }

        if (userLines == 0) return Fail(ObservationStatus.ParseError, $"No state line for user {userId}.");
        if (userLines > 1) return Fail(ObservationStatus.Ambiguous, $"Several state lines for user {userId}.");
        if (isSystem is null) return Fail(ObservationStatus.ParseError, "Missing pkgFlags.");
        if (!user!.TryGetValue("enabled", out var enabledText) ||
            !int.TryParse(enabledText, NumberStyles.None, CultureInfo.InvariantCulture, out var enabled) ||
            !Enum.IsDefined((EnabledState)enabled))
            return Fail(ObservationStatus.ParseError, "Missing or invalid enabled state.");
        if (!user.TryGetValue("installed", out var installedText) || installedText is not ("true" or "false"))
            return Fail(ObservationStatus.ParseError, "Missing or invalid installed flag.");

        var obs = new PackageObservation(packageId, userId, (EnabledState)enabled, installedText == "true",
            isSystem.Value, versionName, versionCode, source, at);
        return new(ObservationStatus.Observed, obs, null);
    }

    private static Dictionary<string, string>? ParseKeyValues(string rest)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in rest.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0) return null;
            if (!map.TryAdd(token[..eq], token[(eq + 1)..])) return null;
        }
        return map;
    }

    private static PackageDumpResult Fail(ObservationStatus status, string problem) => new(status, null, problem);
}

public static class SettingParser
{
    /// <summary>
    /// "settings get" prints the word null both for an absent key and for a stored literal "null"
    /// (SettingsService.java:336), so that case is Ambiguous, never Absent (finding DD-030).
    /// </summary>
    public static (ObservationStatus Status, string? Value) Parse(string stdout)
    {
        var lines = Lines.Split(stdout);
        if (lines.Length != 1 || stdout.Contains('\0')) return (ObservationStatus.ParseError, null);
        return lines[0] == "null" ? (ObservationStatus.Ambiguous, null) : (ObservationStatus.Observed, lines[0]);
    }
}

public sealed record MemorySnapshot(long TotalKb, long AvailableKb);

public static class MemInfoParser
{
    public static MemorySnapshot? Parse(string stdout)
    {
        long? total = null, available = null;
        foreach (var line in Lines.Split(stdout))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || parts[2] != "kB") continue;
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var v)) continue;
            if (parts[0] == "MemTotal:") total = v;
            else if (parts[0] == "MemAvailable:") available = v;
        }
        return total is > 0 && available is >= 0 && available <= total ? new MemorySnapshot(total.Value, available.Value) : null;
    }
}

public sealed record StorageSnapshot(long SizeKb, long UsedKb, long AvailableKb);

public static class DfParser
{
    public static StorageSnapshot? Parse(string stdout)
    {
        var lines = Lines.Split(stdout);
        if (lines.Length != 2 || !lines[0].StartsWith("Filesystem", StringComparison.Ordinal)) return null;
        var parts = lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 6 || parts[^1] != "/data") return null;
        return long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) &&
               long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var used) &&
               long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var avail)
            ? new StorageSnapshot(size, used, avail)
            : null;
    }
}
