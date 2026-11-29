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

    public async Task<SendResult> SendAsync(IDeviceSource source, ChangeOrder order, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (source is not LiveDeviceSource live || live.Client is null || live.SaltHex is null)
            return new(SendVerdict.NotSent, "this box cannot be changed");
        if (live.DeviceDigestHex is null)
            return new(SendVerdict.NotSent, "this box has no confirmed identity");
        if (string.IsNullOrEmpty(live.BootId))
            return new(SendVerdict.NotSent, "this box does not show its boot id, so a restart since the scan cannot be ruled out");

        ShellCommand command;
        try
        {
            command = GuardedCommand.Build(live.SaltHex, live.DeviceDigestHex, order.Build, live.BootId, order.Verb, order.PackageId, order.Nonce);
        }
        catch (ArgumentException ex)
        {
            return new(SendVerdict.NotSent, ex.Message);
        }

        // The host's decision in the middle of the session: COMMIT only for the exact approved state, still approved.
        string? declined = null;
        var committed = false;
        string Decide(byte[] soFar)
        {
            var text = Encoding.UTF8.GetString(soFar).Replace("\r", "", StringComparison.Ordinal);
            var at = text.IndexOf(GuardedCommand.StateMarker + "\n", StringComparison.Ordinal);
            if (at < 0) { declined = "the box did not show the app's state"; return "ABORT"; }
            var dump = text[(at + GuardedCommand.StateMarker.Length + 1)..];
            var now = PackageDumpParser.Parse(dump, order.PackageId, Workspace.UserId, "guarded session", DateTimeOffset.UtcNow);
            if (now.Status != Domain.ObservationStatus.Observed || now.Package is null) { declined = "state:" + (now.Problem ?? "unreadable"); return "ABORT"; }
            if (!Workspace.SameState(now.Package, order.Expected)) { declined = "state:the app is not in the approved state"; return "ABORT"; }
            if (!order.StillApproved()) { declined = "the approval expired or the box's session ended"; return "ABORT"; }
            committed = true;
            return "COMMIT " + order.Nonce;
        }

        ShellResult r;
        try
        {
            r = await live.Client.ShellWithReplyAsync(live.TransportId, command, GuardLimits, GuardedCommand.ReadyMarker, Decide, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException)
        {
            // Before COMMIT nothing can change; after it the result is not known.
            return committed ? new(SendVerdict.Uncertain, "connection problem after COMMIT") : new(SendVerdict.NotSent, "connection problem before anything was committed");
        }
        log?.RecordChange(live.TransportId, GuardedCommand.VerbText(order.Verb), r, committed);

        var stdout = Encoding.UTF8.GetString(r.Stdout).Replace("\r", "", StringComparison.Ordinal);
        if (r.Outcome == ShellOutcome.ProtocolError && r.Error is not null && r.Error.StartsWith("Device not available", StringComparison.Ordinal))
            return new(SendVerdict.NotSent, "the box was not available");
        if (!committed)
        {
            if (stdout.Trim() == GuardedCommand.RefusedMarker) return new(SendVerdict.RefusedByBox, "identity, firmware or boot did not match");
            if (declined is not null && declined.StartsWith("state:", StringComparison.Ordinal)) return new(SendVerdict.StateChanged, declined[6..]);
            // ABORT sent, or the session ended before the decision: the box's read sees ABORT or end-of-file and changes nothing.
            return new(SendVerdict.NotSent, declined ?? (r.Error ?? "the session ended before Doctor Dudu could decide"));
        }

        // Committed: the result is in the rest of the stream.
        var post = Line(stdout, GuardedCommand.DoneMarker + " ");
        if (post is null) return new(SendVerdict.Uncertain, "the box's reply was cut short after COMMIT");
        var ready = stdout.IndexOf(GuardedCommand.ReadyMarker + "\n", StringComparison.Ordinal);
        var postAt = stdout.IndexOf("\n" + GuardedCommand.DoneMarker + " ", StringComparison.Ordinal);
        var replyStart = ready + GuardedCommand.ReadyMarker.Length + 1;
        var reply = ready >= 0 && postAt >= replyStart ? stdout[replyStart..postAt].Trim() : "";
        var exit = post.Value.Value;
        AfterState? after = null;
        var afterAt = stdout.IndexOf("\n" + GuardedCommand.AfterMarker + "\n", StringComparison.Ordinal);
        var listedAt = stdout.IndexOf("\n" + GuardedCommand.ListedMarker + "\n", StringComparison.Ordinal);
        if (afterAt >= 0 && listedAt > afterAt)
        {
            var dump = stdout[(afterAt + GuardedCommand.AfterMarker.Length + 2)..(listedAt + 1)];
            var parsed = PackageDumpParser.Parse(dump, order.PackageId, Workspace.UserId, "guarded session", DateTimeOffset.UtcNow);
            var count = stdout[(listedAt + GuardedCommand.ListedMarker.Length + 2)..].Trim();
            bool? listed = count == "0" ? false : count == "1" ? true : null;
            if (parsed.Status == Domain.ObservationStatus.Observed) after = new AfterState(parsed.Package, listed);
            else if (parsed.NoBlock && listed == false) after = new AfterState(null, false); // gone: no block AND not listed (DD-087)
        }
        var want = GuardedCommand.ExpectedReply(order.Verb, order.PackageId);
        if (exit == "0" && reply == want && (want.Length > 0 || Encoding.UTF8.GetString(r.Stderr).Trim().Length == 0))
            return new(SendVerdict.Applied, want.Length > 0 ? "reported: " + want : "Android reported success") { After = after };
        return new(SendVerdict.Uncertain, "the box said " + Short(reply.Length > 0 ? reply : Encoding.UTF8.GetString(r.Stderr).Trim()) + $" (exit {exit})") { After = after };
    }

    private static (string Value, int At)? Line(string text, string prefix)
    {
        var at = text.IndexOf("\n" + prefix, StringComparison.Ordinal);
        if (at < 0) return null;
        var start = at + 1 + prefix.Length;
        var end = text.IndexOf('\n', start);
        return (end < 0 ? text[start..] : text[start..end], at);
    }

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
