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
    /// <summary>Who holds a protected role (keyboard, accessibility service): read only before a change (DD-084).</summary>
    public sealed record SecureRole(string Key, int UserId) : ReadRequest;
    /// <summary>The app that answers the Home button: read only before a change (DD-084).</summary>
    public sealed record HomeActivity(int UserId) : ReadRequest;
    /// <summary>Several system properties and settings in one shell session (G4b). Only GetProp and GetSetting parts.</summary>
    public sealed record Batch(IReadOnlyList<ReadRequest> Parts) : ReadRequest
    {
        public bool Equals(Batch? other) => other is not null && Parts.SequenceEqual(other.Parts);
        public override int GetHashCode() => Parts.Count;
    }
    /// <summary>Every package's settings block in one read ("dumpsys package packages"): the fast inventory path.</summary>
    public sealed record DumpAllPackages : ReadRequest;
    public sealed record GetSetting(SettingsNamespace Namespace, string Key, int UserId) : ReadRequest;
    public sealed record MemInfo : ReadRequest;
    public sealed record DataStorage : ReadRequest;
    public sealed record Thermal : ReadRequest;
    /// <summary>Android's cached storage breakdown (DiskStatsService): totals and per-app sizes in bytes.</summary>
    public sealed record DiskStats : ReadRequest;
    /// <summary>Memory use per process (dumpsys meminfo, "Total PSS by process").</summary>
    public sealed record MemoryByProcess : ReadRequest;
    /// <summary>Android's traffic records per app (dumpsys netstats, UID stats).</summary>
    public sealed record NetStats : ReadRequest;
    /// <summary>The kernel's open-socket table (no contents, only addresses, ports, state and owner uid).</summary>
    public sealed record Sockets(SocketTable Table) : ReadRequest;
    /// <summary>Apps currently blocked from running in the background (app op RUN_ANY_IN_BACKGROUND = ignore).</summary>
    public sealed record BackgroundBlocked(int UserId) : ReadRequest;
    /// <summary>One app's background mode (app op RUN_ANY_IN_BACKGROUND).</summary>
    public sealed record BackgroundMode(string PackageId, int UserId) : ReadRequest;
    /// <summary>On-device SHA-256 of the installation salt and Android ID. The raw ID is never returned.</summary>
    public sealed record IdentityDigest(string SaltHex, int UserId) : ReadRequest;
    /// <summary>Shell capabilities the guarded template needs (sha256sum, read -t): a constant command, no device data.</summary>
    public sealed record ShellCapability : ReadRequest;
    /// <summary>An identity-bound read: the identity proof and one registered read in the same stream (DD-063).</summary>
    public sealed record Bound(string SaltHex, int UserId, ReadRequest Inner) : ReadRequest;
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

    /// <summary>Secure settings naming apps in protected roles (no identifiers, only component names).</summary>
    public static readonly IReadOnlySet<string> RoleKeys = new HashSet<string>(StringComparer.Ordinal) { "default_input_method", "enabled_accessibility_services" };

    public static ShellCommand Build(ReadRequest request) => request switch
    {
        ReadRequest.GetProp p when AllowedProps.Contains(p.Key)
            => new("getprop", $"getprop {p.Key}"),
        ReadRequest.ListPackages l when ValidUser(l.UserId) && Enum.IsDefined(l.Kind)
            => new("pm-list", $"pm list packages --user {I(l.UserId)}{Flag(l.Kind)}"),
        ReadRequest.DumpPackage d when PackageId.IsValid(d.PackageId)
            => new("dumpsys-package", $"dumpsys package {d.PackageId}"),
        ReadRequest.DumpAllPackages => new("dumpsys-packages", "dumpsys package packages"),
        ReadRequest.SecureRole r when ValidUser(r.UserId) && RoleKeys.Contains(r.Key)
            => new("role-setting", $"settings get --user {I(r.UserId)} secure {r.Key}"),
        ReadRequest.HomeActivity h when ValidUser(h.UserId)
            => new("home-activity", $"cmd package resolve-activity --brief --user {I(h.UserId)} -a android.intent.action.MAIN -c android.intent.category.HOME"),
        ReadRequest.Batch b when b.Parts.Count >= 2 && b.Parts.All(p => p is ReadRequest.GetProp or ReadRequest.GetSetting)
            => ShellCommand.Batch("batch", b.Parts.Select(Build).ToList()),
        ReadRequest.GetSetting s when ValidUser(s.UserId) && AllowedSettings.Contains((s.Namespace, s.Key))
            => new("settings-get", $"settings get --user {I(s.UserId)} {Ns(s.Namespace)} {s.Key}"),
        ReadRequest.MemInfo => new("meminfo", "cat /proc/meminfo"),
        ReadRequest.DataStorage => new("df-data", "df -k /data"),
        ReadRequest.Thermal => new("thermal", "dumpsys thermalservice"),
        ReadRequest.DiskStats => new("diskstats", "dumpsys diskstats"),
        ReadRequest.MemoryByProcess => new("meminfo-processes", "dumpsys meminfo"),
        ReadRequest.NetStats => new("netstats", "dumpsys netstats --full --uid"),
        ReadRequest.Sockets k when Enum.IsDefined(k.Table) => new("proc-net", "cat /proc/net/" + SocketFile(k.Table)),
        ReadRequest.BackgroundBlocked b when ValidUser(b.UserId)
            => new("appops-query", $"cmd appops query-op --user {I(b.UserId)} {AppOpsParser.Op} ignore"),
        ReadRequest.BackgroundMode m when ValidUser(m.UserId) && PackageId.IsValid(m.PackageId)
            => new("appops-get", $"cmd appops get --user {I(m.UserId)} {m.PackageId} {AppOpsParser.Op}"),
        ReadRequest.ShellCapability => ShellCommand.ShellCapability(),
        ReadRequest.IdentityDigest i when ValidUser(i.UserId) && IsSaltHex(i.SaltHex)
            => ShellCommand.IdentityDigest(i.SaltHex, i.UserId),
        ReadRequest.Bound b when ValidUser(b.UserId) && IsSaltHex(b.SaltHex) && b.Inner is not (ReadRequest.Bound or ReadRequest.IdentityDigest or ReadRequest.ShellCapability)
            => ShellCommand.Bound(b.SaltHex, b.UserId, Build(b.Inner)),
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
        if (text == ShellCommand.ShellCapabilityText) return new ReadRequest.ShellCapability();
        var identity = ShellCommand.IdentityDigestPattern().Match(text);
        if (identity.Success && TryUser(identity.Groups["u"].Value, out var iu))
            return new ReadRequest.IdentityDigest(identity.Groups["salt"].Value, iu);
        if (ShellCommand.BatchParts(text) is { } batchParts)
        {
            var matched = batchParts.Select(Match).ToList();
            return matched.All(p => p is ReadRequest.GetProp or ReadRequest.GetSetting) ? new ReadRequest.Batch(matched!) : null;
        }
        var bound = ShellCommand.BoundPattern().Match(text);
        if (bound.Success && TryUser(bound.Groups["u"].Value, out var bu) && Match(bound.Groups["inner"].Value) is { } inner and not (ReadRequest.Bound or ReadRequest.IdentityDigest or ReadRequest.ShellCapability))
            return new ReadRequest.Bound(bound.Groups["salt"].Value, bu, inner);
        var parts = text.Split(' ');
        return parts switch
        {
            ["getprop", var key] => new ReadRequest.GetProp(key),
            ["pm", "list", "packages", "--user", var u] when TryUser(u, out var uid) => new ReadRequest.ListPackages(uid, PackageListKind.All),
            ["pm", "list", "packages", "--user", var u, var f] when TryUser(u, out var uid) && TryKind(f, out var k) => new ReadRequest.ListPackages(uid, k),
            ["dumpsys", "package", "packages"] => new ReadRequest.DumpAllPackages(),
            ["dumpsys", "package", var pkg] => new ReadRequest.DumpPackage(pkg),
            ["settings", "get", "--user", var u, "secure", var key] when TryUser(u, out var uid) => new ReadRequest.SecureRole(key, uid),
            ["cmd", "package", "resolve-activity", "--brief", "--user", var u, "-a", "android.intent.action.MAIN", "-c", "android.intent.category.HOME"] when TryUser(u, out var uid)
                => new ReadRequest.HomeActivity(uid),
            ["settings", "get", "--user", var u, var ns, var key] when TryUser(u, out var uid) && TryNs(ns, out var n) => new ReadRequest.GetSetting(n, key, uid),
            ["cat", "/proc/meminfo"] => new ReadRequest.MemInfo(),
            ["df", "-k", "/data"] => new ReadRequest.DataStorage(),
            ["dumpsys", "thermalservice"] => new ReadRequest.Thermal(),
            ["dumpsys", "diskstats"] => new ReadRequest.DiskStats(),
            ["dumpsys", "meminfo"] => new ReadRequest.MemoryByProcess(),
            ["dumpsys", "netstats", "--full", "--uid"] => new ReadRequest.NetStats(),
            ["cat", var path] when path.StartsWith("/proc/net/", StringComparison.Ordinal) && TrySocket(path["/proc/net/".Length..], out var tbl) => new ReadRequest.Sockets(tbl),
            ["cmd", "appops", "query-op", "--user", var u, AppOpsParser.Op, "ignore"] when TryUser(u, out var uid) => new ReadRequest.BackgroundBlocked(uid),
            ["cmd", "appops", "get", "--user", var u, var pkg, AppOpsParser.Op] when TryUser(u, out var uid) => new ReadRequest.BackgroundMode(pkg, uid),
            _ => null,
        };
    }

    private static string SocketFile(SocketTable t) => t switch
    {
        SocketTable.Tcp => "tcp", SocketTable.Tcp6 => "tcp6", SocketTable.Udp => "udp", SocketTable.Udp6 => "udp6",
        _ => throw new ReadDeniedException("Unknown socket table."),
    };

    private static bool TrySocket(string name, out SocketTable t)
    {
        t = name switch { "tcp" => SocketTable.Tcp, "tcp6" => SocketTable.Tcp6, "udp" => SocketTable.Udp, "udp6" => SocketTable.Udp6, _ => (SocketTable)(-1) };
        return Enum.IsDefined(t);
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

/// <summary>What the guard-capability check showed.</summary>
public static class ShellCapabilityParser
{
    private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad  -";

    /// <summary>(sha256sum works, read -t stops waiting on time, problem). The read must end non-zero within 2 s of a pipe left open 3 s.</summary>
    public static (bool Sha256, bool ReadTimeout, string? Problem) Parse(string stdout)
    {
        var lines = stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 2) return (false, false, "unexpected output");
        var sha = lines[0] == AbcSha256;
        var p = lines[1].Split(' ');
        var timed = p.Length == 3 && p[0] == "DD_READT" && int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var rc) && rc != 0
                    && int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out var secs) && secs <= 2;
        return (sha, timed, sha && timed ? null : "a capability the guard needs is missing");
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
