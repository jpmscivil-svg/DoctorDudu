using System.Text;
using DoctorDudu.Application;
using DoctorDudu.Transport.Adb;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Device.Write;

/// <summary>Sends one guarded change to one live box over a fresh connection. Never retries, never chains commands.</summary>
public sealed class ChangeSender(ReadLog? log = null) : IChangeSender
{
    private static readonly ShellLimits Limits = new(64 * 1024, TimeSpan.FromSeconds(30));

    public async Task<SendResult> SendAsync(IDeviceSource source, string packageId, ChangeVerb verb, ExpectedPackageState expected, string expectedBuildFingerprint, CancellationToken ct)
    {
        if (source is not LiveDeviceSource live || live.Client is null || live.SaltHex is null)
            return new(SendVerdict.NotSent, "this box cannot be changed");
        if (live.DeviceDigestHex is null)
            return new(SendVerdict.NotSent, "this box has no confirmed identity");

        ShellCommand command;
        try
        {
            command = GuardedCommand.Build(live.SaltHex, live.DeviceDigestHex, expectedBuildFingerprint, verb, packageId, expected);
        }
        catch (ArgumentException ex)
        {
            return new(SendVerdict.NotSent, ex.Message);
        }

        ShellResult r;
        try
        {
            r = await live.Client.ShellAsync(live.TransportId, command, Limits, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException)
        {
            // The connection or transport selection failed. Without a selected transport the command cannot have run,
            // but a failure mid-stream could follow a send; treat it as uncertain and let the read-back decide.
            return new(SendVerdict.Uncertain, "connection problem: " + ex.Message);
        }
        log?.RecordChange(live.TransportId, packageId, GuardedCommand.VerbText(verb), r);

        var stdout = Encoding.UTF8.GetString(r.Stdout).Replace("\r", "", StringComparison.Ordinal).Trim();
        if (r.Outcome == ShellOutcome.ProtocolError && r.Error is not null && r.Error.StartsWith("Device not available", StringComparison.Ordinal))
            return new(SendVerdict.NotSent, "the box was not available");
        if (r.Outcome != ShellOutcome.Exited)
            return new(SendVerdict.Uncertain, r.Error ?? r.Outcome.ToString());
        if (r.ExitCode == 3 && stdout == GuardedCommand.RefusedMarker)
            return new(SendVerdict.RefusedByBox, "identity or firmware did not match");
        if (r.ExitCode == 4 && stdout == GuardedCommand.StateChangedMarker)
            return new(SendVerdict.StateChanged, "the app was no longer as you saw it");
        // The last line must be the completion marker with the change's own exit code; anything else is uncertain.
        var lastBreak = stdout.LastIndexOf('\n');
        var last = lastBreak < 0 ? stdout : stdout[(lastBreak + 1)..];
        var reply = lastBreak < 0 ? "" : stdout[..lastBreak].Trim();
        if (!last.StartsWith(GuardedCommand.DoneMarker + " ", StringComparison.Ordinal))
            return new(SendVerdict.Uncertain, "the box's reply was cut short");
        var exit = last[(GuardedCommand.DoneMarker.Length + 1)..];
        var want = GuardedCommand.ExpectedReply(verb, packageId);
        if (r.ExitCode == 0 && exit == "0" && reply == want && (want.Length > 0 || Encoding.UTF8.GetString(r.Stderr).Trim().Length == 0))
            return new(SendVerdict.Applied, want.Length > 0 ? "reported: " + want : "Android reported success");
        if (reply.StartsWith("Failure", StringComparison.Ordinal) || exit != "0")
            return new(SendVerdict.Uncertain, "the box said " + Short(reply.Length > 0 ? reply : Encoding.UTF8.GetString(r.Stderr).Trim()) + $" (exit {exit})");
        return new(SendVerdict.Uncertain, "unexpected reply");
    }

    private static string Short(string s) => s.Length > 120 ? s[..120] : s;

    public async Task<SendResult> FreeAppCachesAsync(IDeviceSource source, CancellationToken ct)
    {
        if (source is not LiveDeviceSource live || live.Client is null || live.SaltHex is null || live.DeviceDigestHex is null)
            return new(SendVerdict.NotSent, "this box has no confirmed identity");
        ShellResult r;
        try
        {
            r = await live.Client.ShellAsync(live.TransportId, ScreenCommand.FreeAppCaches(live.SaltHex, live.DeviceDigestHex), new ShellLimits(64 * 1024, TimeSpan.FromSeconds(120)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or AdbProtocolException)
        {
            return new(SendVerdict.Uncertain, "connection problem: " + ex.Message);
        }
        log?.RecordChange(live.TransportId, "-", "free-caches", r);
        var stdout = Encoding.UTF8.GetString(r.Stdout).Trim();
        var stderr = Encoding.UTF8.GetString(r.Stderr).Trim();
        if (r.Outcome == ShellOutcome.Exited && r.ExitCode == 3 && stdout == GuardedCommand.RefusedMarker)
            return new(SendVerdict.RefusedByBox, "identity did not match");
        if (r.Outcome == ShellOutcome.Exited && r.ExitCode == 0 && stdout.Length == 0 && stderr.Length == 0)
            return new(SendVerdict.Applied, "Android reported success");
        var said = (stderr.Length > 0 ? stderr : stdout);
        return new(SendVerdict.Uncertain, said.Length == 0 ? $"exit {r.ExitCode}" : "the box said " + (said.Length > 160 ? said[..160] : said));
    }

    public async Task<SendResult> OpenScreenAsync(IDeviceSource source, DeviceScreen screen, CancellationToken ct, string? packageId = null)
    {
        if (source is not LiveDeviceSource live || live.Client is null || live.SaltHex is null || live.DeviceDigestHex is null)
            return new(SendVerdict.NotSent, "this box has no confirmed identity");
        var command = ScreenCommand.Build(live.SaltHex, live.DeviceDigestHex, screen, 0, packageId);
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
        log?.RecordChange(live.TransportId, "-", "open-screen " + ScreenCommand.IntentAction(screen), r);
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
