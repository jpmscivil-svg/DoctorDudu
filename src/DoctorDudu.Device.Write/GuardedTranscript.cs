using System.Globalization;
using System.Text.RegularExpressions;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;
using DoctorDudu.Domain;

namespace DoctorDudu.Device.Write;

/// <summary>
/// Strict reading of one guarded session's stdout (DD-104, DD-113, DD-114, DD-116). Frames are whole lines carrying the
/// session's random tag, with an exact number of integer arguments each. Every expected frame appears exactly once, in
/// order, and nothing else tagged may appear. Before COMMIT anything else means ABORT; after COMMIT it means UNKNOWN.
/// </summary>
public static partial class GuardedTranscript
{
    /// <summary>Each frame name and how many integer arguments it carries.</summary>
    private static readonly Dictionary<string, int> Arity = new(StringComparer.Ordinal)
    {
        ["STATE"] = 0, ["STATE_END"] = 1, ["KEY"] = 1, ["IME"] = 0, ["A11Y"] = 0, ["HOME"] = 0, ["PKGS"] = 0, ["READY"] = 0,
        ["GO"] = 0, ["POST"] = 1, ["AFTER"] = 0, ["AFTER_END"] = 1, ["LISTED"] = 3, ["END"] = 0,
        ["STALE"] = 0, ["REGUARD"] = 0, ["ABORTED"] = 0, ["GUARD_MISMATCH"] = 0,
    };

    /// <summary>The package lines the template's key keeps (same expression as its grep -E).</summary>
    [GeneratedRegex(@"^ *(versionCode|codePath|pkgFlags|firstInstallTime|lastUpdateTime)=|^ *User 0: ", RegexOptions.CultureInvariant)]
    private static partial Regex KeyLine();

    [GeneratedRegex(@"\A[0-9a-f]{64}  -\z", RegexOptions.CultureInvariant)]
    private static partial Regex PkgsDigest();

    private static readonly string[] RequiredKeyFields = ["versionCode=", "codePath=", "pkgFlags=", "firstInstallTime=", "lastUpdateTime=", "User 0: "];

    /// <summary>What the box showed before the host's decision.</summary>
    public sealed record Challenge(PackageObservation? State, IReadOnlySet<string>? Roles, string? Problem);

    public static string[] Lines(string stdout) => stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n');

    private sealed record Frame(int Line, int[] Args);

    /// <summary>Each tagged frame line with its arguments; null if any tagged line is unknown, repeated or malformed.</summary>
    private static Dictionary<string, Frame>? Index(string[] lines, string tag)
    {
        var at = new Dictionary<string, Frame>(StringComparer.Ordinal);
        var suffix = "_" + tag;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.Contains(tag, StringComparison.Ordinal)) continue;
            if (!line.StartsWith("DD_", StringComparison.Ordinal)) return null; // the tag inside other text: refuse
            var parts = line.Split(' ');
            if (!parts[0].EndsWith(suffix, StringComparison.Ordinal)) return null;
            var name = parts[0][3..^suffix.Length];
            if (!Arity.TryGetValue(name, out var n) || parts.Length != n + 1) return null;
            var args = new int[n];
            for (var j = 0; j < n; j++)
                if (!int.TryParse(parts[j + 1], NumberStyles.None, CultureInfo.InvariantCulture, out args[j])) return null;
            if (!at.TryAdd(name, new Frame(i, args))) return null;
        }
        return at;
    }

    private static string Between(string[] lines, int from, int to) => string.Join('\n', lines[(from + 1)..to]) + "\n";

    /// <summary>The part printed before DD_READY: one package capture, its key and checked roles, and no stray frames.</summary>
    public static Challenge ReadChallenge(string stdout, string tag, string packageId, DateTimeOffset at)
    {
        var lines = Lines(stdout);
        if (lines.Length < 2 || lines[^1] != "") return new(null, null, "the box's output did not end cleanly");
        var body = lines[..^1];
        var ix = Index(body, tag);
        if (ix is null) return new(null, null, "the box's output had unexpected, malformed or repeated frames");
        string[] expected = ["STATE", "STATE_END", "KEY", "IME", "A11Y", "HOME", "PKGS", "READY"];
        if (ix.Count != expected.Length || expected.Any(e => !ix.ContainsKey(e))) return new(null, null, "the box's output frames were missing or extra");
        int L(string n) => ix[n].Line;
        if (!(L("STATE") == 0 && L("STATE_END") > 0 && L("KEY") > L("STATE_END") && L("IME") > L("KEY") && L("A11Y") > L("IME") && L("HOME") > L("A11Y") && L("PKGS") > L("HOME") && L("READY") == body.Length - 1 && L("READY") == L("PKGS") + 2))
            return new(null, null, "the box's output frames were out of order");
        if (ix["STATE_END"].Args[0] != 0) return new(null, null, "the box could not read the app's state");
        if (ix["KEY"].Args[0] != 0) return new(null, null, "the box could not read the app's key or its keyboard, accessibility and Home settings");

        var stateText = Between(body, L("STATE"), L("STATE_END"));
        var dump = PackageDumpParser.Parse(stateText, packageId, Workspace.UserId, "guarded session", at);
        if (dump.Status != ObservationStatus.Observed || dump.Package is null) return new(null, null, "state:" + (dump.Problem ?? "unreadable"));
        if (dump.Package.VersionCode is null) return new(null, null, "state:the app's version was not shown");

        // The key must be exactly the key of the SAME capture the state came from (DD-113), with every field present.
        var keyLines = body[(L("KEY") + 1)..L("IME")];
        var derived = Lines(stateText).Where(l => KeyLine().IsMatch(l)).ToArray();
        if (!keyLines.SequenceEqual(derived)) return new(null, null, "the box's key did not come from the state it showed");
        if (RequiredKeyFields.Any(f => !derived.Any(l => l.TrimStart().StartsWith(f, StringComparison.Ordinal))))
            return new(null, null, "state:the app's version, install or user details were not all shown");

        // The installed set's digest: exactly one sha256sum line (the box compares it again itself after COMMIT, DD-115).
        if (!PkgsDigest().IsMatch(body[L("PKGS") + 1])) return new(null, null, "the box's installed-app digest was not understood");
        var (roles, problem) = ProtectedRoles.ParseStrict(Between(body, L("IME"), L("A11Y")), Between(body, L("A11Y"), L("HOME")), Between(body, L("HOME"), L("PKGS")));
        return new(dump.Package, roles, problem is null ? null : "the box's keyboard, accessibility or Home settings were not understood: " + problem);
    }

    /// <summary>How a committed session ended.</summary>
    public enum Ending { Stale, Reguard, Aborted, Completed, Malformed }

    public sealed record Completion(Ending Ending, string Reply, int? PostExit, PackageDumpResult? After, int? AfterExit, int? ListExit, int? ListTotal, int? ListMatches, string? Problem);

    private static Completion Bad(string why) => new(Ending.Malformed, "", null, null, null, null, null, null, why);

    /// <summary>The whole transcript after COMMIT was sent. Terminal alternatives are exact: nothing between the ready line and them.</summary>
    public static Completion ReadCompletion(string stdout, string tag, string packageId, DateTimeOffset at)
    {
        var lines = Lines(stdout);
        var ix = Index(lines, tag);
        if (ix is null) return Bad("unexpected, malformed or repeated frames");
        if (!ix.TryGetValue("READY", out var readyF)) return Bad("no ready line");
        var ready = readyF.Line;
        string[] before = ["STATE", "STATE_END", "KEY", "IME", "A11Y", "HOME", "PKGS", "READY"];
        var after = ix.Keys.Except(before).ToList();
        bool OnlyBlanksAfter(int i) => lines.Skip(i + 1).All(l => l.Length == 0);
        foreach (var (name, ending) in new[] { ("STALE", Ending.Stale), ("REGUARD", Ending.Reguard), ("ABORTED", Ending.Aborted) })
            if (after.Contains(name))
                return after.Count == 1 && ix[name].Line == ready + 1 && OnlyBlanksAfter(ix[name].Line)
                    ? new(ending, "", null, null, null, null, null, null, null)
                    : Bad(name.ToLowerInvariant() + " frame out of place or with other frames");
        string[] done = ["GO", "POST", "AFTER", "AFTER_END", "LISTED", "END"];
        if (!after.Contains("GO")) return Bad("the box's reply was cut short after COMMIT");
        if (after.Count != done.Length || done.Any(d => !after.Contains(d))) return Bad("the box's reply was cut short or had extra frames after COMMIT");
        int L(string n) => ix[n].Line;
        if (!(L("GO") == ready + 1 && L("POST") > L("GO") && L("AFTER") == L("POST") + 1 && L("AFTER_END") > L("AFTER") && L("LISTED") == L("AFTER_END") + 1 && L("END") == L("LISTED") + 1 && OnlyBlanksAfter(L("END"))))
            return Bad("the box's reply was out of order after COMMIT");
        var listed = ix["LISTED"].Args;
        if (listed[1] < 1 || listed[2] is < 0 or > 1 || listed[2] > listed[1]) return Bad("the box's package count was not plausible");
        var reply = string.Join('\n', lines[(L("GO") + 1)..L("POST")]).Trim();
        var dump = PackageDumpParser.Parse(Between(lines, L("AFTER"), L("AFTER_END")), packageId, Workspace.UserId, "guarded session", at);
        return new(Ending.Completed, reply, ix["POST"].Args[0], dump, ix["AFTER_END"].Args[0], listed[0], listed[1], listed[2], null);
    }
}
