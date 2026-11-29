using System.Text.RegularExpressions;
using DoctorDudu.Domain;

namespace DoctorDudu.Android.Read;

/// <summary>
/// The apps holding a protected role: keyboard, accessibility services and the Home app (DD-084). Strict (DD-114):
/// every value must be an explicit "null" (none) or well-formed components; anything else, including Android's own
/// chooser answering for Home (several launchers, none chosen), is not a known role set and denies a change.
/// </summary>
public static partial class ProtectedRoles
{
    /// <summary>package/class, class either fully qualified or starting with ".".</summary>
    [GeneratedRegex(@"\A(?<p>[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+)/(?<c>\.?[A-Za-z_$][A-Za-z0-9_$]*(?:\.[A-Za-z_$][A-Za-z0-9_$]*)*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Component();

    private static string? PackageOf(string component) => Component().Match(component) is { Success: true } m ? m.Groups["p"].Value : null;

    private static string Clean(string raw) => raw.Replace("\r", "", StringComparison.Ordinal).Trim();

    /// <summary>
    /// <paramref name="ime"/>: "settings get secure default_input_method"; <paramref name="accessibility"/>: "settings get secure
    /// enabled_accessibility_services"; <paramref name="home"/>: "cmd package resolve-activity --brief" for the Home intent.
    /// Returns the role holders, or null with the reason when any answer is not clearly understood.
    /// </summary>
    public static (IReadOnlySet<string>? Roles, string? Problem) ParseStrict(string ime, string accessibility, string home)
    {
        ArgumentNullException.ThrowIfNull(ime);
        ArgumentNullException.ThrowIfNull(accessibility);
        ArgumentNullException.ThrowIfNull(home);
        var roles = new HashSet<string>(StringComparer.Ordinal);

        var i = Clean(ime);
        if (i.Contains('\n', StringComparison.Ordinal)) return (null, "the keyboard setting had more than one line");
        if (i != "null")
        {
            if (PackageOf(i) is not { } p) return (null, "the keyboard setting was not a component");
            roles.Add(p);
        }

        var a = Clean(accessibility);
        if (a.Contains('\n', StringComparison.Ordinal)) return (null, "the accessibility setting had more than one line");
        // Only for accessibility is an empty value a documented "none" (the list was cleared).
        if (a is not ("null" or ""))
            foreach (var c in a.Split(':'))
            {
                if (PackageOf(c) is not { } p) return (null, "an accessibility service was not a component");
                roles.Add(p);
            }

        var lines = Clean(home).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        if (lines.Count == 0) return (null, "the Home answer was empty");
        if (lines.Any(l => l.StartsWith("No activity found", StringComparison.Ordinal))) return (null, "the box reported no Home app");
        // --brief prints at most one "priority=..." line and then exactly one component; anything else is not understood.
        if (lines.Count > 2 || (lines.Count == 2 && !lines[0].StartsWith("priority=", StringComparison.Ordinal)))
            return (null, "the Home answer had unexpected lines");
        var last = lines[^1];
        if (last.StartsWith(PackageListParser.Framework + "/", StringComparison.Ordinal))
            return (null, "Android's chooser answered for Home (more than one launcher, none chosen)");
        if (PackageOf(last) is not { } h) return (null, "the Home answer was not a component");
        roles.Add(h);
        return (roles, null);
    }

    /// <summary>Lenient wrapper kept for callers that pass the two secure values as a list (keyboard first, then accessibility).</summary>
    public static IReadOnlySet<string>? Parse(IReadOnlyList<string> secureValues, string homeOutput)
    {
        ArgumentNullException.ThrowIfNull(secureValues);
        return secureValues.Count == 2 ? ParseStrict(secureValues[0], secureValues[1], homeOutput).Roles : null;
    }
}
