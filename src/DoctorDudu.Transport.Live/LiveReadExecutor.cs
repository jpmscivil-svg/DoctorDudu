using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Transport.Live;

/// <summary>
/// Runs registered reads on one real device through the local adb server. Every command is re-checked
/// against the read registry before it is sent; there is no other way in. One connection per read.
/// </summary>
public sealed class LiveReadExecutor(AdbHostClient client, long transportId) : IReadExecutor
{
    public long TransportId { get; } = transportId;

    public async Task<ReadOutput> ExecuteAsync(ShellCommand command, CancellationToken ct)
    {
        ReadRegistry.Recognise(command);
        try
        {
            var r = await client.ShellAsync(TransportId, command, ShellLimits.ReadDefault, ct).ConfigureAwait(false);
            return new ReadOutput(r.Outcome, Encoding.UTF8.GetString(r.Stdout), Encoding.UTF8.GetString(r.Stderr), r.ExitCode, r.Error);
        }
        catch (Exception ex) when (ex is IOException or AdbProtocolException or System.Net.Sockets.SocketException)
        {
            return new ReadOutput(ShellOutcome.EndedWithoutExit, "", "", null, "Connection lost: " + ex.Message);
        }
    }
}
