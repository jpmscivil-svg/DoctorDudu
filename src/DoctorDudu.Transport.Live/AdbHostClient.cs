using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Transport.Live;

/// <summary>One line of "host:devices-l". The serial stays in memory only; it is never stored or shown.</summary>
public sealed record AdbDeviceEntry(string Serial, string State, long TransportId, string? Model)
{
    public bool Online => State == "device";
}

/// <summary>
/// The only network code in Doctor Dudu G2. It talks to the adb server on this PC's loopback address,
/// port 5037, and nowhere else (ADB_SERVER_SOCKET and remote servers are deliberately not supported).
/// Every operation uses a fresh connection, never retries and never starts or kills the server.
/// Host services used: devices-l, connect (LAN boxes only), transport-id + shell,v2,raw (registered reads only).
/// </summary>
public sealed class AdbHostClient
{
    public const int ServerPort = 5037;
    private const int MaxReplyBytes = 64 * 1024;

    private readonly Func<CancellationToken, ValueTask<Stream>> _open;

    internal AdbHostClient(Func<CancellationToken, ValueTask<Stream>> open) => _open = open;

    public static AdbHostClient Loopback() => new(OpenLoopbackAsync);

    private static async ValueTask<Stream> OpenLoopbackAsync(CancellationToken ct)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(IPAddress.Loopback, ServerPort, timeout.Token).ConfigureAwait(false);
            return new OwnedStream(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<AdbDeviceEntry>> ListDevicesAsync(CancellationToken ct)
    {
        var text = await HostQueryAsync("host:devices-l", ct).ConfigureAwait(false);
        return DevicesListParser.Parse(text);
    }

    /// <summary>Connects adb to a box on the local network. Only private IPv4 addresses are accepted.</summary>
    public async Task<string> ConnectAsync(string address, CancellationToken ct)
    {
        if (!LanAddress.TryNormalise(address, out var hostPort, out var why)) return why;
        return await HostQueryAsync("host:connect:" + hostPort, ct).ConfigureAwait(false);
    }

    /// <summary>Runs one registered read on one transport over a fresh connection.</summary>
    public async Task<ShellResult> ShellAsync(long transportId, ShellCommand command, ShellLimits limits, CancellationToken ct)
    {
        var stream = await _open(ct).ConfigureAwait(false);
        await using var session = new AdbSession(stream);
        var status = await session.SelectTransportAsync(transportId, ct).ConfigureAwait(false);
        if (status is SmartSocketStatus.Fail f)
            return new ShellResult(ShellOutcome.ProtocolError, [], [], null, "Device not available: " + f.Reason);
        return await session.RunShellAsync(command, limits, ct).ConfigureAwait(false);
    }

    private async Task<string> HostQueryAsync(string service, CancellationToken ct)
    {
        await using var stream = await _open(ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await stream.WriteAsync(SmartSocket.EncodeRequest(service), timeout.Token).ConfigureAwait(false);
        await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
        var status = await SmartSocket.ReadStatusAsync(stream, timeout.Token).ConfigureAwait(false);
        if (status is SmartSocketStatus.Fail fail) throw new AdbProtocolException("adb refused: " + fail.Reason);
        return await SmartSocket.ReadProtocolStringAsync(stream, MaxReplyBytes, timeout.Token).ConfigureAwait(false);
    }

    private sealed class OwnedStream(TcpClient client) : Stream
    {
        private readonly NetworkStream _inner = client.GetStream();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _inner.Dispose(); client.Dispose(); }
            base.Dispose(disposing);
        }
    }
}

/// <summary>Parses "host:devices-l" output (adb transport.cpp append_transport: serial, state, key:value..., transport_id last).</summary>
public static class DevicesListParser
{
    public static IReadOnlyList<AdbDeviceEntry> Parse(string text)
    {
        var list = new List<AdbDeviceEntry>();
        foreach (var raw in text.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            var tokens = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 3) continue;
            var last = tokens[^1];
            if (!last.StartsWith("transport_id:", StringComparison.Ordinal) ||
                !long.TryParse(last["transport_id:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0) continue;
            var model = tokens.FirstOrDefault(t => t.StartsWith("model:", StringComparison.Ordinal))?["model:".Length..];
            list.Add(new AdbDeviceEntry(tokens[0], tokens[1], id, model));
        }
        return list;
    }
}

/// <summary>Validates a box address typed by the owner: private IPv4 (RFC 1918 or link-local) with an optional port.</summary>
public static class LanAddress
{
    public static bool TryNormalise(string? input, out string hostPort, out string reason)
    {
        hostPort = "";
        var text = (input ?? "").Trim();
        var port = 5555;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var host = colon < 0 ? text : text[..colon];
        if (colon >= 0 && (!int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
        {
            reason = "That port number is not valid.";
            return false;
        }
        var parts = host.Split('.');
        if (parts.Length != 4 || !parts.All(p => p.Length is >= 1 and <= 3 && p.All(char.IsAsciiDigit) && int.Parse(p, CultureInfo.InvariantCulture) <= 255 && (p.Length == 1 || p[0] != '0')))
        {
            reason = "Type the box's IP address, for example the one shown in its Network settings.";
            return false;
        }
        var b = parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        var isPrivate = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        if (!isPrivate)
        {
            reason = "Doctor Dudu only connects to boxes on your home network (a private address).";
            return false;
        }
        hostPort = $"{host}:{port.ToString(CultureInfo.InvariantCulture)}";
        reason = "";
        return true;
    }
}
