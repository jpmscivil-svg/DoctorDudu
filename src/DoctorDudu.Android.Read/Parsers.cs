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

/// <summary>
/// Splits a batch read's output back into its parts with each part's own exit code (DD-098). Null unless every
/// numbered separator appears exactly once, in order, and nothing follows the last one.
/// </summary>
public static class BatchOutput
{
    public static IReadOnlyList<(string Stdout, int ExitCode)>? Split(string stdout, int parts)
    {
        var result = new List<(string, int)>();
        var current = new System.Text.StringBuilder();
        var lines = stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        var last = lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        for (var k = 0; k < last; k++)
        {
            var line = lines[k];
            if (line.StartsWith(Transport.Adb.ShellCommand.BatchSeparator, StringComparison.Ordinal))
            {
                var bits = line[Transport.Adb.ShellCommand.BatchSeparator.Length..].Split(' ');
                if (bits.Length != 2 || !int.TryParse(bits[0], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n != result.Count + 1
                    || !int.TryParse(bits[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code))
                    return null;
                result.Add((current.ToString(), code));
                current.Clear();
                continue;
            }
            current.Append(line).Append('\n');
        }
        return result.Count == parts && current.Length == 0 ? result : null;
    }
}

public static class PackageListParser
{
    public sealed record Result(IReadOnlyList<string> Packages, int RejectedLines);

    /// <summary>
    /// Android's own framework package, listed on every box as "package:android". It has no dot, so it is not a valid
    /// app id for Doctor Dudu (never shown, never a change target), but it is a legitimate line: not a rejection.
    /// Found on the G4c emulator, where treating it as a rejection made every package list "incomplete".
    /// </summary>
    public const string Framework = "android";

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
            if (id == Framework && seen.Add(id)) continue;
            if (!PackageId.IsValid(id) || !seen.Add(id)) { rejected++; continue; }
            packages.Add(id);
        }
        return new Result(packages, rejected);
    }
}

public sealed record PackageDumpResult(ObservationStatus Status, PackageObservation? Package, string? Problem)
{
    /// <summary>The output had no block for the package. This alone never proves the app is gone (DD-087): only a complete package list can.</summary>
    public bool NoBlock { get; init; }
    /// <summary>The app's Linux user id ("userId=" in the dump), used to match network and memory figures to apps.</summary>
    public int? Uid { get; init; }
}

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
        if (sectionStart < 0) return new(ObservationStatus.ParseError, null, "No Packages: section.") { NoBlock = true };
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
        if (blocks.Count == 0) return new(ObservationStatus.ParseError, null, "Package not listed in the Packages: section.") { NoBlock = true };
        if (blocks.Count > 1) return Fail(ObservationStatus.Ambiguous, "Package listed more than once.");

        var start = blocks[0] + 1;
        var end = sectionEnd;
        for (var i = start; i < sectionEnd; i++)
        {
            if (lines[i].StartsWith("  Package [", StringComparison.Ordinal)) { end = i; break; }
        }
        return ParseBlock(lines, start, end, packageId, userId, source, at);
    }

    /// <summary>
    /// One pass over "dumpsys package packages" (every package in one read): indexes the single top-level
    /// Packages: section and parses each wanted block with exactly the same rules as <see cref="Parse"/>.
    /// A package listed twice is Ambiguous; one not listed is Absent (the caller re-reads it on its own).
    /// Returns null if the output as a whole cannot be trusted.
    /// </summary>
    public static IReadOnlyDictionary<string, PackageDumpResult>? ParseAll(string stdout, IReadOnlyCollection<string> packageIds, int userId, string source, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(packageIds);
        if (stdout.Contains('\0')) return null;
        var lines = Lines.Split(stdout);
        var sectionStart = Array.IndexOf(lines, "Packages:");
        if (sectionStart < 0 || Array.IndexOf(lines, "Packages:", sectionStart + 1) >= 0) return null;
        var sectionEnd = lines.Length;
        for (var i = sectionStart + 1; i < lines.Length; i++)
            if (lines[i].Length > 0 && lines[i][0] != ' ') { sectionEnd = i; break; }

        var wanted = new HashSet<string>(packageIds, StringComparer.Ordinal);
        var headers = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var all = new List<int>();
        for (var i = sectionStart + 1; i < sectionEnd; i++)
        {
            if (!lines[i].StartsWith("  Package [", StringComparison.Ordinal)) continue;
            all.Add(i);
            var m = PackageHeader().Match(lines[i]);
            if (!m.Success) continue;
            var id = m.Groups["id"].Value;
            if (!wanted.Contains(id)) continue;
            if (!headers.TryGetValue(id, out var list)) headers[id] = list = [];
            list.Add(i);
        }

        var results = new Dictionary<string, PackageDumpResult>(StringComparer.Ordinal);
        foreach (var id in wanted)
        {
            if (!headers.TryGetValue(id, out var found)) { results[id] = new(ObservationStatus.ParseError, null, "Package not listed in the bulk read.") { NoBlock = true }; continue; }
            if (found.Count > 1) { results[id] = Fail(ObservationStatus.Ambiguous, "Package listed more than once."); continue; }
            var next = all.BinarySearch(found[0]) + 1;
            var end = next < all.Count ? all[next] : sectionEnd;
            results[id] = ParseBlock(lines, found[0] + 1, end, id, userId, source, at);
        }
        return results;
    }

    private static PackageDumpResult ParseBlock(string[] lines, int start, int end, string packageId, int userId, string source, DateTimeOffset at)
    {
        string? versionName = null;
        long? versionCode = null;
        bool? isSystem = null;
        int? appUid = null;
        Dictionary<string, string>? user = null;
        var userLines = 0;
        // Install evidence (DD-117): each field once; a repeat makes the install unknown, not the whole block.
        string? codePath = null, firstInstall = null, lastUpdate = null;
        var installRepeated = false;

        for (var i = start; i < end; i++)
        {
            var line = lines[i];
            // Each scalar field once: a block that repeats one cannot be trusted (DD-100).
            if (line.StartsWith("    versionName=", StringComparison.Ordinal))
            {
                if (versionName is not null) return Fail(ObservationStatus.Ambiguous, "versionName appears twice.");
                versionName = line["    versionName=".Length..];
            }
            else if (line.StartsWith("    versionCode=", StringComparison.Ordinal))
            {
                if (versionCode is not null) return Fail(ObservationStatus.Ambiguous, "versionCode appears twice.");
                var token = line["    versionCode=".Length..].Split(' ')[0];
                if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var vc)) return Fail(ObservationStatus.ParseError, "Malformed versionCode.");
                versionCode = vc;
            }
            else if (line.StartsWith("    userId=", StringComparison.Ordinal))
            {
                if (appUid is not null) return Fail(ObservationStatus.Ambiguous, "userId appears twice.");
                if (int.TryParse(line["    userId=".Length..].Split(' ')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var au)) appUid = au;
            }
            else if (line.StartsWith("    codePath=", StringComparison.Ordinal))
            {
                installRepeated |= codePath is not null;
                codePath = line["    codePath=".Length..];
            }
            else if (line.StartsWith("    firstInstallTime=", StringComparison.Ordinal))
            {
                installRepeated |= firstInstall is not null;
                firstInstall = line["    firstInstallTime=".Length..];
            }
            else if (line.StartsWith("    lastUpdateTime=", StringComparison.Ordinal))
            {
                installRepeated |= lastUpdate is not null;
                lastUpdate = line["    lastUpdateTime=".Length..];
            }
            else if (line.StartsWith("    pkgFlags=[", StringComparison.Ordinal))
            {
                if (isSystem is not null) return Fail(ObservationStatus.Ambiguous, "pkgFlags appears twice.");
                isSystem = line.Contains(" SYSTEM ", StringComparison.Ordinal);
            }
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
            isSystem.Value, versionName, versionCode, source, at)
        {
            Install = !installRepeated && codePath is { Length: > 0 } && firstInstall is { Length: > 0 } && lastUpdate is { Length: > 0 }
                ? new InstallEvidence(codePath, firstInstall, lastUpdate) : null,
        };
        return new(ObservationStatus.Observed, obs, null) { Uid = appUid };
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

public sealed record AppStorage(string PackageId, long AppBytes, long DataBytes, long CacheBytes)
{
    public long Total => AppBytes + DataBytes + CacheBytes;
}

/// <summary>Android's own storage breakdown. Android refreshes it occasionally in the background, so it can be a few days old.</summary>
public sealed record StorageBreakdown(
    long AppsBytes, long AppDataBytes, long AppCacheBytes, long PhotosBytes, long VideosBytes, long AudioBytes,
    long DownloadsBytes, long SystemBytes, long OtherBytes, IReadOnlyList<AppStorage> Apps);

/// <summary>
/// Parses "dumpsys diskstats" (DiskStatsService.java, Android 9): "App Size: n", ... then JSON arrays
/// "Package Names: [...]", "App Sizes: [...]", "App Data Sizes: [...]", "Cache Sizes: [...]" of equal length.
/// </summary>
public static class DiskStatsParser
{
    public static StorageBreakdown? Parse(string stdout)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            var i = raw.IndexOf(": ", StringComparison.Ordinal);
            if (i > 0) map.TryAdd(raw[..i].Trim(), raw[(i + 2)..].Trim());
        }
        long N(string key) => map.TryGetValue(key, out var v) && long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
        var totals = new[] { "App Size", "App Data Size", "App Cache Size", "Photos Size", "Videos Size", "Audio Size", "Downloads Size", "System Size", "Other Size" }.Select(N).ToArray();
        if (totals.Any(t => t < 0)) return null;

        var apps = new List<AppStorage>();
        try
        {
            var names = Arr(map, "Package Names")?.Select(e => e.GetString() ?? "").ToList();
            var sizes = Arr(map, "App Sizes")?.Select(e => e.GetInt64()).ToList();
            var data = Arr(map, "App Data Sizes")?.Select(e => e.GetInt64()).ToList();
            var cache = Arr(map, "Cache Sizes")?.Select(e => e.GetInt64()).ToList();
            if (names is not null && sizes is not null && data is not null && cache is not null &&
                names.Count == sizes.Count && names.Count == data.Count && names.Count == cache.Count)
                for (var k = 0; k < names.Count; k++)
                {
                    // The framework ("android") is legitimate and not an app; other names that are not app ids are dropped
                    // (this list is informational only). A repeated app means the list is not understood: none is used (DD-120).
                    if (names[k] == PackageListParser.Framework || !PackageId.IsValid(names[k])) continue;
                    if (apps.Any(a => a.PackageId == names[k])) { apps.Clear(); break; }
                    apps.Add(new AppStorage(names[k], sizes[k], data[k], cache[k]));
                }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            apps.Clear();
        }
        return new StorageBreakdown(totals[0], totals[1], totals[2], totals[3], totals[4], totals[5], totals[6], totals[7], totals[8], apps);
    }

    private static List<System.Text.Json.JsonElement>? Arr(Dictionary<string, string> map, string key)
    {
        if (!map.TryGetValue(key, out var v) || !v.StartsWith('[')) return null;
        using var doc = System.Text.Json.JsonDocument.Parse(v);
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }
}

/// <summary>How Android ranks a process (dumpsys meminfo "Total PSS by OOM adjustment"), in plain words.</summary>
public enum ProcessRole { Unknown, AndroidCore, OnScreen, Noticeable, Background, Home, LastUsed, Cached }

public sealed record ProcessMemory(string Name, long Kb)
{
    public ProcessRole Role { get; init; } = ProcessRole.Unknown;
}

/// <summary>
/// Parses "dumpsys meminfo": the "Total PSS by process:" list (lines like "    123,456K: com.app (pid 123 / activities)"),
/// and the "Total PSS by OOM adjustment:" groups (Native, System, Persistent, Foreground, Visible, Perceptible,
/// Heavy Weight, Backup, A Services, Home, Previous, B Services, Cached), each followed by its processes.
/// </summary>
public static partial class MemoryByProcessParser
{
    public static IReadOnlyList<ProcessMemory>? Parse(string stdout, int top = int.MaxValue)
    {
        var lines = stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        var start = Array.FindIndex(lines, l => l.Trim() == "Total PSS by process:");
        if (start < 0) return null;
        var list = new List<ProcessMemory>();
        for (var i = start + 1; i < lines.Length; i++)
        {
            var m = PssLine().Match(lines[i]);
            if (!m.Success) break;
            if (Kb(m.Groups["kb"].Value) is { } kb) list.Add(new ProcessMemory(m.Groups["name"].Value, kb));
        }

        var roles = new Dictionary<string, ProcessRole>(StringComparer.Ordinal);
        var oom = Array.FindIndex(lines, l => l.Trim() == "Total PSS by OOM adjustment:");
        if (oom >= 0)
        {
            var role = ProcessRole.Unknown;
            for (var i = oom + 1; i < lines.Length; i++)
            {
                var m = OomLine().Match(lines[i]);
                if (!m.Success) break;
                var label = m.Groups["label"].Value.Trim();
                var pid = label.IndexOf(" (pid ", StringComparison.Ordinal);
                if (pid < 0) role = RoleFor(label);
                else roles.TryAdd(label[..pid], role);
            }
        }
        return list.Select(p => roles.TryGetValue(p.Name, out var r) ? p with { Role = r } : p)
            .OrderByDescending(p => p.Kb).Take(top).ToList();
    }

    public static ProcessRole RoleFor(string group) => group switch
    {
        "Native" or "System" or "Persistent" or "Persistent Service" => ProcessRole.AndroidCore,
        "Foreground" or "Visible" => ProcessRole.OnScreen,
        "Perceptible" => ProcessRole.Noticeable,
        "Heavy Weight" or "Backup" or "A Services" or "B Services" => ProcessRole.Background,
        "Home" => ProcessRole.Home,
        "Previous" => ProcessRole.LastUsed,
        "Cached" => ProcessRole.Cached,
        _ => ProcessRole.Unknown,
    };

    private static long? Kb(string s) =>
        long.TryParse(s.Replace(",", "", StringComparison.Ordinal), NumberStyles.None, CultureInfo.InvariantCulture, out var kb) ? kb : null;

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s+(?<kb>[\d,]+)K: (?<name>[^\s(]+)")]
    private static partial System.Text.RegularExpressions.Regex PssLine();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s+(?<kb>[\d,]+)K: (?<label>.+)$")]
    private static partial System.Text.RegularExpressions.Regex OomLine();
}
