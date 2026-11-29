using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Transport.Live;

/// <summary>A real device, read-only. Its id and fingerprint come from the keyed identity digest (ADR-I3).</summary>
public sealed record LiveDeviceSource(Guid DeviceId, string Alias, IReadExecutor Reader, ReadOnlyMemory<byte> IdentityFingerprint, ConnectionKind Connection) : IDeviceSource
{
    public bool IsSimulated => false;

    // For the write module's on-box identity check only. Kept in memory for this session; never stored.
    internal AdbHostClient? Client { get; init; }
    internal long TransportId { get; init; }
    internal string? SaltHex { get; init; }
    internal string? DeviceDigestHex { get; init; }
}

/// <summary>
/// The installation secret: a random salt (sent to the device to hash with) and a separate HMAC key
/// (never leaves this PC). Created once in the user's local app-data folder, outside any repository.
/// </summary>
public sealed class InstallationSecret
{
    public string SaltHex { get; }
    internal byte[] Key { get; }

    private InstallationSecret(byte[] material)
    {
        SaltHex = Convert.ToHexStringLower(material.AsSpan(0, 32));
        Key = material[32..];
    }

    public static InstallationSecret LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (existing.Length == 64) return new InstallationSecret(existing);
            throw new InvalidDataException("The installation identity file is damaged. It is not replaced automatically, because that would change every device's identity.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var material = RandomNumberGenerator.GetBytes(64);
        using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            f.Write(material);
            f.Flush(true);
        }
        return new InstallationSecret(material);
    }

    internal static InstallationSecret ForTests(byte[] material) => new(material);

    public byte[] Fingerprint(byte[] deviceDigest) => HMACSHA256.HashData(Key, deviceDigest);
}

/// <summary>Live mode: asks the local adb server which boxes are attached and builds a read-only source for each online one.</summary>
public sealed class LiveDiscovery(AdbHostClient client, InstallationSecret secret, ReadLog? log = null) : IDeviceDiscovery
{
    public bool IsLive => true;

    public async Task<string> ConnectAsync(string address, CancellationToken ct)
    {
        try
        {
            return await client.ConnectAsync(address, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException or OperationCanceledException)
        {
            return "Can't reach adb on this PC. Start Doctor Dudu with \"Run Doctor Dudu.cmd\", which starts adb first.";
        }
    }

    public async Task<DiscoveryResult> DiscoverAsync(CancellationToken ct)
    {
        IReadOnlyList<AdbDeviceEntry> entries;
        try
        {
            entries = await client.ListDevicesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException or OperationCanceledException)
        {
            return new DiscoveryResult([], [], "Can't reach adb on this PC. Start Doctor Dudu with \"Run Doctor Dudu.cmd\", which starts adb first.");
        }

        var sources = new List<LiveDeviceSource>();
        var waiting = new List<WaitingDevice>();
        foreach (var e in entries)
        {
            var label = e.Model?.Replace('_', ' ') ?? "Android device";
            if (!e.Online)
            {
                waiting.Add(new WaitingDevice(label, e.State switch
                {
                    "unauthorized" => "Waiting for you to press Allow on the TV (\"Allow debugging?\").",
                    "offline" => "Offline. Check the box is on and connected to the network.",
                    "authorizing" or "connecting" => "Connecting...",
                    _ => $"Not ready ({e.State}).",
                }));
                continue;
            }

            var executor = new LiveReadExecutor(client, e.TransportId, log);
            var digestOut = await executor.ExecuteAsync(ReadRegistry.Build(new ReadRequest.IdentityDigest(secret.SaltHex, Workspace.UserId)), ct).ConfigureAwait(false);
            var (status, digest) = digestOut.Usable ? IdentityDigestParser.Parse(digestOut.Stdout, secret.SaltHex, Workspace.UserId) : (IdentityDigestStatus.Unreadable, null);

            byte[] fingerprint;
            Guid id;
            if (status == IdentityDigestStatus.Usable)
            {
                fingerprint = secret.Fingerprint(digest!);
                id = new Guid(fingerprint.AsSpan(0, 16));
            }
            else
            {
                // Tier C: read-only view with no stable identity. A fresh id per session keeps it from merging with another box's history.
                fingerprint = [];
                id = Guid.NewGuid();
            }

            var modelOut = await executor.ExecuteAsync(ReadRegistry.Build(new ReadRequest.GetProp("ro.product.model")), ct).ConfigureAwait(false);
            var model = modelOut.Usable ? GetPropParser.Parse(modelOut.Stdout).Value ?? label : label;
            // "adb connect" serials are host:port; anything else is attached by USB. The serial itself is not kept.
            var kind = e.Serial.Contains(':', StringComparison.Ordinal) ? ConnectionKind.LegacyTcpPlaintext : ConnectionKind.Usb;
            sources.Add(new LiveDeviceSource(id, model, executor, fingerprint, kind)
            {
                Client = client,
                TransportId = e.TransportId,
                SaltHex = secret.SaltHex,
                DeviceDigestHex = digest is null ? null : Convert.ToHexStringLower(digest),
            });
        }

        // Same model twice: number them so the owner can tell them apart (identity still comes from the fingerprint).
        var named = sources.GroupBy(s => s.Alias, StringComparer.Ordinal)
            .SelectMany(g => g.Count() == 1 ? g : g.OrderBy(s => s.DeviceId).Select((s, i) => s with { Alias = $"{s.Alias} ({i + 1})" }))
            .ToList<IDeviceSource>();
        return new DiscoveryResult(named, waiting, null);
    }
}
