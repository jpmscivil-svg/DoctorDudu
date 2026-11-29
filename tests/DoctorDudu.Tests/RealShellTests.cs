using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Application;
using DoctorDudu.Device.Write;
using DoctorDudu.Domain;
using DoctorDudu.Simulation;
using DoctorDudu.Tests.Fakes;
using DoctorDudu.Transport.Adb;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Tests;

/// <summary>
/// G4c lab L2/L3 in a real shell: the exact guarded template run by mksh (Android's shell), with stub Android tools.
/// These prove the shell-side behaviour (bounded read, complete line, re-check after COMMIT, exit codes) that the
/// C# fake can only emulate. They do not prove Android's own tools or adbd; the emulator job does that.
/// </summary>
public static class RealShellTests
{
    private const string Pkg = "com.demo.oem.analytics";
    private static string Hex(string seed) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)));

    private static SimulatedDevice Box() => DemoFleet.CreateBoxA() with { BootId = RealShell.HostBootId };

    private static void RequireShell()
    {
        if (!OperatingSystem.IsLinux() || RealShell.Mksh is null) throw new SkipException("needs Linux with mksh installed (the CI Linux job installs it)");
    }

    /// <summary>The template for the synthetic box, built exactly as the sender builds it.</summary>
    private static (string Text, string Nonce, string Tag) Template(SimulatedDevice d, ChangeVerb verb = ChangeVerb.SwitchOff, string? boot = null)
    {
        var salt = Hex("salt");
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ShellCommand.IdentityPreimage(salt, 0, SyntheticOutput.SyntheticAndroidId(d)))));
        var nonce = Hex("nonce")[..32];
        var tag = Hex("tag")[..16];
        return (GuardedCommand.Build(salt, digest, d.Fingerprint, boot ?? d.BootId!, verb, Pkg, nonce, tag).Text, nonce, tag);
    }

    /// <summary>Runs the template: waits for the ready line, runs <paramref name="atReady"/>, then sends <paramref name="reply"/> (null: close stdin).</summary>
    private static (string Stdout, int Exit) Session(RealShell shell, string text, string tag, Action? atReady, string? reply)
    {
        using var p = Process.Start(shell.StartInfo(text))!;
        var seen = new StringBuilder();
        var ready = "DD_READY_" + tag;
        string? line;
        while ((line = p.StandardOutput.ReadLine()) is not null)
        {
            seen.Append(line).Append('\n');
            if (line == ready || line.StartsWith("DD_GUARD_MISMATCH_", StringComparison.Ordinal)) break;
        }
        atReady?.Invoke();
        try
        {
            if (reply is not null) { p.StandardInput.Write(reply); p.StandardInput.Flush(); }
            p.StandardInput.Close();
        }
        catch (IOException) { }
        seen.Append(p.StandardOutput.ReadToEnd());
        if (!p.WaitForExit(60_000)) { p.Kill(true); throw new TimeoutException(); }
        return (seen.ToString(), p.ExitCode);
    }

    [Test("L2-shell")]
    public static void The_template_runs_in_mksh_and_changes_exactly_one_app_after_COMMIT()
    {
        RequireShell();
        var d = Box();
        using var shell = new RealShell(d);
        var (text, nonce, tag) = Template(d);
        var (o, x) = Session(shell, text, tag, null, "COMMIT " + nonce + "\n");
        Check.Equal(0, x, o);
        var c = GuardedTranscript.ReadCompletion(o, tag, Pkg, DateTimeOffset.UtcNow);
        Check.Equal(GuardedTranscript.Ending.Completed, c.Ending, c.Problem ?? o);
        Check.Equal(0, c.PostExit);
        Check.Equal(0, c.AfterExit);
        Check.Equal(0, c.ListExit);
        Check.Equal(1, c.ListMatches);
        Check.Equal("Package " + Pkg + " new state: disabled-user", c.Reply);
        Check.Equal(3, shell.App(Pkg).Enabled, "switched off");
        Check.Equal(EnabledState.DisabledUser, c.After!.Package!.EnabledState, "read back in the same session");
        var challenge = GuardedTranscript.ReadChallenge(o[..(o.IndexOf("DD_READY_" + tag + "\n", StringComparison.Ordinal) + ("DD_READY_" + tag + "\n").Length)], tag, Pkg, DateTimeOffset.UtcNow);
        Check.Equal(null, challenge.Problem, "the host can parse what the real shell printed before waiting");
        Check.Equal(EnabledState.Default, challenge.State!.EnabledState);
    }

    [Test("L2-shell")]
    public static void End_of_input_a_partial_line_or_a_wrong_line_changes_nothing()
    {
        RequireShell();
        var d = Box();
        foreach (var (what, reply) in new (string, string?)[]
        {
            ("end of input", null),
            ("partial line", "COMMIT " + Template(d).Nonce),
            ("wrong nonce", "COMMIT " + new string('0', 32) + "\n"),
            ("abort", "ABORT\n"),
            ("COMMIT with trailing text", "COMMIT " + Template(d).Nonce + " now\n"),
        })
        {
            using var shell = new RealShell(d);
            var (text, _, tag) = Template(d);
            var (o, x) = Session(shell, text, tag, null, reply);
            Check.Equal(5, x, what + ": " + o);
            Check.Equal(GuardedTranscript.Ending.Aborted, GuardedTranscript.ReadCompletion(o, tag, Pkg, DateTimeOffset.UtcNow).Ending, what);
            Check.Equal(0, shell.App(Pkg).Enabled, what + ": unchanged");
        }
    }

    [Test("L2-shell")]
    public static void The_box_stops_waiting_on_its_own_when_no_answer_comes()
    {
        RequireShell();
        var d = Box();
        using var shell = new RealShell(d);
        var (text, nonce, tag) = Template(d);
        // The same template with a 1-second wait, so the test does not take 30 seconds (only the number differs).
        var quick = text.Replace("read -r -t 30 c", "read -r -t 1 c", StringComparison.Ordinal);
        Check.False(GuardedCommand.Matches(quick), "the shortened copy is not a valid template (the real one waits 30 s)");
        var watch = Stopwatch.StartNew();
        var (o, x, _) = (shell.Run(quick, "COMMIT " + nonce + "\n", TimeSpan.FromSeconds(2)) is var r ? (r.Stdout, r.Exit, r.Stderr) : default);
        Check.Equal(5, x, o);
        Check.True(watch.Elapsed < TimeSpan.FromSeconds(20), "gave up by itself");
        Check.Contains("DD_ABORTED_" + tag, o);
        Check.Equal(0, shell.App(Pkg).Enabled, "a COMMIT after the deadline changes nothing");
    }

    [Test("L3-shell")]
    public static void A_change_after_the_challenge_is_refused_by_the_shell_after_COMMIT()
    {
        RequireShell();
        foreach (var (what, mutate) in new (string, Action<RealShell>)[]
        {
            ("enabled 0 -> 1", s => s.Edit(Pkg, t => t.Replace(" enabled=0", " enabled=1", StringComparison.Ordinal))),
            ("version update", s => s.Edit(Pkg, t => System.Text.RegularExpressions.Regex.Replace(t, @"versionCode=(\d+)", "versionCode=999"))),
            ("reinstall (new install time)", s => s.Edit(Pkg, t => t.Replace("    pkgFlags=", "    lastUpdateTime=2026-11-29 18:00:00\n    pkgFlags=", StringComparison.Ordinal))),
            ("new keyboard", s => s.SetIme(Pkg + "/.Ime")),
            ("an app installed meanwhile (DD-115)", s => File.AppendAllText(Path.Combine(s.State, "list"), "package:com.demo.newly.installed\n")),
        })
        {
            var d = Box();
            using var shell = new RealShell(d);
            var (text, nonce, tag) = Template(d);
            var (o, x) = Session(shell, text, tag, () => mutate(shell), "COMMIT " + nonce + "\n");
            Check.Equal(6, x, what + ": " + o);
            Check.Equal(GuardedTranscript.Ending.Stale, GuardedTranscript.ReadCompletion(o, tag, Pkg, DateTimeOffset.UtcNow).Ending, what);
            Check.True(shell.App(Pkg).Enabled != 3, what + ": not switched off");
        }
    }

    /// <summary>The transcript the host has when it decides: everything up to and including the ready line.</summary>
    private static string UpToReady(string o, string tag)
    {
        var i = o.IndexOf("DD_READY_" + tag + "\n", StringComparison.Ordinal);
        return i < 0 ? o : o[..(i + ("DD_READY_" + tag + "\n").Length)];
    }

    [Test("DD-113")]
    public static void The_state_shown_and_its_key_come_from_one_capture()
    {
        RequireShell();
        foreach (var (from, to) in new[] { (1, 0), (0, 3), (3, 0), (1, 3) })
        {
            var d = Box();
            using var shell = new RealShell(d);
            shell.Edit(Pkg, t => System.Text.RegularExpressions.Regex.Replace(t, @" enabled=\d", " enabled=" + from));
            // Right after the first capture the app changes: under v2 the state shown and the key could disagree.
            shell.AfterEachDump($"[ ! -f \"$DD_STATE/flipped\" ] && {{ touch \"$DD_STATE/flipped\"; sed -i 's/ enabled=[0-9]/ enabled={to}/' \"$DD_STATE/pkgs/$2\"; }}");
            var (text, nonce, tag) = Template(d);
            var dumpsAtReady = -1;
            var (o, x) = Session(shell, text, tag, () => dumpsAtReady = shell.Dumps, "COMMIT " + nonce + "\n");
            Check.Equal(1, dumpsAtReady, $"{from}->{to}: exactly one capture before the ready line");
            var c = GuardedTranscript.ReadChallenge(UpToReady(o, tag), tag, Pkg, DateTimeOffset.UtcNow);
            Check.Equal(null, c.Problem, $"{from}->{to}: the challenge is consistent: {c.Problem}");
            Check.Equal((EnabledState)from, c.State!.EnabledState, $"{from}->{to}: shows what was captured");
            // The box's own second capture sees the change and refuses.
            Check.Equal(6, x, $"{from}->{to}: " + o);
            Check.Equal(GuardedTranscript.Ending.Stale, GuardedTranscript.ReadCompletion(o, tag, Pkg, DateTimeOffset.UtcNow).Ending);
            Check.Equal(to, shell.App(Pkg).Enabled, $"{from}->{to}: only the outside change happened");
        }
    }

    [Test("DD-114")]
    public static void A_failed_role_read_is_refused_by_the_host_and_by_the_box()
    {
        RequireShell();
        var d = Box();
        using var shell = new RealShell(d);
        shell.FailImeRead(1);
        var (text, nonce, tag) = Template(d);
        var (o, x) = Session(shell, text, tag, null, "COMMIT " + nonce + "\n");
        Check.Contains($"DD_KEY_{tag} 1\n", o);
        Check.True(GuardedTranscript.ReadChallenge(UpToReady(o, tag), tag, Pkg, DateTimeOffset.UtcNow).Problem is not null, "the host would not answer COMMIT");
        Check.Equal(6, x, "and the box refuses even if it did: " + o);
        Check.Equal(0, shell.App(Pkg).Enabled, "unchanged");
    }

    [Test("L3-shell")]
    public static void A_different_boot_or_firmware_is_refused_before_anything_is_shown()
    {
        RequireShell();
        var d = Box();
        using var shell = new RealShell(d);
        var (text, _, tag) = Template(d, boot: "00000000-0000-4000-8000-000000000009");
        var (o, x) = Session(shell, text, tag, null, null);
        Check.Equal(3, x, o);
        Check.Equal("DD_GUARD_MISMATCH_" + tag + "\n", o);
    }

    // ---- End to end: Workspace -> ChangeSender -> shell-v2 framing -> real mksh ----

    private sealed class Rig : IDisposable
    {
        public FakeAdbServer Server { get; } = new();
        public TempDir Dir { get; } = new();
        public RealShell Shell { get; private set; } = null!;
        public Workspace Ws { get; private set; } = null!;
        public DeviceView View { get; set; } = null!;

        public static async Task<Rig> StartAsync(IChangeSender? sender = null)
        {
            var rig = new Rig();
            var d = Box();
            rig.Shell = new RealShell(d);
            rig.Server.Shell = rig.Shell;
            rig.Server.Attach(d, "127.0.0.1:5555");
            var client = new AdbHostClient(_ => ValueTask.FromResult(rig.Server.Connect()));
            var found = await new LiveDiscovery(client, InstallationSecret.ForTests(SHA512.HashData(Encoding.UTF8.GetBytes("real-shell"))), new MemoryEnrolment(addEverything: true))
                .DiscoverAsync(CancellationToken.None);
            rig.Ws = new Workspace(found.Sources, rig.Dir.File("r.db"), TimeProvider.System, null, sender ?? new ChangeSender());
            rig.Ws.Permissions.Set(found.Sources[0].DeviceId, true);
            rig.View = await rig.Ws.ScanAsync(found.Sources[0].DeviceId, CancellationToken.None);
            return rig;
        }

        public async Task<ChangeResult> Do(DeviceAction action)
        {
            var v = View.Apps.Single(a => a.PackageId == Pkg).State!.VersionCode!.Value;
            Ws.Permissions.Qualify(new Qualification(View.Device.DeviceId, View.Device.Firmware.BuildFingerprint, QualifiedFeatures.SwitchOffOn, Pkg, v, "lab-real-shell"));
            View = Ws.Refresh(View);
            var (a, why) = Ws.RequestApproval(View, Pkg, action);
            if (a is null || !Ws.Confirm(a)) return new(ChangeResultKind.Blocked, why, View);
            var r = await Ws.ApplyChangeAsync(View, a, CancellationToken.None);
            View = r.View;
            return r;
        }

        public void Dispose() { Ws.Dispose(); Dir.Dispose(); Shell.Dispose(); }
    }

    [Test("L2-shell")]
    public static async Task End_to_end_switch_off_and_back_on_through_a_real_shell()
    {
        RequireShell();
        using var rig = await Rig.StartAsync();
        var off = await rig.Do(DeviceAction.Disable);
        Check.Equal(ChangeResultKind.Done, off.Kind, off.Message);
        Check.Equal(3, rig.Shell.App(Pkg).Enabled);
        rig.View = await rig.Ws.ScanAsync(rig.View.Device.DeviceId, CancellationToken.None);
        var on = await rig.Do(DeviceAction.Restore);
        Check.Equal(ChangeResultKind.Done, on.Kind, on.Message);
        Check.Contains("recorded state", on.Message);
        Check.Equal(0, rig.Shell.App(Pkg).Enabled, "back to the exact original value (0, default)");
        Check.Equal(0, rig.Server.LastRealExit, "the real shell exited cleanly");
    }

    [Test("L3-shell")]
    public static async Task End_to_end_a_change_during_the_challenge_is_caught_by_the_real_shell()
    {
        RequireShell();
        using var rig = await Rig.StartAsync();
        rig.Server.WhileWaitingForCommit = _ => rig.Shell.Edit(Pkg, t => t.Replace(" enabled=0", " enabled=1", StringComparison.Ordinal));
        var r = await rig.Do(DeviceAction.Disable);
        Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
        Check.Equal(6, rig.Server.LastRealExit, "STALE from the shell's own re-check");
        Check.True(rig.Server.GuardAnswers.Single().StartsWith("COMMIT ", StringComparison.Ordinal), "the host had committed on what it was shown");
        Check.Equal(1, rig.Shell.App(Pkg).Enabled, "left as the other tool set it");
    }

    [Test("L3-shell")]
    public static async Task End_to_end_a_partial_reply_and_a_drop_after_the_change()
    {
        RequireShell();
        using (var rig = await Rig.StartAsync(new ChangeSender { PartialReply = true }))
        {
            var r = await rig.Do(DeviceAction.Disable);
            Check.Equal(ChangeResultKind.NotMade, r.Kind, r.Message);
            Check.Equal(5, rig.Server.LastRealExit);
            Check.Equal(0, rig.Shell.App(Pkg).Enabled);
        }
        using (var rig = await Rig.StartAsync())
        {
            rig.Server.Fault = FakeFault.DropAfterChange;
            var r = await rig.Do(DeviceAction.Disable);
            Check.Equal(ChangeResultKind.Unknown, r.Kind, r.Message);
            Check.Equal(3, rig.Shell.App(Pkg).Enabled, "it did change: UNKNOWN is the honest answer, never NotMade");
        }
    }

    [Test("L6-prep")]
    public static void The_read_only_guard_capability_check_passes_in_mksh_and_fails_without_a_bounded_read()
    {
        RequireShell();
        using var shell = new RealShell(Box());
        var watch = Stopwatch.StartNew();
        var (o, e, x) = shell.Run(ShellCommand.ShellCapabilityText, null);
        Check.Equal(0, x, e);
        var (sha, timed, problem) = DoctorDudu.Android.Read.ShellCapabilityParser.Parse(o);
        Check.True(sha && timed && problem is null, o);
        Check.True(watch.Elapsed < TimeSpan.FromSeconds(10), "bounded");
        Check.True(DoctorDudu.Android.Read.ReadRegistry.TryRecogniseText(ShellCommand.ShellCapabilityText, out var r) && r is DoctorDudu.Android.Read.ReadRequest.ShellCapability, "a registered read");
        // A shell whose read ignores the time limit waits for the pipe to close: refused.
        var (_, timed2, p2) = DoctorDudu.Android.Read.ShellCapabilityParser.Parse("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad  -\nDD_READT 1 3\n");
        Check.False(timed2, "3 s: no timeout");
        Check.True(p2 is not null, "problem");
        Check.False(DoctorDudu.Android.Read.ShellCapabilityParser.Parse("sha256sum: not found\nDD_READT 1 1\n").Sha256, "no sha256sum");
    }
}
