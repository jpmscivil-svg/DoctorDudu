using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;
using DoctorDudu.Transport.Adb;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Device.Write;

/// <summary>Sends one guarded change to one live box over a fresh connection. Never retries, never chains commands.</summary>
public sealed class ChangeSender(ReadLog? log = null) : IChangeSender
{
    private static readonly ShellLimits Limits = new(64 * 1024, TimeSpan.FromSeconds(30));

    /// <summary>Large dumps (Google Play services runs to megabytes) appear twice in a change session.</summary>
    private static readonly ShellLimits GuardLimits = new(16 * 1024 * 1024, TimeSpan.FromSeconds(60));

    public async Task<SendResult> SendAsync(IDeviceSource source, ChangeOrder order, CancellationToken ct) =>
        await SendCoreAsync(source, order, ct).ConfigureAwait(false);

    /// <summary>Lab only (G4c): runs between the box's challenge and the host's decision, e.g. to change the fixture app meanwhile.</summary>
    internal Func<Task>? WhileChallenged { get; init; }
    /// <summary>Lab only: send the reply without its newline (a partial line).</summary>
    internal bool PartialReply { get; init; }
    /// <summary>Lab only: called right after the reply was written.</summary>
    internal Action? Answered { get; init; }

    private async Task<SendResult> SendCoreAsync(IDeviceSource source, ChangeOrder order, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (source is not LiveDeviceSource live || live.Client is null || live.SaltHex is null)
            return new(SendVerdict.NotSent, "this box cannot be changed");
        if (live.DeviceDigestHex is null)
            return new(SendVerdict.NotSent, "this box has no confirmed identity");
        if (!live.SessionValid)
            return new(SendVerdict.NotSent, "the connection to this box was interrupted; use Find boxes first");
        if (string.IsNullOrEmpty(live.BootId))
            return new(SendVerdict.NotSent, "this box does not show its boot id, so a restart since the scan cannot be ruled out");
        if (!GuardedCommand.Supports(order.Verb))
            return new(SendVerdict.NotSent, "this kind of change is not available until it has its own lab qualification");
        if (order.Expected.VersionCode is null)
            return new(SendVerdict.NotSent, "the app's version was not read");

        var tag = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        ShellCommand command;
        try
        {
            command = GuardedCommand.Build(live.SaltHex, live.DeviceDigestHex, order.Build, live.BootId, order.Verb, order.PackageId, order.Nonce, tag);
        }
        catch (ArgumentException ex)
        {
            return new(SendVerdict.NotSent, ex.Message);
        }

        // The host's decision in the middle of the session: COMMIT only for the exact approved state, no protected role,
        // nothing on stderr, and a confirmation that is still valid at this moment (DD-103/105).
        string? declined = null;
        var committed = false;
        var forward = order.Verb == ChangeVerb.SwitchOff;
        string Decide(byte[] soFar, byte[] errSoFar)
        {
            if (WhileChallenged is { } pause) pause().GetAwaiter().GetResult();
            var c = GuardedTranscript.ReadChallenge(Encoding.UTF8.GetString(soFar), tag, order.PackageId, DateTimeOffset.UtcNow);
            if (c.Problem is not null) { declined = c.Problem; return "ABORT"; }
            if (errSoFar.Length > 0) { declined = "the box printed an error before the change"; return "ABORT"; }
            if (!Workspace.SameState(c.State!, order.Expected)) { declined = "state:the app is not in the approved state"; return "ABORT"; }
            if (forward && c.Roles!.Contains(order.PackageId)) { declined = "state:the app is now the box's keyboard, accessibility service or Home app"; return "ABORT"; }
            if (order.StillApproved() is { } why) { declined = why; return "ABORT"; }
            committed = true;
            return "COMMIT " + order.Nonce;
        }

        ShellResult r;
        try
        {
            r = await live.Client.ShellWithReplyAsync(live.TransportId, command, GuardLimits, GuardedCommand.Frame("READY", tag), Decide, ct, !PartialReply, Answered).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException)
        {
            // Before COMMIT nothing can change; after it the result is not known, and the session is treated as disturbed.
            if (!committed) return new(SendVerdict.NotSent, "connection problem before anything was committed");
            EndSession(live);
            return new(SendVerdict.Uncertain, "connection problem after COMMIT");
        }
        log?.RecordChange(live.TransportId, GuardedCommand.VerbText(order.Verb), r, committed);

        var stdout = Encoding.UTF8.GetString(r.Stdout);
        var stderr = Encoding.UTF8.GetString(r.Stderr).Trim();
        if (r.Outcome == ShellOutcome.ProtocolError && r.Error is not null && r.Error.StartsWith("Device not available", StringComparison.Ordinal))
            return new(SendVerdict.NotSent, "the box was not available");
        if (!committed)
        {
            if (r.Outcome == ShellOutcome.Exited && r.ExitCode == 3 && GuardedTranscript.Lines(stdout).Where(l => l.Length > 0).SequenceEqual([GuardedCommand.RefusedMarker + "_" + tag]))
            {
                // A different box, firmware or boot behind this connection: the session is over for good (DD-118).
                EndSession(live);
                return new(SendVerdict.RefusedByBox, "identity, firmware or boot did not match");
            }
            if (declined is not null && declined.StartsWith("state:", StringComparison.Ordinal)) return new(SendVerdict.StateChanged, declined[6..]);
            // ABORT sent, or the session ended before the decision: the box sees ABORT or end of input and changes nothing.
            return new(SendVerdict.NotSent, declined ?? (r.Error ?? "the session ended before Doctor Dudu could decide"));
        }

        // Committed: the box says what happened in the rest of the stream. Every "nothing changed" ending must be exact,
        // with a clean exit and nothing on stderr; anything else is UNKNOWN (DD-116).
        var done = GuardedTranscript.ReadCompletion(stdout, tag, order.PackageId, DateTimeOffset.UtcNow);
        var exited = r.Outcome == ShellOutcome.Exited;
        var clean = exited && stderr.Length == 0;
        switch (done.Ending)
        {
            case GuardedTranscript.Ending.Stale when clean && r.ExitCode == 6:
                return new(SendVerdict.StateChanged, "the app or the box's protected settings changed after the box showed them, so the box itself did not change anything");
            case GuardedTranscript.Ending.Reguard when clean && r.ExitCode == 7:
                // Identity, firmware or boot changed between the box showing its state and COMMIT: nothing changed, and this session is over (DD-118).
                EndSession(live);
                return new(SendVerdict.RefusedByBox, "the box's identity, firmware or boot changed during the change, so it changed nothing");
            case GuardedTranscript.Ending.Aborted when clean && r.ExitCode == 5:
                return new(SendVerdict.NotSent, "the box stopped waiting before Doctor Dudu's answer arrived, so it changed nothing");
            case GuardedTranscript.Ending.Completed:
                break;
            default:
                // The reason is not known: treat the connection as disturbed until the owner finds the box again (DD-118).
                EndSession(live);
                return new(SendVerdict.Uncertain, done.Problem ?? (r.Error ?? "the box's reply was incomplete after COMMIT"));
        }

        AfterState? after = done.After is { Status: Domain.ObservationStatus.Observed, Package: { } pk }
            ? new AfterState(pk, done.ListExit == 0 && done.ListTotal > 0 ? done.ListMatches switch { 1 => true, 0 => false, _ => null } : null)
            : null;
        var want = GuardedCommand.ExpectedReply(order.Verb, order.PackageId);
        var target = GuardedCommand.TargetOf(order.Verb);
        // The read-back is the evidence: the shell exited 0, the dump and the listing both read cleanly.
        var readBack = exited && r.ExitCode == 0 && done.AfterExit == 0 && done.ListExit == 0 && done.ListTotal > 0;
        var complete = readBack && clean;
        var p = after?.Package;
        var sameApp = p is not null && p.VersionCode is not null && p.VersionCode == order.Expected.VersionCode && p.IsSystem == order.Expected.IsSystem
                      && p.Install is not null && p.Install == order.Expected.Install;
        if (complete && done.PostExit == 0 && done.Reply == want && sameApp && p!.Installed && p.EnabledState == target && after!.Listed == true)
            return new(SendVerdict.Applied, "reported: " + want + "; read back in the same session") { After = after };
        // Android refused, and the same session reads the app back exactly as approved and listed exactly once: certainly unchanged.
        // Android prints its refusal on stderr, so stderr is allowed here: the decision rests on the same-session read-back.
        if (readBack && done.PostExit is not null and not 0 && sameApp && after!.Listed == true && Workspace.SameState(p!, order.Expected))
            return new(SendVerdict.Declined, "Android refused: " + Short(done.Reply.Length > 0 ? done.Reply : stderr)) { After = after };
        EndSession(live);
        return new(SendVerdict.Uncertain, "the box said " + Short(done.Reply.Length > 0 ? done.Reply : stderr) + $" (exit {done.PostExit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}), and the read-back did not prove the requested state") { After = after };
    }

    private static void EndSession(LiveDeviceSource live) => (live.Reader as LiveReadExecutor)?.End();

    private static string Short(string s) => s.Length > 120 ? s[..120] : s;

    public async Task<SendResult> FreeAppCachesAsync(IDeviceSource source, string buildFingerprint, CancellationToken ct)
    {
        if (source is not LiveDeviceSource live || live.Client is null || live.SaltHex is null || live.DeviceDigestHex is null)
            return new(SendVerdict.NotSent, "this box has no confirmed identity");
        if (string.IsNullOrEmpty(live.BootId)) return new(SendVerdict.NotSent, "this box does not show its boot id");
        ShellResult r;
        try
        {
            r = await live.Client.ShellAsync(live.TransportId, ScreenCommand.FreeAppCaches(live.SaltHex, live.DeviceDigestHex, buildFingerprint, live.BootId), new ShellLimits(64 * 1024, TimeSpan.FromSeconds(120)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException)
        {
            return new(SendVerdict.Uncertain, "connection problem: " + ex.Message);
        }
        log?.RecordChange(live.TransportId, "free-caches", r, true);
        var stdout = Encoding.UTF8.GetString(r.Stdout).Trim();
        var stderr = Encoding.UTF8.GetString(r.Stderr).Trim();
        if (r.Outcome == ShellOutcome.Exited && r.ExitCode == 3 && stdout == GuardedCommand.RefusedMarker)
            return new(SendVerdict.RefusedByBox, "identity did not match");
        if (r.Outcome == ShellOutcome.Exited && r.ExitCode == 0 && stdout.Length == 0 && stderr.Length == 0)
            return new(SendVerdict.Applied, "Android reported success");
        var said = (stderr.Length > 0 ? stderr : stdout);
        return new(SendVerdict.Uncertain, said.Length == 0 ? $"exit {r.ExitCode}" : "the box said " + (said.Length > 160 ? said[..160] : said));
    }

    public async Task<SendResult> OpenScreenAsync(IDeviceSource source, DeviceScreen screen, string buildFingerprint, CancellationToken ct, string? packageId = null)
    {
        if (source is not LiveDeviceSource live || live.Client is null || live.SaltHex is null || live.DeviceDigestHex is null)
            return new(SendVerdict.NotSent, "this box has no confirmed identity");
        if (string.IsNullOrEmpty(live.BootId)) return new(SendVerdict.NotSent, "this box does not show its boot id");
        ShellCommand command;
        try { command = ScreenCommand.Build(live.SaltHex, live.DeviceDigestHex, buildFingerprint, live.BootId, screen, 0, packageId); }
        catch (ArgumentException ex) { return new(SendVerdict.NotSent, ex.Message); }
        ShellResult r;
        try
        {
            r = await live.Client.ShellAsync(live.TransportId, command, Limits, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException)
        {
            // The command may have reached the box before the connection broke (DD-071).
            return new(SendVerdict.Uncertain, "connection problem: " + ex.Message);
        }
        log?.RecordChange(live.TransportId, "open-screen", r, true);
        var stdout = Encoding.UTF8.GetString(r.Stdout).Replace("\r", "", StringComparison.Ordinal).Trim();
        var stderr = Encoding.UTF8.GetString(r.Stderr);
        if (r.Outcome == ShellOutcome.Exited && r.ExitCode == 3 && stdout == GuardedCommand.RefusedMarker)
            return new(SendVerdict.RefusedByBox, "identity did not match");
        if (r.Outcome != ShellOutcome.Exited) return new(SendVerdict.Uncertain, r.Error ?? r.Outcome.ToString());
        if (ScreenCommand.Opened(r.ExitCode, stdout, stderr)) return new(SendVerdict.Applied, "Android accepted the request");
        return stderr.Contains("unable to resolve Intent", StringComparison.Ordinal)
            ? new(SendVerdict.NotSent, Workspace.ScreenUnsupported)
            : new(SendVerdict.Uncertain, "unexpected reply");
    }
}
