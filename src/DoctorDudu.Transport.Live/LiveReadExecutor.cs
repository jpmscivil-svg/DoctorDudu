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

    private string? _saltHex;
    private string? _digestHex;

    /// <summary>Message for a read answered by a box other than the one identified at discovery.</summary>
    public const string DifferentBox = "A different box answered (its identity did not match), so nothing it sent was used.";

    /// <summary>
    /// The same reads, each proving in the same stream that it came from the box identified at discovery (DD-063).
    /// A read whose proof is missing or different is returned as a protocol error and its data is dropped.
    /// </summary>
    public LiveReadExecutor BoundTo(string saltHex, string digestHex) =>
        new(client, TransportId, log) { _saltHex = saltHex, _digestHex = digestHex };

    /// <summary>
    /// Package dumps can be large on real boxes (Google Play services runs to megabytes), so that one
    /// template gets a bigger output cap and longer time; everything else keeps the default.
    /// </summary>
    public static ShellLimits LimitsFor(ShellCommand command) => command.TemplateId is "dumpsys-package" or "dumpsys-packages" or "netstats"
        ? new ShellLimits(16 * 1024 * 1024, TimeSpan.FromSeconds(60))
        : ShellLimits.ReadDefault;

    public async Task<ReadOutput> ExecuteAsync(ShellCommand command, CancellationToken ct)
    {
        var request = ReadRegistry.Recognise(command);
        var bound = _saltHex is not null && _digestHex is not null && request is not ReadRequest.IdentityDigest
            ? ReadRegistry.Build(new ReadRequest.Bound(_saltHex, Application.Workspace.UserId, request))
            : null;
        try
        {
            var started = ReadLog.Start();
            var r = await client.ShellAsync(TransportId, bound ?? command, LimitsFor(command), ct).ConfigureAwait(false);
            log?.Record(TransportId, command, r, started);
            var stdout = Encoding.UTF8.GetString(r.Stdout);
            if (bound is not null && r.Outcome is ShellOutcome.Exited)
            {
                var (status, digest, data) = IdentityDigestParser.ParseBound(stdout, _saltHex!, Application.Workspace.UserId);
                if (status != IdentityDigestStatus.Usable || digest is null || Convert.ToHexStringLower(digest) != _digestHex)
                    return new ReadOutput(ShellOutcome.ProtocolError, "", "", null, DifferentBox);
                stdout = data!;
            }
            else if (bound is not null)
            {
                // Cut short: the identity proof cannot be told apart from the data, so none of it is used.
                return new ReadOutput(r.Outcome, "", "", r.ExitCode, r.Error ?? r.Outcome.ToString());
            }
            if (log?.SaveRawDumps == true && command.TemplateId is "netstats" or "proc-net" or "meminfo-processes" or "appops-query")
                log.SaveRaw(command.Text, Encoding.UTF8.GetBytes(stdout), r.Stderr);
            return new ReadOutput(r.Outcome, stdout, Encoding.UTF8.GetString(r.Stderr), r.ExitCode, r.Error);
        }
        catch (Exception ex) when (ex is IOException or AdbProtocolException or System.Net.Sockets.SocketException)
        {
            return new ReadOutput(ShellOutcome.EndedWithoutExit, "", "", null, "Connection lost: " + ex.Message);
        }
    }
}
