using DoctorDudu.Domain;

namespace DoctorDudu.Android.Read;

/// <summary>The apps holding a protected role: keyboard, accessibility services and the Home app (DD-084).</summary>
public static class ProtectedRoles
{
    /// <summary>
    /// <paramref name="secureValues"/>: the raw "settings get secure" values (default_input_method, enabled_accessibility_services);
    /// <paramref name="homeOutput"/>: "cmd package resolve-activity --brief" for the Home intent. Null when the Home answer is unusable.
    /// </summary>
    public static IReadOnlySet<string>? Parse(IEnumerable<string> secureValues, string homeOutput)
    {
        ArgumentNullException.ThrowIfNull(secureValues);
        ArgumentNullException.ThrowIfNull(homeOutput);
        var roles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in secureValues)
        {
            var value = raw.Trim();
            if (value is "null" or "") continue;
            foreach (var component in value.Split(':', StringSplitOptions.RemoveEmptyEntries))
                if (component.Split('/')[0] is var pkg && PackageId.IsValid(pkg)) roles.Add(pkg);
        }
        var last = homeOutput.Replace("\r", "", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
        if (last is null || !last.Contains('/', StringComparison.Ordinal)) return null;
        if (last.Split('/')[0] is var homePkg && PackageId.IsValid(homePkg)) roles.Add(homePkg);
        return roles;
    }
}
