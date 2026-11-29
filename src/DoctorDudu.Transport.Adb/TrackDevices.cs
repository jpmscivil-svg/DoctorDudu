namespace DoctorDudu.Transport.Adb;

/// <summary>ConnectionState values from proto/adb_host.proto (lineage-24.0 @ f8336024).</summary>
public enum AdbConnectionState
{
    Any = 0, Connecting = 1, Authorizing = 2, Unauthorized = 3, NoPermission = 4, Detached = 5,
    Offline = 6, Bootloader = 7, Device = 8, Host = 9, Recovery = 10, Sideload = 11, Rescue = 12,
}

public enum AdbConnectionType { Unknown = 0, Usb = 1, Socket = 2 }

public sealed record TrackedDevice(string Serial, AdbConnectionState State, string Model, AdbConnectionType Type, long TransportId);

/// <summary>
/// Minimal decoder for "host:track-devices-proto-binary" events: each event is a "%04x"-framed
/// adb.proto.Devices message. Only the fields Doctor Dudu needs are read; unknown fields are skipped.
/// Device: serial=1 (string), state=2 (enum), model=5 (string), connection_type=7 (enum), transport_id=10 (int64).
/// </summary>
public static class DevicesProto
{
    public static IReadOnlyList<TrackedDevice> Decode(ReadOnlySpan<byte> devicesMessage)
    {
        var result = new List<TrackedDevice>();
        var r = new ProtoReader(devicesMessage);
        while (!r.End)
        {
            var (field, wire) = r.ReadTag();
            if (field == 1 && wire == 2) result.Add(DecodeDevice(r.ReadBytes()));
            else r.Skip(wire);
        }
        return result;
    }

    private static TrackedDevice DecodeDevice(ReadOnlySpan<byte> bytes)
    {
        string serial = "", model = "";
        var state = AdbConnectionState.Any;
        var type = AdbConnectionType.Unknown;
        long id = 0;
        var r = new ProtoReader(bytes);
        while (!r.End)
        {
            var (field, wire) = r.ReadTag();
            switch (field, wire)
            {
                case (1, 2): serial = System.Text.Encoding.UTF8.GetString(r.ReadBytes()); break;
                case (2, 0): state = (AdbConnectionState)(int)r.ReadVarint(); break;
                case (5, 2): model = System.Text.Encoding.UTF8.GetString(r.ReadBytes()); break;
                case (7, 0): type = (AdbConnectionType)(int)r.ReadVarint(); break;
                case (10, 0): id = (long)r.ReadVarint(); break;
                default: r.Skip(wire); break;
            }
        }
        return new TrackedDevice(serial, state, model, type, id);
    }

    /// <summary>Encoder used by the test fake; kept beside the decoder so both share one schema.</summary>
    public static byte[] Encode(IEnumerable<TrackedDevice> devices)
    {
        var outer = new MemoryStream();
        foreach (var d in devices)
        {
            var inner = new MemoryStream();
            WriteString(inner, 1, d.Serial);
            WriteVarintField(inner, 2, (ulong)d.State);
            WriteString(inner, 5, d.Model);
            WriteVarintField(inner, 7, (ulong)d.Type);
            WriteVarintField(inner, 10, (ulong)d.TransportId);
            WriteBytes(outer, 1, inner.ToArray());
        }
        return outer.ToArray();
    }

    private static void WriteString(Stream s, int field, string value) => WriteBytes(s, field, System.Text.Encoding.UTF8.GetBytes(value));

    private static void WriteBytes(Stream s, int field, byte[] value)
    {
        WriteVarint(s, (ulong)(field << 3 | 2));
        WriteVarint(s, (ulong)value.Length);
        s.Write(value);
    }

    private static void WriteVarintField(Stream s, int field, ulong value)
    {
        WriteVarint(s, (ulong)(field << 3));
        WriteVarint(s, value);
    }

    private static void WriteVarint(Stream s, ulong v)
    {
        while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; }
        s.WriteByte((byte)v);
    }

    private ref struct ProtoReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos;

        public readonly bool End => _pos >= _data.Length;

        public (int Field, int Wire) ReadTag()
        {
            var tag = ReadVarint();
            return ((int)(tag >> 3), (int)(tag & 7));
        }

        public ulong ReadVarint()
        {
            ulong result = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (_pos >= _data.Length) throw new AdbProtocolException("Truncated varint.");
                var b = _data[_pos++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
            }
            throw new AdbProtocolException("Varint too long.");
        }

        public ReadOnlySpan<byte> ReadBytes()
        {
            var len = ReadVarint();
            if (len > (ulong)(_data.Length - _pos)) throw new AdbProtocolException("Truncated length-delimited field.");
            var slice = _data.Slice(_pos, (int)len);
            _pos += (int)len;
            return slice;
        }

        public void Skip(int wire)
        {
            switch (wire)
            {
                case 0: ReadVarint(); break;
                case 1: Advance(8); break;
                case 2: ReadBytes(); break;
                case 5: Advance(4); break;
                default: throw new AdbProtocolException("Unsupported wire type.");
            }
        }

        private void Advance(int n)
        {
            if (_pos + n > _data.Length) throw new AdbProtocolException("Truncated field.");
            _pos += n;
        }
    }
}

public enum BindingVerdict { StillValid, Invalidated }

/// <summary>
/// Watches device-list events for one bound transport. Any event in which the bound transport is
/// missing, not in DEVICE state, or reports a different serial invalidates the binding for good.
/// The feed is advisory only: it is never identity proof (architecture 15 §2).
/// </summary>
public sealed class TransportBindingWatch(long transportId, string expectedSerial)
{
    public BindingVerdict Verdict { get; private set; } = BindingVerdict.StillValid;
    public string? Reason { get; private set; }

    public BindingVerdict Observe(IReadOnlyList<TrackedDevice> snapshot)
    {
        if (Verdict == BindingVerdict.Invalidated) return Verdict;
        var match = snapshot.Where(d => d.TransportId == transportId).ToList();
        if (match.Count != 1) return Invalidate(match.Count == 0 ? "Transport disappeared." : "Duplicate transport id in feed.");
        var d = match[0];
        if (d.State != AdbConnectionState.Device) return Invalidate($"Transport state changed to {d.State}.");
        if (!string.Equals(d.Serial, expectedSerial, StringComparison.Ordinal)) return Invalidate("Transport serial changed.");
        return Verdict;
    }

    private BindingVerdict Invalidate(string reason)
    {
        Verdict = BindingVerdict.Invalidated;
        Reason = reason;
        return Verdict;
    }
}
