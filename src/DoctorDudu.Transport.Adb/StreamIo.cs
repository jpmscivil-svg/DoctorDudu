namespace DoctorDudu.Transport.Adb;

public sealed class AdbProtocolException(string message) : Exception(message);

internal static class StreamIo
{
    /// <summary>Reads exactly buffer.Length bytes; partial reads are normal. Returns false on clean EOF before the first byte.</summary>
    public static async ValueTask<bool> ReadExactlyOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new AdbProtocolException($"Stream ended after {read} of {buffer.Length} bytes.");
            }
            read += n;
        }
        return true;
    }

    public static async ValueTask ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        if (!await ReadExactlyOrEofAsync(stream, buffer, ct).ConfigureAwait(false))
            throw new AdbProtocolException("Stream ended unexpectedly.");
    }
}
