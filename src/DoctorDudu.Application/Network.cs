using System.Net;
using DoctorDudu.Android.Read;
using DoctorDudu.Evidence.Fetch;

namespace DoctorDudu.Application;

/// <summary>One app's (or one Android account's) network use: traffic from Android's records, and connections open now.</summary>
public sealed record NetworkAppUse(
    int Uid,
    string Name,
    IReadOnlyList<string> PackageIds,
    long RxBytes, long TxBytes, long RxLastDay, long TxLastDay,
    IReadOnlyList<SocketConnection> Connections)
{
    /// <summary>False when Android's traffic records had nothing for this uid (or could not be read): unknown, not zero (DD-078).</summary>
    public bool TrafficKnown { get; init; } = true;
    public long Total => RxBytes + TxBytes;
    public long LastDay => RxLastDay + TxLastDay;
    public int InternetConnections => Connections.Count(c => c.Kind == RemoteKind.Internet);
}

public sealed record NetworkReport(DateTimeOffset ReadAt, DateTimeOffset? RecordsSince, IReadOnlyList<NetworkAppUse> Apps,
    string? TrafficProblem, string? ConnectionsProblem)
{
    public long LastDay => Apps.Sum(a => a.LastDay);
    public int InternetConnections => Apps.Sum(a => a.InternetConnections);
}

public sealed partial class Workspace
{
    /// <summary>Linux uids that belong to Android itself rather than to one app (android.os.Process).</summary>
    private static string? SystemUidName(int uid) => uid switch
    {
        0 => "Android core (root)",
        1000 => "Android system",
        1001 => "Phone service",
        1013 => "Media server",
        1019 => "DRM service",
        1020 => "Local network discovery (mDNS)",
        1021 => "Location (GPS)",
        1041 => "Audio server",
        1051 => "Network name lookups (DNS)",
        1052 => "Network stack",
        1073 => "Network stack",
        -4 => "Apps removed since",
        -5 => "Tethering / hotspot",
        _ => null,
    };

    /// <summary>Joins Android's per-uid figures with the scanned apps (uid from each app's package dump).</summary>
    public NetworkReport NetworkReportFor(DeviceView view)
    {
        var net = view.Snapshot.Network;
        if (net is null) return new NetworkReport(view.Snapshot.TakenAt, null, [], "Not read on this scan.", "Not read on this scan.");
        var labels = view.Apps.ToDictionary(a => a.PackageId, a => a.DisplayName, StringComparer.Ordinal);
        var byUid = view.Snapshot.Packages.Where(p => p.Uid is not null).GroupBy(p => p.Uid!.Value)
            .ToDictionary(g => g.Key, g => g.Select(p => p.PackageId).OrderBy(x => x, StringComparer.Ordinal).ToList());
        var traffic = net.Traffic.Value?.ByUid.ToDictionary(t => t.Uid) ?? [];
        var conns = (net.Connections.Value ?? []).GroupBy(c => c.Uid).ToDictionary(g => g.Key, g => (IReadOnlyList<SocketConnection>)g.ToList());

        string Name(int uid, List<string>? pkgs) =>
            SystemUidName(uid) ?? (pkgs is { Count: 1 } ? labels.GetValueOrDefault(pkgs[0]) ?? pkgs[0]
                : pkgs is { Count: > 1 } ? $"{labels.GetValueOrDefault(pkgs[0]) ?? pkgs[0]} and {pkgs.Count - 1} more (shared)"
                : uid >= 10_000 && uid < 20_000 ? $"App no longer on the box (uid {uid})" : $"Android service (uid {uid})");

        var apps = traffic.Keys.Union(conns.Keys).Select(uid =>
        {
            byUid.TryGetValue(uid, out var pkgs);
            traffic.TryGetValue(uid, out var t);
            return new NetworkAppUse(uid, Name(uid, pkgs), uid == 1000 ? [] : (IReadOnlyList<string>?)pkgs ?? [],
                t?.RxBytes ?? 0, t?.TxBytes ?? 0, t?.RxLastDay ?? 0, t?.TxLastDay ?? 0, conns.GetValueOrDefault(uid) ?? []) { TrafficKnown = t is not null };
        }).OrderByDescending(a => a.InternetConnections > 0).ThenByDescending(a => a.LastDay).ThenByDescending(a => a.Total).ToList();

        return new NetworkReport(net.ReadAt, net.Traffic.Value?.Since, apps,
            net.Traffic.Value is null ? "Android's traffic records could not be read: " + Domain.ObservationStatusText.Describe(net.Traffic.Status) : null,
            net.Connections.Value is null ? "Open connections could not be read: " + Domain.ObservationStatusText.Describe(net.Connections.Status)
            : net.TablesRead < net.TablesTotal ? $"Only {net.TablesRead} of {net.TablesTotal} connection tables could be read, so some connections may be missing." : null);
    }

    /// <summary>Re-reads traffic records and open connections only (quick), keeping the rest of the scan.</summary>
    public async Task<DeviceView> ReadNetworkAsync(DeviceView view, CancellationToken ct)
    {
        var source = _sources.SingleOrDefault(s => s.DeviceId == view.Device.DeviceId) ?? throw new InvalidOperationException("That box is no longer listed.");
        var network = await new DeviceInspector(source.Reader, _clock).ReadNetworkAsync(ct).ConfigureAwait(false);
        return view with { Snapshot = view.Snapshot with { Network = network } };
    }

    /// <summary>Reads per-app memory now (the Memory panel), keeping the rest of the scan.</summary>
    public async Task<DeviceView> ReadMemoryByProcessAsync(DeviceView view, CancellationToken ct)
    {
        var source = _sources.SingleOrDefault(s => s.DeviceId == view.Device.DeviceId) ?? throw new InvalidOperationException("That box is no longer listed.");
        var procs = await new DeviceInspector(source.Reader, _clock).ReadMemoryByProcessAsync(ct).ConfigureAwait(false);
        return view with { Snapshot = view.Snapshot with { MemoryByProcess = procs } };
    }

    /// <summary>
    /// Names for internet addresses, only when the owner switched it on: each lookup sends the address to the PC's
    /// DNS server. Local-network addresses are never looked up.
    /// </summary>
    public async Task<IReadOnlyDictionary<IPAddress, string>> NameAddressesAsync(IEnumerable<IPAddress> addresses, CancellationToken ct)
    {
        var result = new Dictionary<IPAddress, string>();
        if (!NameLookup.Enabled || _namer is null) return result;
        foreach (var a in addresses.Distinct().Where(a => !SocketTableParser.IsLocal(a)).Take(64))
            if (await _namer.NameAsync(a, ct).ConfigureAwait(false) is { } n) result[a] = n;
        return result;
    }

    public NameLookupSettings NameLookup { get; } = new();
}

/// <summary>Address-name lookups are off unless the owner switches them on.</summary>
public sealed class NameLookupSettings
{
    public bool Enabled { get; set; }
}
