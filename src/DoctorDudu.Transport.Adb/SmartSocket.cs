using System.Text;

namespace DoctorDudu.Transport.Adb;

public abstract record SmartSocketStatus
{
    public sealed record Okay : SmartSocketStatus;
    public sealed record Fail(string Reason) : SmartSocketStatus;
}

/// <summary>
/// ADB host "smart socket" framing, verified against packages/modules/adb (lineage-24.0 @ f8336024):
/// requests are "%04x" byte length + service bytes (adb_io.cpp:37-47); replies are "OKAY", or
/// "FAIL" followed by a "%04x"-framed reason (adb_io.cpp:68-74).
/// </summary>
public static class SmartSocket
{
    /// <summary>Doctor Dudu's own bound, far below adb's 1 MiB limit.</summary>
    public const int MaxServiceBytes = 4096;
    public const int MaxFailReasonBytes = 4096;

    public static byte[] EncodeRequest(string service)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (service.Length == 0) throw new ArgumentException("Empty service.", nameof(service));
        foreach (var c in service)
        {
            if (c < 0x20 || c > 0x7E)
                throw new ArgumentException("Service text must be printable ASCII.", nameof(service));
        }
        var body = Encoding.ASCII.GetBytes(service);
        if (body.Length > MaxServiceBytes)
            throw new ArgumentException("Service request too long.", nameof(service));
        var header = Encoding.ASCII.GetBytes(body.Length.ToString("x4"));
        return [.. header, .. body];
    }

    public static async ValueTask<SmartSocketStatus> ReadStatusAsync(Stream stream, CancellationToken ct)
    {
        var status = new byte[4];
        await StreamIo.ReadExactlyAsync(stream, status, ct).ConfigureAwait(false);
        var text = Encoding.ASCII.GetString(status);
        if (text == "OKAY") return new SmartSocketStatus.Okay();
        if (text != "FAIL") throw new AdbProtocolException("Unexpected status from adb server.");

        var reasonLength = await ReadHexLengthAsync(stream, ct).ConfigureAwait(false);
        if (reasonLength > MaxFailReasonBytes) throw new AdbProtocolException("FAIL reason too long.");
        var reason = new byte[reasonLength];
        await StreamIo.ReadExactlyAsync(stream, reason, ct).ConfigureAwait(false);
        return new SmartSocketStatus.Fail(Encoding.UTF8.GetString(reason));
    }

    /// <summary>Reads an adb "protocol string": a 4-hex-digit length then that many bytes (adb_io.cpp SendProtocolString).</summary>
    public static async ValueTask<string> ReadProtocolStringAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var length = await ReadHexLengthAsync(stream, ct).ConfigureAwait(false);
        if (length > maxBytes) throw new AdbProtocolException("adb reply too long.");
        var body = new byte[length];
        await StreamIo.ReadExactlyAsync(stream, body, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(body);
    }

    /// <summary>Reads a 4-character lowercase-or-uppercase hex length.</summary>
    public static async ValueTask<int> ReadHexLengthAsync(Stream stream, CancellationToken ct)
    {
        var hex = new byte[4];
        await StreamIo.ReadExactlyAsync(stream, hex, ct).ConfigureAwait(false);
        return ParseHexLength(hex);
    }

    internal static int ParseHexLength(ReadOnlySpan<byte> hex)
    {
        if (hex.Length != 4) throw new AdbProtocolException("Length must be 4 hex digits.");
        var value = 0;
        foreach (var b in hex)
        {
            int digit = b switch
            {
                >= (byte)'0' and <= (byte)'9' => b - '0',
                >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
                _ => throw new AdbProtocolException("Invalid hex length."),
            };
            value = (value << 4) | digit;
        }
        return value;
    }

    /// <summary>Selects one transport by id. Never uses "transport-any", serial or address selection.</summary>
    public static string TransportIdService(long transportId) =>
        transportId > 0
            ? $"host:transport-id:{transportId.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : throw new ArgumentOutOfRangeException(nameof(transportId), "Transport id must be positive.");

    public const string TrackDevicesProtoBinary = "host:track-devices-proto-binary";
}
