namespace DoctorDudu.Transport.Adb;

public sealed record ShellLimits(int MaxOutputBytes, TimeSpan Timeout)
{
    public static ShellLimits ReadDefault { get; } = new(512 * 1024, TimeSpan.FromSeconds(20));
}

/// <summary>
/// One adb server connection used for exactly one device service: select transport by id, then run one
/// shell-v2 raw command. It never retries, never reconnects and never starts a server; a new operation
/// needs a new connection and a fresh identity check by the caller.
/// The stream is supplied by the caller. G1 ships no code that opens network connections; tests use an
/// in-memory fake server.
/// </summary>
public sealed class AdbSession(Stream stream) : IAsyncDisposable
{
    private enum Phase { New, TransportSelected, Used, Broken }

    private Phase _phase = Phase.New;

    public async ValueTask<SmartSocketStatus> SelectTransportAsync(long transportId, CancellationToken ct)
    {
        if (_phase != Phase.New) throw new InvalidOperationException("Transport can only be selected once per connection.");
        try
        {
            await stream.WriteAsync(SmartSocket.EncodeRequest(SmartSocket.TransportIdService(transportId)), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            var status = await SmartSocket.ReadStatusAsync(stream, ct).ConfigureAwait(false);
            _phase = status is SmartSocketStatus.Okay ? Phase.TransportSelected : Phase.Broken;
            return status;
        }
        catch
        {
            _phase = Phase.Broken;
            throw;
        }
    }

    public async ValueTask<ShellResult> RunShellAsync(ShellCommand command, ShellLimits limits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (_phase != Phase.TransportSelected) throw new InvalidOperationException("Select a transport first; each connection runs one command.");
        _phase = Phase.Used;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limits.Timeout);
        var decoder = new ShellV2Decoder(limits.MaxOutputBytes);
        try
        {
            await stream.WriteAsync(SmartSocket.EncodeRequest(command.ToServiceString()), timeout.Token).ConfigureAwait(false);
            await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
            var status = await SmartSocket.ReadStatusAsync(stream, timeout.Token).ConfigureAwait(false);
            if (status is SmartSocketStatus.Fail fail)
                return new ShellResult(ShellOutcome.ProtocolError, [], [], null, "Service refused: " + fail.Reason);

            var buffer = new byte[16 * 1024];
            while (true)
            {
                var n = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    if (decoder.Exited) return Result(ShellOutcome.Exited, decoder);
                    var why = decoder.InsidePacket ? "Stream ended inside a packet." : "Stream ended before exit.";
                    return new ShellResult(ShellOutcome.EndedWithoutExit, decoder.Stdout, decoder.Stderr, null, why);
                }
                if (!decoder.Feed(buffer.AsSpan(0, n)))
                {
                    if (decoder.LimitExceeded) return Result(ShellOutcome.OutputLimitExceeded, decoder, "Output limit exceeded.");
                    return Result(ShellOutcome.ProtocolError, decoder, decoder.Error);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return Result(ShellOutcome.Cancelled, decoder, ct.IsCancellationRequested ? "Cancelled." : "Timed out.");
        }
        catch (AdbProtocolException ex)
        {
            return Result(ShellOutcome.ProtocolError, decoder, ex.Message);
        }
        catch (IOException ex)
        {
            return Result(ShellOutcome.EndedWithoutExit, decoder, "Connection lost: " + ex.Message);
        }
    }

    private static ShellResult Result(ShellOutcome outcome, ShellV2Decoder d, string? error = null) =>
        new(outcome, d.Stdout, d.Stderr, d.ExitCode, error);

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}
