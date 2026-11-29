using System.Buffers.Binary;

namespace DoctorDudu.Transport.Adb;

/// <summary>Shell protocol packet ids (shell_protocol.h:44-54, lineage-24.0 @ f8336024).</summary>
public enum ShellPacketId : byte
{
    Stdin = 0,
    Stdout = 1,
    Stderr = 2,
    Exit = 3,
    CloseStdin = 4,
    WindowSizeChange = 5,
}

public readonly record struct ShellPacket(ShellPacketId Id, byte[] Payload);

/// <summary>
/// Shell-v2 framing: 1-byte id + uint32 payload length in host byte order (memcpy in
/// shell_service_protocol.cpp:39-59), i.e. little-endian on every Android/x86/ARM target we support.
/// Payloads are bounded by adb's MAX_PAYLOAD (1 MiB) minus the 5-byte header.
/// </summary>
public static class ShellV2
{
    public const int HeaderSize = 5;
    public const int MaxPayload = 1024 * 1024 - HeaderSize;

    public static byte[] Encode(ShellPacketId id, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload) throw new ArgumentException("Payload too large.", nameof(payload));
        var buffer = new byte[HeaderSize + payload.Length];
        buffer[0] = (byte)id;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1, 4), (uint)payload.Length);
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }
}

public enum ShellOutcome
{
    /// <summary>An exit packet was received. Exit code alone is never treated as success.</summary>
    Exited,
    /// <summary>The stream ended before an exit packet.</summary>
    EndedWithoutExit,
    ProtocolError,
    OutputLimitExceeded,
    Cancelled,
}

public sealed record ShellResult(ShellOutcome Outcome, byte[] Stdout, byte[] Stderr, int? ExitCode, string? Error)
{
    public bool CompletedCleanly => Outcome == ShellOutcome.Exited;
}

/// <summary>
/// Incremental decoder for device-to-host shell-v2 traffic. Handles fragmentation and coalescing,
/// rejects unknown or host-only ids, duplicate exits, malformed exit payloads and post-exit bytes.
/// </summary>
public sealed class ShellV2Decoder(int maxTotalOutputBytes)
{
    private readonly MemoryStream _stdout = new();
    private readonly MemoryStream _stderr = new();
    private readonly byte[] _header = new byte[ShellV2.HeaderSize];
    private int _headerFill;
    private byte[]? _payload;
    private int _payloadFill;
    private ShellPacketId _currentId;

    public int? ExitCode { get; private set; }
    public bool Exited => ExitCode.HasValue;
    public string? Error { get; private set; }
    public bool LimitExceeded { get; private set; }
    public bool InsidePacket => _headerFill > 0 || _payload is not null;

    public byte[] Stdout => _stdout.ToArray();
    public byte[] Stderr => _stderr.ToArray();

    /// <summary>Feeds bytes; returns false once the stream must be abandoned.</summary>
    public bool Feed(ReadOnlySpan<byte> data)
    {
        if (Error is not null || LimitExceeded) return false;
        var i = 0;
        while (i < data.Length)
        {
            if (Exited) return Fail("Bytes received after exit packet.");

            if (_payload is null)
            {
                var take = Math.Min(ShellV2.HeaderSize - _headerFill, data.Length - i);
                data.Slice(i, take).CopyTo(_header.AsSpan(_headerFill));
                _headerFill += take;
                i += take;
                if (_headerFill < ShellV2.HeaderSize) continue;

                var id = _header[0];
                var length = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(1, 4));
                _headerFill = 0;
                if (id is not ((byte)ShellPacketId.Stdout or (byte)ShellPacketId.Stderr or (byte)ShellPacketId.Exit))
                    return Fail($"Unexpected packet id {id} from device.");
                if (length > ShellV2.MaxPayload) return Fail("Packet length exceeds protocol maximum.");
                _currentId = (ShellPacketId)id;
                if (_currentId == ShellPacketId.Exit && length != 1) return Fail("Exit packet must carry exactly one byte.");
                _payload = new byte[length];
                _payloadFill = 0;
                if (length == 0) { if (!Complete()) return false; }
                continue;
            }

            var need = _payload.Length - _payloadFill;
            var chunk = Math.Min(need, data.Length - i);
            data.Slice(i, chunk).CopyTo(_payload.AsSpan(_payloadFill));
            _payloadFill += chunk;
            i += chunk;
            if (_payloadFill == _payload.Length && !Complete()) return false;
        }
        return true;
    }

    private bool Complete()
    {
        var payload = _payload!;
        _payload = null;
        switch (_currentId)
        {
            case ShellPacketId.Stdout:
                return Append(_stdout, payload);
            case ShellPacketId.Stderr:
                return Append(_stderr, payload);
            case ShellPacketId.Exit:
                ExitCode = payload[0];
                return true;
            default:
                return Fail("Unexpected packet.");
        }
    }

    private bool Append(MemoryStream target, byte[] payload)
    {
        if (_stdout.Length + _stderr.Length + payload.Length > maxTotalOutputBytes)
        {
            LimitExceeded = true;
            return false;
        }
        target.Write(payload);
        return true;
    }

    private bool Fail(string message)
    {
        Error = message;
        return false;
    }
}
