using System.Globalization;
using DoctorDudu.Domain;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Android.Read;

public sealed class ReadDeniedException(string message) : Exception(message);

public enum PackageListKind { All, System, ThirdParty, Disabled, IncludingRemoved }

public enum SettingsNamespace { Global, System }

/// <summary>Typed read requests. Anything not expressible here cannot be sent.</summary>
public abstract record ReadRequest
{
    public sealed record GetProp(string Key) : ReadRequest;
    public sealed record ListPackages(int UserId, PackageListKind Kind) : ReadRequest;
    public sealed record DumpPackage(string PackageId) : ReadRequest;
    public sealed record GetSetting(SettingsNamespace Namespace, string Key, int UserId) : ReadRequest;
    public sealed record MemInfo : ReadRequest;
    public sealed record DataStorage : ReadRequest;
    public sealed record Thermal : ReadRequest;
    /// <summary>Android's cached storage breakdown (DiskStatsService): totals and per-app sizes in bytes.</summary>
    public sealed record DiskStats : ReadRequest;
    /// <summary>Memory use per process (dumpsys meminfo, "Total PSS by process").</summary>
    public sealed record MemoryByProcess : ReadRequest;
    /// <summary>On-device SHA-256 of the installation salt and Android ID. The raw ID is never returned.</summary>
    public sealed record IdentityDigest(string SaltHex, int UserId) : ReadRequest;
}

/// <summary>
/// The allowlisted read registry. Every command is a constant template plus validated arguments.
/// There are no write templates in this assembly. Secure settings are not readable here, except that the
/// device may hash its own Android ID (IdentityDigest); the raw value never crosses the wire.
/// </summary>
public static class ReadRegistry
{
    public static readonly IReadOnlySet<string> AllowedProps = new HashSet<string>(StringComparer.Ordinal)
    {
        "ro.product.manufacturer",
        "ro.product.model",
        "ro.build.fingerprint",
        "ro.build.version.release",
        "ro.build.version.sdk",
        "ro.build.version.security_patch",
        "ro.build.date.utc",
        "ro.build.display.id",
        // Read only to detect placeholder serials. The raw value is never stored.
        "ro.serialno",
    };

    public static readonly IReadOnlySet<(SettingsNamespace, string)> AllowedSettings = new HashSet<(SettingsNamespace, string)>
    {
        (SettingsNamespace.Global, "window_animation_scale"),
        (SettingsNamespace.Global, "transition_animation_scale"),
        (SettingsNamespace.Global, "animator_duration_scale"),
        (SettingsNamespace.Global, "stay_on_while_plugged_in"),
        (SettingsNamespace.System, "screen_off_timeout"),
    };

    public const int MaxUserId = 1000;

    public static ShellCommand Build(ReadRequest request) => request switch
    {
        ReadRequest.GetProp p when AllowedProps.Contains(p.Key)
            => new("getprop", $"getprop {p.Key}"),
        ReadRequest.ListPackages l when ValidUser(l.UserId) && Enum.IsDefined(l.Kind)
            => new("pm-list", $"pm list packages --user {I(l.UserId)}{Flag(l.Kind)}"),
        ReadRequest.DumpPackage d when PackageId.IsValid(d.PackageId)
            => new("dumpsys-package", $"dumpsys package {d.PackageId}"),
        ReadRequest.GetSetting s when ValidUser(s.UserId) && AllowedSettings.Contains((s.Namespace, s.Key))
            => new("settings-get", $"settings get --user {I(s.UserId)} {Ns(s.Namespace)} {s.Key}"),
        ReadRequest.MemInfo => new("meminfo", "cat /proc/meminfo"),
        ReadRequest.DataStorage => new("df-data", "df -k /data"),
        ReadRequest.Thermal => new("thermal", "dumpsys thermalservice"),
        ReadRequest.DiskStats => new("diskstats", "dumpsys diskstats"),
        ReadRequest.MemoryByProcess => new("meminfo-processes", "dumpsys meminfo"),
        ReadRequest.IdentityDigest i when ValidUser(i.UserId) && IsSaltHex(i.SaltHex)
            => ShellCommand.IdentityDigest(i.SaltHex, i.UserId),
        _ => throw new ReadDeniedException($"Read request not in registry: {request}"),
    };

    /// <summary>
    /// Re-validates a command at the executor boundary: it must be exactly what Build() produces for
    /// some registered request. Used by every executor (simulation now, live transport in G2).
    /// </summary>
    public static ReadRequest Recognise(ShellCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var candidate = Match(command.Text) ?? throw new ReadDeniedException("Command is not a registered read.");
        var rebuilt = Build(candidate);
        if (rebuilt != command) throw new ReadDeniedException("Command does not match its registered template.");
        return candidate;
    }

    /// <summary>Recognises a command from its wire text alone (used where no template id is available).</summary>
    public static bool TryRecogniseText(string text, out ReadRequest? request)
    {
        request = null;
        if (!ShellCommand.IsAcceptable(text)) return false;
        var candidate = Match(text);
        if (candidate is null) return false;
        try
        {
            if (Build(candidate).Text != text) return false;
        }
        catch (ReadDeniedException)
        {
            return false;
        }
        request = candidate;
        return true;
    }

    private static ReadRequest? Match(string text)
    {
        var identity = ShellCommand.IdentityDigestPattern().Match(text);
        if (identity.Success && TryUser(identity.Groups["u"].Value, out var iu))
            return new ReadRequest.IdentityDigest(identity.Groups["salt"].Value, iu);
        var parts = text.Split(' ');
        return parts switch
        {
            ["getprop", var key] => new ReadRequest.GetProp(key),
            ["pm", "list", "packages", "--user", var u] when TryUser(u, out var uid) => new ReadRequest.ListPackages(uid, PackageListKind.All),
            ["pm", "list", "packages", "--user", var u, var f] when TryUser(u, out var uid) && TryKind(f, out var k) => new ReadRequest.ListPackages(uid, k),
            ["dumpsys", "package", var pkg] => new ReadRequest.DumpPackage(pkg),
            ["settings", "get", "--user", var u, var ns, var key] when TryUser(u, out var uid) && TryNs(ns, out var n) => new ReadRequest.GetSetting(n, key, uid),
            ["cat", "/proc/meminfo"] => new ReadRequest.MemInfo(),
            ["df", "-k", "/data"] => new ReadRequest.DataStorage(),
            ["dumpsys", "thermalservice"] => new ReadRequest.Thermal(),
            ["dumpsys", "diskstats"] => new ReadRequest.DiskStats(),
            ["dumpsys", "meminfo"] => new ReadRequest.MemoryByProcess(),
            _ => null,
        };
    }

    private static bool IsSaltHex(string? s) => s is { Length: 64 } && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static bool ValidUser(int userId) => userId is >= 0 and <= MaxUserId;
    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    private static string Flag(PackageListKind k) => k switch
    {
        PackageListKind.All => "",
        PackageListKind.System => " -s",
        PackageListKind.ThirdParty => " -3",
        PackageListKind.Disabled => " -d",
        PackageListKind.IncludingRemoved => " -u",
        _ => throw new ReadDeniedException("Unknown list kind."),
    };
    private static string Ns(SettingsNamespace n) => n == SettingsNamespace.Global ? "global" : "system";

    private static bool TryUser(string s, out int uid) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out uid) && ValidUser(uid) && s == I(uid);

    private static bool TryKind(string f, out PackageListKind k)
    {
        k = f switch { "-s" => PackageListKind.System, "-3" => PackageListKind.ThirdParty, "-d" => PackageListKind.Disabled, "-u" => PackageListKind.IncludingRemoved, _ => (PackageListKind)(-1) };
        return Enum.IsDefined(k);
    }

    private static bool TryNs(string s, out SettingsNamespace n)
    {
        n = s == "global" ? SettingsNamespace.Global : SettingsNamespace.System;
        return s is "global" or "system";
    }
}

/// <summary>Result of running one registered read.</summary>
public sealed record ReadOutput(ShellOutcome Outcome, string Stdout, string Stderr, int? ExitCode, string? Error)
{
    public bool Usable => Outcome == ShellOutcome.Exited && ExitCode == 0;
}

/// <summary>Runs registered reads against one device. G1 has only the simulated implementation.</summary>
public interface IReadExecutor
{
    Task<ReadOutput> ExecuteAsync(ShellCommand command, CancellationToken ct);
}
