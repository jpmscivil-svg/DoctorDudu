using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Transport.Live;

/// <summary>The program on Doctor Dudu's adb port is not the owner's adb, so nothing is sent to it.</summary>
public sealed class AdbServerNotTrustedException(string message) : IOException(message);

/// <summary>One line of "host:devices-l". The serial stays in memory only; it is never stored or shown.</summary>
public sealed record AdbDeviceEntry(string Serial, string State, long TransportId, string? Model)
{
    public bool Online => State == "device";
}

/// <summary>Confirms that the program listening on Doctor Dudu's adb port is the owner's own adb (DD-062).</summary>
public interface IAdbServerCheck
{
    /// <summary>Null when the listener on this loopback port is the expected adb; otherwise why not.</summary>
    string? Problem(int port);

    /// <summary>After connecting and before sending anything: is the other end of this very connection the right server (DD-080)?</summary>
    string? VerifyConnection(int serverPort) => null;

    /// <summary>The same, for the connection with this exact local port (DD-102). Defaults to the port-wide check.</summary>
    string? VerifyConnection(int serverPort, int localPort) => VerifyConnection(serverPort);
}

/// <summary>
/// The only adb network code in Doctor Dudu. It talks to Doctor Dudu's own adb server on this PC's loopback
/// address, on a private port (5038, never the shared default 5037 that Android Studio and other tools use),
/// and nowhere else. Before every connection the listener on that port is checked to be the owner's adb
/// (<see cref="IAdbServerCheck"/>); there is no fallback to any other server. Every operation uses a fresh
/// connection, never retries and never starts or kills the server.
/// Host services used: devices-l, connect (LAN boxes only), transport-id + shell,v2,raw (registered reads only).
/// </summary>
public sealed class AdbHostClient
{
    /// <summary>Doctor Dudu's own server port. The launcher starts adb here with USB and mDNS switched off.</summary>
    public const int OwnServerPort = 5038;
    private const int MaxReplyBytes = 64 * 1024;
    private static readonly TimeSpan SelectDeadline = TimeSpan.FromSeconds(10);

    private readonly Func<CancellationToken, ValueTask<Stream>> _open;

    internal AdbHostClient(Func<CancellationToken, ValueTask<Stream>> open) => _open = open;

    /// <summary>A client for the own server, checking the listener before each connection.</summary>
    public static AdbHostClient Loopback(IAdbServerCheck check, int port = OwnServerPort)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (port == 5037) throw new ArgumentException("Doctor Dudu does not use the shared default adb server.", nameof(port));
        return new(ct => OpenLoopbackAsync(port, check, ct));
    }

    private static async ValueTask<Stream> OpenLoopbackAsync(int port, IAdbServerCheck check, CancellationToken ct)
    {
        if (check.Problem(port) is { } problem) throw new AdbServerNotTrustedException(problem);
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
            // The listener was checked before connecting; now the connection itself, before any byte is sent (DD-080).
            var local = client.Client.LocalEndPoint is IPEndPoint ep ? ep.Port : -1;
            if (check.VerifyConnection(port, local) is { } wrong) throw new AdbServerNotTrustedException(wrong);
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

    /// <summary>Stops Doctor Dudu's own adb server when Doctor Dudu closes, so its lifetime is the session's (DD-080).</summary>
    public async Task KillServerAsync(CancellationToken ct)
    {
        await using var stream = await _open(ct).ConfigureAwait(false);
        await stream.WriteAsync(SmartSocket.EncodeRequest("host:kill"), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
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
        // An absolute deadline for transport selection: a listener that accepts but never answers cannot hang a scan (DD-078).
        using var select = CancellationTokenSource.CreateLinkedTokenSource(ct);
        select.CancelAfter(SelectDeadline);
        SmartSocketStatus status;
        try
        {
            status = await session.SelectTransportAsync(transportId, select.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ShellResult(ShellOutcome.ProtocolError, [], [], null, "Device not available: adb did not answer in time");
        }
        if (status is SmartSocketStatus.Fail f)
            return new ShellResult(ShellOutcome.ProtocolError, [], [], null, "Device not available: " + f.Reason);
        return await session.RunShellAsync(command, limits, ct).ConfigureAwait(false);
    }

    /// <summary>Runs one guarded change with a host decision mid-stream (see <see cref="AdbSession.RunWithReplyAsync"/>).</summary>
    public async Task<ShellResult> ShellWithReplyAsync(long transportId, ShellCommand command, ShellLimits limits, string readyMarker,
        Func<byte[], byte[], string> decide, CancellationToken ct, bool endLine = true, Action? answered = null)
    {
        var stream = await _open(ct).ConfigureAwait(false);
        await using var session = new AdbSession(stream);
        using var select = CancellationTokenSource.CreateLinkedTokenSource(ct);
        select.CancelAfter(SelectDeadline);
        SmartSocketStatus status;
        try
        {
            status = await session.SelectTransportAsync(transportId, select.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ShellResult(ShellOutcome.ProtocolError, [], [], null, "Device not available: adb did not answer in time");
        }
        if (status is SmartSocketStatus.Fail f)
            return new ShellResult(ShellOutcome.ProtocolError, [], [], null, "Device not available: " + f.Reason);
        return await session.RunWithReplyAsync(command, limits, readyMarker, decide, ct, endLine, answered).ConfigureAwait(false);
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
