using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Transport.Live;

/// <summary>
/// Runs registered reads on one real device through the local adb server. Every command is re-checked
/// against the read registry before it is sent; there is no other way in. One connection per read.
/// </summary>
public sealed class LiveReadExecutor(AdbHostClient client, long transportId, ReadLog? log = null) : IReadExecutor
{
    public long TransportId { get; } = transportId;

    /// <summary>
    /// Package dumps can be large on real boxes (Google Play services runs to megabytes), so that one
    /// template gets a bigger output cap and longer time; everything else keeps the default.
    /// </summary>
    public static ShellLimits LimitsFor(ShellCommand command) => command.TemplateId is "dumpsys-package" or "netstats"
        ? new ShellLimits(16 * 1024 * 1024, TimeSpan.FromSeconds(60))
        : ShellLimits.ReadDefault;

    public async Task<ReadOutput> ExecuteAsync(ShellCommand command, CancellationToken ct)
    {
        ReadRegistry.Recognise(command);
        try
        {
            var started = ReadLog.Start();
            var r = await client.ShellAsync(TransportId, command, LimitsFor(command), ct).ConfigureAwait(false);
            log?.Record(TransportId, command, r, started);
            if (command.TemplateId is "netstats" or "proc-net" or "meminfo-processes" or "appops-query") log?.SaveRaw(command.Text, r.Stdout, r.Stderr);
            return new ReadOutput(r.Outcome, Encoding.UTF8.GetString(r.Stdout), Encoding.UTF8.GetString(r.Stderr), r.ExitCode, r.Error);
        }
        catch (Exception ex) when (ex is IOException or AdbProtocolException or System.Net.Sockets.SocketException)
        {
            return new ReadOutput(ShellOutcome.EndedWithoutExit, "", "", null, "Connection lost: " + ex.Message);
        }
    }
}
