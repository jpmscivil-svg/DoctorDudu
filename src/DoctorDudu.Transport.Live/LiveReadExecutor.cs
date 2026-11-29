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

    /// <summary>The adb client this session reads through (for the write module's guarded session on the same server).</summary>
    internal AdbHostClient Client => client;

    private string? _bootId;
    private int _ended;

    /// <summary>
    /// Set for good when a read proves a different box or a different boot answered (DD-109). From then on every read
    /// is refused without being sent: a session that was disturbed once is never stitched back together.
    /// </summary>
    public bool SessionEnded => Volatile.Read(ref _ended) == 1;

    /// <summary>Ends the session for good from outside the read path (a guarded change saw a different box or boot, or an unknown result, DD-118).</summary>
    internal void End() => Volatile.Write(ref _ended, 1);

    /// <summary>Message for any read after the session ended.</summary>
    public const string Ended = "The connection to this box was interrupted (a restart or a different box answered). Use Find boxes, then scan again.";
    /// <summary>The boot id seen by the first identity-bound read ("" if the box does not let the shell read it).</summary>
    public string? SessionBootId => _bootId;

    /// <summary>Message for a read that came from the same box after a restart: the session is over (DD-086).</summary>
    public const string Restarted = "The box restarted since Doctor Dudu found it. Use Find boxes, then scan again.";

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
        if (SessionEnded) return new ReadOutput(ShellOutcome.ProtocolError, "", "", null, Ended);
        var bound = _saltHex is not null && _digestHex is not null && request is not (ReadRequest.IdentityDigest or ReadRequest.ShellCapability)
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
                var (status, digest, boot, data) = IdentityDigestParser.ParseBound(stdout, _saltHex!, Application.Workspace.UserId);
                if (status != IdentityDigestStatus.Usable || digest is null || Convert.ToHexStringLower(digest) != _digestHex)
                {
                    Volatile.Write(ref _ended, 1);
                    return new ReadOutput(ShellOutcome.ProtocolError, "", "", null, DifferentBox);
                }
                // Every read belongs to one boot of the box: the first read fixes it, any other boot ends the session.
                if (Interlocked.CompareExchange(ref _bootId, boot, null) is { } first && first != boot)
                {
                    Volatile.Write(ref _ended, 1);
                    return new ReadOutput(ShellOutcome.ProtocolError, "", "", null, Restarted);
                }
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
