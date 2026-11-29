using System.Globalization;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;
using DoctorDudu.Domain;

namespace DoctorDudu.Device.Write;

/// <summary>
/// Strict reading of one guarded session's stdout (DD-104). Frames are whole lines carrying the session's random tag;
/// each expected frame must appear exactly once, in order, and no other tagged line may appear. Anything else is a
/// malformed transcript: before COMMIT that means ABORT, after COMMIT it means UNKNOWN.
/// </summary>
public static class GuardedTranscript
{
    private static readonly string[] Names = ["STATE", "STATE_END", "IME", "A11Y", "HOME", "KEY", "READY", "GO", "POST", "AFTER", "AFTER_END", "LISTED", "END", "STALE", "ABORTED", "GUARD_MISMATCH"];

    /// <summary>What the box showed before the host's decision.</summary>
    public sealed record Challenge(PackageObservation? State, IReadOnlySet<string>? Roles, string? Problem);

    public static string[] Lines(string stdout) => stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n');

    /// <summary>Index of each tagged frame line; null if any tagged line is unknown or repeated.</summary>
    private static Dictionary<string, int>? Index(string[] lines, string tag)
    {
        var at = new Dictionary<string, int>(StringComparer.Ordinal);
        var suffix = "_" + tag;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("DD_", StringComparison.Ordinal) || !line.Contains(tag, StringComparison.Ordinal)) continue;
            var head = line.Split(' ')[0];
            if (!head.EndsWith(suffix, StringComparison.Ordinal)) return null;
            var name = head[3..^suffix.Length];
            if (!Names.Contains(name) || !at.TryAdd(name, i)) return null;
        }
        return at;
    }

    private static string? Arg(string line, int n) => line.Split(' ') is var parts && parts.Length > n ? parts[n] : null;

    private static string Between(string[] lines, int from, int to) => string.Join('\n', lines[(from + 1)..to]) + "\n";

    /// <summary>The part printed before DD_READY: strict state, roles, and no stray frames.</summary>
    public static Challenge ReadChallenge(string stdout, string tag, string packageId, DateTimeOffset at)
    {
        var lines = Lines(stdout);
        // The host is given everything up to and including the ready line.
        if (lines.Length < 2 || lines[^1] != "") return new(null, null, "the box's output did not end cleanly");
        var body = lines[..^1];
        var ix = Index(body, tag);
        if (ix is null) return new(null, null, "the box's output had unexpected or repeated frames");
        int I(string n) => ix.TryGetValue(n, out var v) ? v : -1;
        var (state, end, key, ime, a11y, home, ready) = (I("STATE"), I("STATE_END"), I("KEY"), I("IME"), I("A11Y"), I("HOME"), I("READY"));
        if (ix.Keys.Except(["STATE", "STATE_END", "KEY", "IME", "A11Y", "HOME", "READY"]).Any())
            return new(null, null, "the box printed a frame out of order");
        if (!(state == 0 && end > state && key > end && ime > key && a11y > ime && home > a11y && ready == body.Length - 1 && ready > home))
            return new(null, null, "the box's output frames were missing or out of order");
        if (Arg(body[end], 1) != "0" || body[end].Split(' ').Length != 2) return new(null, null, "the box could not read the app's state");
        if (ime == key + 1) return new(null, null, "the box did not show the app's stable package lines");

        var dump = PackageDumpParser.Parse(Between(body, state, end), packageId, Workspace.UserId, "guarded session", at);
        if (dump.Status != ObservationStatus.Observed || dump.Package is null) return new(null, null, "state:" + (dump.Problem ?? "unreadable"));
        if (dump.Package.VersionCode is null) return new(null, null, "state:the app's version was not shown");
        var roles = ProtectedRoles.Parse([Between(body, ime, a11y), Between(body, a11y, home)], Between(body, home, ready));
        return new(dump.Package, roles, roles is null ? "the box's keyboard, accessibility and Home settings could not be read" : null);
    }

    /// <summary>How a committed session ended.</summary>
    public enum Ending { Stale, Aborted, Completed, Malformed }

    public sealed record Completion(Ending Ending, string Reply, int? PostExit, PackageDumpResult? After, int? AfterExit, int? ListExit, int? ListTotal, int? ListMatches, string? Problem);

    /// <summary>The whole transcript after COMMIT was sent.</summary>
    public static Completion ReadCompletion(string stdout, string tag, string packageId, DateTimeOffset at)
    {
        var lines = Lines(stdout);
        var ix = Index(lines, tag);
        static Completion Bad(string why) => new(Ending.Malformed, "", null, null, null, null, null, null, why);
        if (ix is null) return Bad("unexpected or repeated frames");
        int I(string n) => ix.TryGetValue(n, out var v) ? v : -1;
        var ready = I("READY");
        if (ready < 0) return Bad("no ready line");
        bool Last(int i) => i >= 0 && lines.Skip(i + 1).All(l => l.Length == 0);
        if (I("STALE") is var stale and > 0) return stale > ready && I("GO") < 0 && Last(stale) ? new(Ending.Stale, "", null, null, null, null, null, null, null) : Bad("stale frame out of place");
        if (I("ABORTED") is var aborted and > 0) return aborted > ready && I("GO") < 0 && Last(aborted) ? new(Ending.Aborted, "", null, null, null, null, null, null, null) : Bad("aborted frame out of place");
        var (go, post, after, afterEnd, listed, end) = (I("GO"), I("POST"), I("AFTER"), I("AFTER_END"), I("LISTED"), I("END"));
        if (go < 0) return Bad("the box's reply was cut short after COMMIT");
        if (!(go == ready + 1 && post > go && after == post + 1 && afterEnd > after && listed == afterEnd + 1 && end == listed + 1 && Last(end)))
            return Bad("the box's reply was cut short or out of order after COMMIT");
        static int? Int(string? s) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
        var postExit = lines[post].Split(' ').Length == 2 ? Int(Arg(lines[post], 1)) : null;
        var afterExit = lines[afterEnd].Split(' ').Length == 2 ? Int(Arg(lines[afterEnd], 1)) : null;
        var listParts = lines[listed].Split(' ');
        int? listExit = null, total = null, matches = null;
        if (listParts.Length == 4) (listExit, total, matches) = (Int(listParts[1]), Int(listParts[2]), Int(listParts[3]));
        var reply = string.Join('\n', lines[(go + 1)..post]).Trim();
        var dump = PackageDumpParser.Parse(Between(lines, after, afterEnd), packageId, Workspace.UserId, "guarded session", at);
        return new(Ending.Completed, reply, postExit, dump, afterExit, listExit, total, matches, null);
    }
}
