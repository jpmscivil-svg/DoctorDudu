using System.Globalization;
using System.Net;

namespace DoctorDudu.Android.Read;

/// <summary>Data an app (Linux uid) sent and received, from Android's own traffic records.</summary>
public sealed record UidTraffic(int Uid, long RxBytes, long TxBytes, long RxLastDay, long TxLastDay)
{
    public long Total => RxBytes + TxBytes;
    public long TotalLastDay => RxLastDay + TxLastDay;
}

public sealed record NetworkTraffic(IReadOnlyList<UidTraffic> ByUid, DateTimeOffset? Since);

/// <summary>
/// Parses the "UID stats:" section of "dumpsys netstats --full --uid" (Android 9 NetworkStatsCollection.dump and
/// NetworkStatsHistory.dump): key lines "ident=[...] uid=N set=DEFAULT tag=0x0", then bucket lines
/// "st=SECONDS rb=N rp=N tb=N tp=N op=N". Only tag 0x0 (the per-app total) is counted.
/// </summary>
public static class NetStatsParser
{
    public static NetworkTraffic? Parse(string stdout, DateTimeOffset now)
    {
        var lines = stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        var start = Array.FindIndex(lines, l => l.Trim() == "UID stats:");
        if (start < 0) return null;
        var dayAgo = now.ToUnixTimeSeconds() - 86_400;
        var acc = new Dictionary<int, long[]>();
        long? earliest = null;
        int? uid = null;
        for (var i = start + 1; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (lines[i].Length > 0 && lines[i][0] != ' ') break; // next top-level section
            if (t.StartsWith("ident=", StringComparison.Ordinal))
            {
                uid = null;
                var u = Field(t, " uid=");
                if (Field(t, " tag=") == "0x0" && int.TryParse(u, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)) uid = parsed;
                continue;
            }
            if (uid is null || !t.StartsWith("st=", StringComparison.Ordinal)) continue;
            if (!long.TryParse(Field(" " + t, " st="), NumberStyles.None, CultureInfo.InvariantCulture, out var st)) continue;
            long N(string key) => long.TryParse(Field(" " + t, " " + key + "="), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
            var rb = N("rb");
            var tb = N("tb");
            if (!acc.TryGetValue(uid.Value, out var a)) acc[uid.Value] = a = new long[4];
            a[0] += rb; a[1] += tb;
            if (st >= dayAgo) { a[2] += rb; a[3] += tb; }
            // A box whose clock was wrong before it synced can log buckets dated years back; those do not set the start date.
            if (rb + tb > 0 && st >= now.ToUnixTimeSeconds() - 400L * 86_400) earliest = earliest is null ? st : Math.Min(earliest.Value, st);
        }
        if (acc.Count == 0 && !lines.Skip(start).Any(l => l.Contains("ident=", StringComparison.Ordinal))) return new NetworkTraffic([], null);
        return new NetworkTraffic(acc.Select(kv => new UidTraffic(kv.Key, kv.Value[0], kv.Value[1], kv.Value[2], kv.Value[3]))
                .Where(u => u.Total > 0).OrderByDescending(u => u.Total).ToList(),
            earliest is null ? null : DateTimeOffset.FromUnixTimeSeconds(earliest.Value));
    }

    private static string? Field(string line, string key)
    {
        var i = line.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return null;
        var rest = line[(i + key.Length)..];
        var end = rest.IndexOf(' ');
        return end < 0 ? rest : rest[..end];
    }
}

public enum SocketTable { Tcp, Tcp6, Udp, Udp6 }

public enum RemoteKind { Internet, LocalNetwork }

/// <summary>One open connection: which app (uid), to which address and port.</summary>
public sealed record SocketConnection(int Uid, IPAddress Remote, int RemotePort, bool Tcp, string State, RemoteKind Kind);

/// <summary>
/// Parses /proc/net/tcp, tcp6, udp, udp6: "sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid ...".
/// Addresses are hex in the kernel's byte order (each 32-bit word little-endian), ports hex big-endian.
/// Keeps connections with a real remote end (not unspecified, not loopback), and for TCP only live states.
/// </summary>
public static class SocketTableParser
{
    public static IReadOnlyList<SocketConnection>? Parse(string stdout, SocketTable table)
    {
        var lines = stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].TrimStart().StartsWith("sl", StringComparison.Ordinal)) return null;
        var tcp = table is SocketTable.Tcp or SocketTable.Tcp6;
        var list = new List<SocketConnection>();
        foreach (var line in lines.Skip(1))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 8) continue;
            var rem = f[2].Split(':');
            if (rem.Length != 2 || Address(rem[0]) is not { } addr) continue;
            if (!int.TryParse(rem[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port) || port == 0) continue;
            if (!int.TryParse(f[7], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)) continue;
            if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
            if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any)) continue;
            var state = tcp ? TcpState(f[3]) : "Open";
            if (state is null) continue;
            list.Add(new SocketConnection(uid, addr, port, tcp, state, IsLocal(addr) ? RemoteKind.LocalNetwork : RemoteKind.Internet));
        }
        return list;
    }

    /// <summary>Live TCP states only; listening and closed sockets are not connections.</summary>
    private static string? TcpState(string hex) => hex switch
    {
        "01" => "Connected",
        "02" => "Connecting",
        "04" or "05" or "06" or "08" or "09" or "0B" => "Closing",
        _ => null,
    };

    private static IPAddress? Address(string hex)
    {
        if (hex.Length is not (8 or 32) || !hex.All(Uri.IsHexDigit)) return null;
        var bytes = new byte[hex.Length / 2];
        for (var w = 0; w < hex.Length / 8; w++)
            for (var b = 0; b < 4; b++)
                bytes[w * 4 + b] = byte.Parse(hex.AsSpan(w * 8 + (3 - b) * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new IPAddress(bytes);
    }

    public static bool IsLocal(IPAddress a)
    {
        if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || b[0] >= 224;
        }
        return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Multicast || (a.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }
}

/// <summary>Parses "cmd appops get --user U PKG RUN_ANY_IN_BACKGROUND" and "cmd appops query-op ...".</summary>
public static class AppOpsParser
{
    public const string Op = "RUN_ANY_IN_BACKGROUND";

    /// <summary>
    /// "RUN_ANY_IN_BACKGROUND: ignore; time=..." gives "ignore"; "No operations." means default (allowed).
    /// The package's own mode is what Doctor Dudu sets. A UID-wide mode that disagrees with it, or two package
    /// lines that disagree, is ambiguous and returns null, so nothing is changed or confirmed on it (DD-069).
    /// </summary>
    public static string? ParseMode(string stdout)
    {
        string? package = null, uid = null;
        foreach (var raw in stdout.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            var isUid = line.StartsWith("Uid mode: ", StringComparison.Ordinal);
            if (isUid) line = line["Uid mode: ".Length..];
            if (!line.StartsWith(Op + ": ", StringComparison.Ordinal)) continue;
            var mode = line[(Op.Length + 2)..].Split(';')[0].Trim();
            if (mode is not ("allow" or "ignore" or "deny" or "default" or "foreground")) return null;
            ref var slot = ref isUid ? ref uid : ref package;
            if (slot is not null && slot != mode) return null;
            slot = mode;
        }
        if (package is null && uid is null) return stdout.Trim() == "No operations." ? "default" : null;
        if (package is not null && uid is not null && uid != package && uid != "default") return null;
        return package ?? uid;
    }

    /// <summary>query-op prints one package per line, or "No operations." when none match.</summary>
    public static IReadOnlySet<string>? ParsePackages(string stdout)
    {
        var t = stdout.Replace("\r", "", StringComparison.Ordinal).Trim();
        if (t == "No operations." || t.Length == 0) return new HashSet<string>(StringComparer.Ordinal);
        var set = new HashSet<string>(StringComparer.Ordinal);
        var framework = false;
        foreach (var line in t.Split('\n'))
        {
            var id = line.Trim();
            // The framework ("android") is a legitimate holder, never an app Doctor Dudu changes; once only (DD-120).
            if (id == PackageListParser.Framework && !framework) { framework = true; continue; }
            if (!Domain.PackageId.IsValid(id) || !set.Add(id)) return null;
        }
        return set;
    }
}
