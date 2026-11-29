using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Application;
using DoctorDudu.Device.Write;
using DoctorDudu.Domain;
using DoctorDudu.Simulation;
using DoctorDudu.Storage;
using DoctorDudu.Tests.Fakes;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Tests;

/// <summary>
/// G4c lab L4: a real Doctor Dudu process is killed (Environment.FailFast: no finally, no dispose, no flush) at four
/// points of a switch-off, and a SQLite write failure (the file size limit) is forced at the durable intent. The
/// "box" is the real-shell stub on disk, so it outlives the killed process. A second process opens the same record
/// and must never claim more than it can prove. Linux with mksh (the CI Linux job).
/// </summary>
public static class CrashTests
{
    private const string Pkg = "com.demo.oem.analytics";
    private static readonly byte[] Secret = SHA512.HashData("l4-crash"u8);

    public enum Point { BeforeIntent, AfterIntent, DuringChallenge, AfterCommit, AfterApplied }

    private static void RequireShell()
    {
        if (!OperatingSystem.IsLinux() || RealShell.Mksh is null) throw new SkipException("needs Linux with mksh installed (the CI Linux job installs it)");
    }

    private static SimulatedDevice BoxFor(RealShell shell)
    {
        var d = DemoFleet.CreateBoxA() with { BootId = RealShell.HostBootId };
        return d with { Packages = d.Packages.Select(p => shell.TryApp(p.PackageId) is var (en, v) ? p with { State = (EnabledState)en, VersionCode = v } : p).ToList() };
    }

    private static async Task<(FakeAdbServer Server, Workspace Ws, DeviceView View)> OpenAsync(RealShell shell, string db, TimeProvider clock, IChangeSender sender)
    {
        var server = new FakeAdbServer { Shell = shell };
        server.Attach(BoxFor(shell), "127.0.0.1:5555");
        var client = new AdbHostClient(_ => ValueTask.FromResult(server.Connect()));
        var found = await new LiveDiscovery(client, InstallationSecret.ForTests(Secret), new MemoryEnrolment(addEverything: true)).DiscoverAsync(CancellationToken.None);
        var ws = new Workspace(found.Sources, db, clock, null, sender);
        ws.Permissions.Set(found.Sources[0].DeviceId, true);
        var view = await ws.ScanAsync(found.Sources[0].DeviceId, CancellationToken.None);
        var v = view.Apps.Single(a => a.PackageId == Pkg).State!.VersionCode!.Value;
        ws.Permissions.Qualify(new Qualification(view.Device.DeviceId, view.Device.Firmware.BuildFingerprint, QualifiedFeatures.SwitchOffOn, Pkg, v, "lab-l4"));
        return (server, ws, ws.Refresh(view));
    }

    private sealed class DieBeforeSend(IChangeSender inner) : IChangeSender
    {
        public Task<SendResult> SendAsync(IDeviceSource source, ChangeOrder order, CancellationToken ct)
        {
            Die("after-intent");
            return inner.SendAsync(source, order, ct);
        }
    }

    private static void Die(string where)
    {
        Console.Out.Flush();
        Environment.FailFast("L4 crash point: " + where);
    }

    /// <summary>Helper mode: run one switch-off and die at the given point. Never returns normally for a crash point.</summary>
    public static async Task<int> CrashChild(string point, string shellRoot, string db)
    {
        var at = Enum.Parse<Point>(point);
        var shell = RealShell.Reopen(shellRoot);
        var sender = at switch
        {
            Point.DuringChallenge => new ChangeSender { WhileChallenged = () => { Die("during-challenge"); return Task.CompletedTask; } },
            Point.AfterCommit => new ChangeSender { Answered = () => Die("after-commit") },
            _ => new ChangeSender(),
        };
        var (server, ws, view) = await OpenAsync(shell, db, TimeProvider.System, at == Point.AfterIntent ? new DieBeforeSend(sender) : sender);
        if (at == Point.AfterApplied) server.AfterGuardedChange = _ => Die("after-applied");
        // During the fresh reads Doctor Dudu makes after the owner's Yes and before the durable intent.
        if (at == Point.BeforeIntent) server.BeforeRead = _ => Die("before-intent");
        var (approval, why) = ws.RequestApproval(view, Pkg, DeviceAction.Disable);
        if (approval is null || !ws.Confirm(approval)) { Console.WriteLine("NOT-OFFERED " + why); return 2; }
        Console.WriteLine("APPLYING");
        var r = await ws.ApplyChangeAsync(view, approval, CancellationToken.None);
        Console.WriteLine("SURVIVED " + r.Kind);
        return 3;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int setrlimit(int resource, ref RLimit limit);

    [DllImport("libc")]
    private static extern IntPtr signal(int signum, IntPtr handler);

    [StructLayout(LayoutKind.Sequential)]
    private struct RLimit { public ulong Cur; public ulong Max; }

    /// <summary>Helper mode: everything ready, then no file may grow past 4 KiB (SQLite sees a full disk), then switch off.</summary>
    public static async Task<int> DiskFullChild(string where, string shellRoot, string db)
    {
        var shell = RealShell.Reopen(shellRoot);
        var (server, ws, view) = await OpenAsync(shell, db, TimeProvider.System, new ChangeSender());
        var (approval, why) = ws.RequestApproval(view, Pkg, DeviceAction.Disable);
        if (approval is null || !ws.Confirm(approval)) { Console.WriteLine("NOT-OFFERED " + why); return 2; }
        signal(25 /* SIGXFSZ */, 1 /* SIG_IGN */);
        void Fill()
        {
            var limit = new RLimit { Cur = 4096, Max = ulong.MaxValue };
            if (setrlimit(1 /* RLIMIT_FSIZE */, ref limit) != 0) throw new InvalidOperationException("NO-RLIMIT " + Marshal.GetLastPInvokeError());
        }
        // "intent": the disk is full before the durable intent; "outcome": it fills after the box changed, before the outcome is written.
        if (where == "intent") Fill(); else server.AfterGuardedChange = _ => Fill();
        string outcome;
        try
        {
            var r = await ws.ApplyChangeAsync(view, approval, CancellationToken.None);
            outcome = "RESULT " + r.Kind;
        }
        catch (Exception ex)
        {
            outcome = "THREW " + ex.GetType().Name;
        }
        Console.WriteLine($"{outcome} SENT {server.ChangeCommands.Count} STATE {shell.App(Pkg).Enabled}");
        return 0;
    }

    private static (int Exit, string Out) RunChild(params string[] args)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(typeof(Runner).Assembly.Location);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(20_000)) { p.Kill(true); throw new TimeoutException("child did not finish"); }
        return (p.ExitCode, o.Result + e.Result);
    }

    [Test("L4")]
    public static async Task A_killed_process_never_leaves_a_claim_it_cannot_prove()
    {
        RequireShell();
        foreach (var point in Enum.GetValues<Point>())
        {
            using var dir = new TempDir();
            var db = dir.File("record.db");
            var shell = new RealShell(DemoFleet.CreateBoxA() with { BootId = RealShell.HostBootId });
            try
            {
                var before = shell.App(Pkg).Enabled;
                var (exit, output) = RunChild("--l4-crash", point.ToString(), shell.Root, db);
                Check.True(output.Contains("APPLYING", StringComparison.Ordinal) && !output.Contains("SURVIVED", StringComparison.Ordinal), $"{point}: the process died mid-change (exit {exit}): {output}");
                if (point == Point.BeforeIntent)
                {
                    // Nothing durable and nothing sent: the new process sees no change at all, and the app is offered again.
                    Check.Equal(before, shell.App(Pkg).Enabled, "box unchanged");
                    var (_, ws0, view0) = await OpenAsync(shell, db, new ManualClock(DateTimeOffset.UtcNow), new ChangeSender());
                    using (ws0)
                    {
                        Check.False(ws0.Timeline(view0.Device.DeviceId).Any(e => e.Kind is RecordEventKind.ChangeRequested or RecordEventKind.ChangeDone), "no intent, nothing claimed");
                        Check.True(view0.Apps.Single(a => a.PackageId == Pkg).Actions.Single(a => a.Action == DeviceAction.Disable).Available, "nothing left pending");
                    }
                    Console.WriteLine($"  L4 {point}: child exit {exit}; box {before}->{shell.App(Pkg).Enabled}; reopened: no intent, nothing pending");
                    continue;
                }
                await Task.Delay(1500); // an orphaned box shell may still be finishing what it was told
                var boxNow = shell.App(Pkg).Enabled;
                switch (point)
                {
                    case Point.AfterIntent or Point.DuringChallenge:
                        Check.Equal(before, boxNow, $"{point}: no COMMIT was written, so the box changed nothing");
                        break;
                    case Point.AfterApplied:
                        Check.Equal(3, boxNow, $"{point}: the box had switched it off");
                        break;
                }

                // A new Doctor Dudu opens the same record (WAL recovery after the kill) on a new session.
                var clock = new ManualClock(DateTimeOffset.UtcNow);
                var (_, ws, view) = await OpenAsync(shell, db, clock, new ChangeSender());
                using (ws)
                {
                    var timeline = ws.Timeline(view.Device.DeviceId);
                    Check.True(timeline.Any(e => e.Kind == RecordEventKind.ChangeRequested), $"{point}: the durable intent survived the kill");
                    Check.False(timeline.Any(e => e.Kind == RecordEventKind.ChangeDone), $"{point}: never recorded as done");
                    var offer = view.Apps.Single(a => a.PackageId == Pkg).Actions.Single(a => a.Action == (boxNow == 3 ? DeviceAction.Restore : DeviceAction.Disable));
                    Check.False(offer.Available, $"{point}: the unfinished change blocks the app: {offer.Reason}");
                    Check.Contains("UNKNOWN", offer.Reason, point.ToString());

                    // Two minutes on, a complete scan observes the box and settles the record by what it shows, nothing more.
                    clock.Now += TimeSpan.FromMinutes(3);
                    view = await ws.ScanAsync(view.Device.DeviceId, CancellationToken.None);
                    timeline = ws.Timeline(view.Device.DeviceId);
                    var observed = timeline.FirstOrDefault(e => e.Kind == RecordEventKind.ChangeObserved);
                    Check.True(observed is not null, $"{point}: settled by observation");
                    Check.False(timeline.Any(e => e.Kind == RecordEventKind.ChangeDone), $"{point}: still never 'done'");
                    Check.Equal(boxNow, (int)view.Apps.Single(a => a.PackageId == Pkg).State!.EnabledState, $"{point}: the record shows what the box shows");
                    Console.WriteLine($"  L4 {point}: child exit {exit}; box {before}->{boxNow}; reopened: blocked ({offer.Reason[..Math.Min(40, offer.Reason.Length)]}...); later: {observed!.Summary}");
                }
            }
            finally
            {
                shell.Dispose();
            }
        }
    }

    [Test("L4")]
    public static async Task A_failed_write_of_the_intent_sends_nothing_and_of_the_outcome_leaves_UNKNOWN()
    {
        RequireShell();
        foreach (var where in new[] { "intent", "outcome" })
        {
            using var dir = new TempDir();
            var db = dir.File("record.db");
            var shell = new RealShell(DemoFleet.CreateBoxA() with { BootId = RealShell.HostBootId });
            try
            {
                var (exit, output) = RunChild("--l4-diskfull", where, shell.Root, db);
                Check.Equal(0, exit, output);
                Check.Contains("THREW", output);
                Console.WriteLine($"  L4 disk full at {where}: " + output.Trim());
                if (where == "intent")
                {
                    Check.Contains("SENT 0 ", output);
                    Check.Equal(0, shell.App(Pkg).Enabled, "the box is unchanged");
                    continue;
                }
                Check.Contains("SENT 1 ", output);
                Check.Equal(3, shell.App(Pkg).Enabled, "the box did change");
                // The outcome was never written: the reopened record has the durable intent and treats it as UNKNOWN.
                var clock = new ManualClock(DateTimeOffset.UtcNow);
                var (_, ws, view) = await OpenAsync(shell, db, clock, new ChangeSender());
                using (ws)
                {
                    Check.False(ws.Timeline(view.Device.DeviceId).Any(e => e.Kind == RecordEventKind.ChangeDone), "not done");
                    Check.Contains("UNKNOWN", view.Apps.Single(a => a.PackageId == Pkg).Actions.Single(a => a.Action == DeviceAction.Restore).Reason);
                    clock.Now += TimeSpan.FromMinutes(3);
                    view = await ws.ScanAsync(view.Device.DeviceId, CancellationToken.None);
                    Check.True(ws.Timeline(view.Device.DeviceId).Any(e => e.Kind == RecordEventKind.ChangeObserved), "settled by observation only");
                }
            }
            finally
            {
                shell.Dispose();
            }
        }
    }
}
