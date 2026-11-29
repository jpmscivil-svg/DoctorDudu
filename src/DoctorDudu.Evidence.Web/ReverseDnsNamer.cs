using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DoctorDudu.Evidence.Fetch;

namespace DoctorDudu.Evidence.Web;

/// <summary>
/// Reverse DNS through the PC's own resolver, for public addresses only, with a short timeout and a cache.
/// Used only when the owner has switched name lookups on.
/// </summary>
public sealed class ReverseDnsNamer : IAddressNamer
{
    private readonly ConcurrentDictionary<IPAddress, string?> _cache = new();

    public async Task<string?> NameAsync(IPAddress address, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!AddressGate.IsPublic(address)) return null;
        if (_cache.TryGetValue(address, out var cached)) return cached;
        string? name = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var entry = await Dns.GetHostEntryAsync(address.ToString(), AddressFamily.Unspecified, timeout.Token).ConfigureAwait(false);
            name = entry.HostName is { Length: > 0 and <= 253 } h && h != address.ToString() ? h.TrimEnd('.').ToLowerInvariant() : null;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            name = null;
        }
        _cache[address] = name;
        return name;
    }
}
