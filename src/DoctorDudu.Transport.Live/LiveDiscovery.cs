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
    /// <summary>The boot id of this session (null until the first read; "" if the box hides it, which keeps it read-only).</summary>
    public string? BootId => (Reader as LiveReadExecutor)?.SessionBootId;
    /// <summary>False once any read came from a different box or a different boot (sticky, DD-109).</summary>
    public bool SessionValid => Reader is not LiveReadExecutor { SessionEnded: true };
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

    private static readonly byte[] ProtectedMagic = "DDKEY2\n"u8.ToArray();

    /// <summary>
    /// Loads or creates the installation secret. With <paramref name="protect"/>/<paramref name="unprotect"/>
    /// (Windows DPAPI for the current user, supplied by the desktop app) the file holds only an OS-protected blob
    /// (DD-066). An older unprotected file is migrated in place. A file that cannot be read or unprotected is never
    /// replaced silently, because that would give every box a new identity.
    /// </summary>
    public static InstallationSecret LoadOrCreate(string path, Func<byte[], byte[]>? protect = null, Func<byte[], byte[]>? unprotect = null)
    {
        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (existing.AsSpan().StartsWith(ProtectedMagic))
            {
                if (unprotect is null) throw new InvalidDataException("The installation identity is protected for a Windows user and cannot be read here.");
                byte[] material;
                try { material = unprotect(existing[ProtectedMagic.Length..]); }
                catch (CryptographicException)
                {
                    throw new InvalidDataException("The installation identity could not be unlocked (another Windows user, or Windows was reinstalled). It is not replaced automatically, because that would change every device's identity.");
                }
                if (material.Length != 64) throw new InvalidDataException("The installation identity file is damaged. It is not replaced automatically.");
                return new InstallationSecret(material);
            }
            if (existing.Length == 64)
            {
                if (protect is not null) Write(path, existing, protect, replace: true);
                return new InstallationSecret(existing);
            }
            throw new InvalidDataException("The installation identity file is damaged. It is not replaced automatically, because that would change every device's identity.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var created = RandomNumberGenerator.GetBytes(64);
        Write(path, created, protect, replace: false);
        return new InstallationSecret(created);
    }

    private static void Write(string path, byte[] material, Func<byte[], byte[]>? protect, bool replace)
    {
        var bytes = protect is null ? material : [.. ProtectedMagic, .. protect(material)];
        var target = replace ? path + ".new" : path;
        using (var f = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            f.Write(bytes);
            f.Flush(true);
        }
        if (replace) File.Move(target, path, overwrite: true);
    }

    internal static InstallationSecret ForTests(byte[] material) => new(material);

    public byte[] Fingerprint(byte[] deviceDigest) => HMACSHA256.HashData(Key, deviceDigest);
}

/// <summary>
/// Which adb devices the owner has added (DD-062). Keys are keyed hashes of adb serials (never the serial), each with
/// the identity first seen there, so a different box answering at an enrolled address is not read.
/// </summary>
public interface IEnrolment
{
    bool TryGet(string serialKey, out Guid? identity);
    void Set(string serialKey, Guid? identity);
    /// <summary>The other address key this identity was first seen at, if any (DD-085).</summary>
    string? KeyFor(Guid identity, string except) => null;
    void Remove(string serialKey) { }
}

/// <summary>
/// The owner's enrolment narrowed to ONE box (the consented read-only boot check, L6): every other box reads as not added,
/// and nothing about any other box is changed.
/// </summary>
public sealed class OneBoxEnrolment(IEnrolment inner, string serialKey) : IEnrolment
{
    public bool TryGet(string key, out Guid? identity)
    {
        identity = null;
        return key == serialKey && inner.TryGet(key, out identity);
    }

    public void Set(string key, Guid? identity) { if (key == serialKey) inner.Set(key, identity); }
    public string? KeyFor(Guid identity, string except) => null;
    public void Remove(string key) { }
}

/// <summary>In-memory enrolment (tests; the desktop app persists the same data in its settings).</summary>
public sealed class MemoryEnrolment : IEnrolment
{
    private readonly Dictionary<string, Guid?> _map = new(StringComparer.Ordinal);
    private readonly bool _addEverything;

    /// <param name="addEverything">Tests only: behave as if the owner added every listed device.</param>
    public MemoryEnrolment(bool addEverything = false) => _addEverything = addEverything;

    public IReadOnlyDictionary<string, Guid?> All => _map;

    public bool TryGet(string serialKey, out Guid? identity)
    {
        if (_map.TryGetValue(serialKey, out identity)) return true;
        identity = null;
        return _addEverything;
    }

    public void Set(string serialKey, Guid? identity) => _map[serialKey] = identity;

    public string? KeyFor(Guid identity, string except) => _map.FirstOrDefault(kv => kv.Value == identity && kv.Key != except).Key;

    public void Remove(string serialKey) => _map.Remove(serialKey);
}

/// <summary>
/// Live mode: asks Doctor Dudu's own adb server which devices are listed. Only devices the owner added are read;
/// anything else is listed as "not added" without sending it a single command.
/// </summary>
public sealed class LiveDiscovery(AdbHostClient client, InstallationSecret secret, IEnrolment enrolment, ReadLog? log = null) : IDeviceDiscovery
{
    public bool IsLive => true;

    private string SerialKey(string serial) => Convert.ToHexStringLower(secret.Fingerprint(Encoding.UTF8.GetBytes("DoctorDudu/adb-serial|" + serial)).AsSpan(0, 16));

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Guid Identity, string OldKey)> _moves = new(StringComparer.Ordinal);

    /// <summary>The owner added a box, or confirmed a known box moved to a new address (its record moves with it).</summary>
    public void Enrol(string enrolKey)
    {
        if (_moves.TryRemove(enrolKey, out var move))
        {
            enrolment.Set(enrolKey, move.Identity);
            enrolment.Remove(move.OldKey);
            return;
        }
        enrolment.Set(enrolKey, null);
    }

    private static string Detail(Exception ex) => ex.GetType().Name + ": " + (ex.Message.Length > 160 ? ex.Message[..160] : ex.Message);

    /// <summary>The enrolment key for a LAN address (host:port), or null if it is not one.</summary>
    public string? KeyForAddress(string address) => LanAddress.TryNormalise(address, out var hostPort, out _) ? SerialKey(hostPort) : null;

    public async Task<string> ConnectAsync(string address, CancellationToken ct)
    {
        // Typing the address is the owner adding this box.
        if (LanAddress.TryNormalise(address, out var hostPort, out _) && !enrolment.TryGet(SerialKey(hostPort), out _))
            enrolment.Set(SerialKey(hostPort), null);
        try
        {
            return await client.ConnectAsync(address, ct).ConfigureAwait(false);
        }
        catch (AdbServerNotTrustedException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException or OperationCanceledException)
        {
            log?.Note("CONNECT failed: " + ex.GetType().Name + " " + ReadLog.Category(ex.Message));
            return ex is OperationCanceledException
                ? "The box did not answer in time. Check it is switched on, on the same network, and that network debugging is on (Settings > Device Preferences > Developer options)."
                : "Could not connect (" + Detail(ex) + "). If this keeps happening, close Doctor Dudu and run \"Run Doctor Dudu.cmd\" again.";
        }
    }

    public async Task<DiscoveryResult> DiscoverAsync(CancellationToken ct)
    {
        IReadOnlyList<AdbDeviceEntry> entries;
        try
        {
            entries = await client.ListDevicesAsync(ct).ConfigureAwait(false);
        }
        catch (AdbServerNotTrustedException ex)
        {
            return new DiscoveryResult([], [], ex.Message);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException or OperationCanceledException)
        {
            log?.Note("LIST failed: " + ex.GetType().Name + " " + ReadLog.Category(ex.Message));
            return new DiscoveryResult([], [], "Can't reach adb on this PC (" + Detail(ex) + "). Start Doctor Dudu with \"Run Doctor Dudu.cmd\", which starts adb first.");
        }

        var sources = new List<LiveDeviceSource>();
        var waiting = new List<WaitingDevice>();
        var online = entries.Where(x => x.Online).Select(x => SerialKey(x.Serial)).ToHashSet(StringComparer.Ordinal);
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

            // Doctor Dudu's own server runs with USB and automatic discovery off. A USB or auto-found device here means
            // that isolation is not in effect: it is listed, never read, and cannot be added (DD-080).
            if (!e.Serial.Contains(':', StringComparison.Ordinal) || e.Serial.Contains("._adb-tls", StringComparison.Ordinal))
            {
                waiting.Add(new WaitingDevice(label, "Found over USB or by automatic discovery, which Doctor Dudu's adb should not do. It is not read; check you started Doctor Dudu with Run Doctor Dudu.cmd."));
                continue;
            }
            var serialKey = SerialKey(e.Serial);
            if (!enrolment.TryGet(serialKey, out var enrolledIdentity))
            {
                waiting.Add(new WaitingDevice(label, "Not added. Doctor Dudu reads only the boxes you add.") { EnrolKey = serialKey });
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
                if (enrolledIdentity is { } known && known != id)
                {
                    // Not the box the owner added at this address: nothing more is read from it.
                    waiting.Add(new WaitingDevice(label, "A different box is answering where the one you added was. Nothing was read from it.")
                    { EnrolKey = serialKey, IsReplacement = true });
                    continue;
                }
                if (enrolledIdentity is null)
                {
                    // Known identity at a new address: a moved box (DHCP), or a different box with a cloned identity.
                    // Never merged silently: the owner confirms, or it stays unread (DD-085).
                    // (If the old address is online right now too, these are simultaneous twins: handled as duplicates below.)
                    if (enrolment.KeyFor(id, serialKey) is { } oldKey && !online.Contains(oldKey))
                    {
                        _moves[serialKey] = (id, oldKey);
                        waiting.Add(new WaitingDevice(label, "A box you added before is answering at a new address. Confirm only if you moved it or its address changed; two different boxes must never share a record.")
                        { EnrolKey = serialKey, IsMove = true });
                        continue;
                    }
                    enrolment.Set(serialKey, id);
                }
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
            // Every later read proves, in the same stream, that it came from this box (DD-063).
            IReadExecutor reader = digest is null ? executor : executor.BoundTo(secret.SaltHex, Convert.ToHexStringLower(digest));
            sources.Add(new LiveDeviceSource(id, model, reader, fingerprint, kind)
            {
                Client = client,
                TransportId = e.TransportId,
                SaltHex = secret.SaltHex,
                DeviceDigestHex = digest is null ? null : Convert.ToHexStringLower(digest),
            });
        }

        // Two boxes reporting the same identity (cloned or broken Android IDs): neither gets a stable identity.
        // Each gets a fresh id for this session only, no history, and tier C (no changes) (DD-066).
        foreach (var dup in sources.Where(s => s.IdentityFingerprint.Length > 0).GroupBy(s => s.DeviceId).Where(g => g.Count() > 1).ToList())
            foreach (var s in dup.ToList())
            {
                sources[sources.IndexOf(s)] = s with { DeviceId = Guid.NewGuid(), IdentityFingerprint = ReadOnlyMemory<byte>.Empty, DeviceDigestHex = null, Alias = s.Alias + " (same identity as another box)" };
            }

        // Same model twice: number them so the owner can tell them apart (identity still comes from the fingerprint).
        var named = sources.GroupBy(s => s.Alias, StringComparer.Ordinal)
            .SelectMany(g => g.Count() == 1 ? g : g.OrderBy(s => s.DeviceId).Select((s, i) => s with { Alias = $"{s.Alias} ({i + 1})" }))
            .ToList<IDeviceSource>();
        return new DiscoveryResult(named, waiting, null);
    }
}
