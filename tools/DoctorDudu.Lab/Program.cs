using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Application;
using DoctorDudu.Device.Write;
using DoctorDudu.Domain;
using DoctorDudu.Knowledge;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Lab;

/// <summary>
/// G4c laboratory qualification (GPT review 23, gates L2/L3/L5 on a disposable emulator). Drives the production
/// workflow (Workspace -> ChangeSender -> AdbSession -> adb server -> adbd -> the emulator's own shell, dumpsys and pm)
/// against one synthetic fixture app that exists only on the emulator. An independent oracle (the adb command line)
/// sets up and checks the app's state around every step. Writes lab-results.md (numbers and verdicts only).
/// Usage: DoctorDudu.Lab --adb PATH --port 5038 --serial 127.0.0.1:5555 --apk1 v1.apk --apk2 v2.apk --out DIR
/// </summary>
public static class Program
{
    private const string Fixture = "dev.doctordudu.fixture";
    private static string _adb = "adb";
    private static int _port = 5038;
    private static string _serial = "127.0.0.1:5555";
    private static readonly List<(string Gate, string Name, string Expected, string Got, bool Pass)> Results = [];

    public static async Task<int> Main(string[] args)
    {
        string Arg(string name, string fallback) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() ?? fallback;
        _adb = Arg("--adb", "adb");
        _port = int.Parse(Arg("--port", "5038"), CultureInfo.InvariantCulture);
        _serial = Arg("--serial", "127.0.0.1:5555");
        var apk1 = Arg("--apk1", "v1.apk");
        var apk2 = Arg("--apk2", "v2.apk");
        var outDir = Arg("--out", ".");
        Directory.CreateDirectory(outDir);
        var watch = Stopwatch.StartNew();

        Cli("install", "-r", apk1);
        var lab = await Lab.StartAsync(_port, _serial);
        Fresh = async () => lab = await Lab.StartAsync(_port, _serial);
        Note($"Emulator: Android {lab.View.Device.Firmware.AndroidRelease} (SDK {lab.View.Device.Firmware.SdkLevel}); boot id shown to the shell: {lab.View.BootCheck}; " +
             $"scan: {lab.View.Apps.Count} apps, complete={lab.View.Snapshot.InventoryComplete}");
        Record("L6-emu", "boot id readable by the shell (emulator)", "Available", lab.View.BootCheck.ToString(), lab.View.BootCheck == BootCheck.Available);
        var cap = await new DoctorDudu.Android.Read.DeviceInspector(lab.Source.Reader, TimeProvider.System).ReadShellCapabilityAsync(CancellationToken.None);
        Record("L6-emu", "shell capabilities the guard needs (sha256sum, read -t), read-only check", "both work", $"sha256sum={cap.Sha256} read-t={cap.ReadTimeout}", cap.Sha256 && cap.ReadTimeout);
        Record("L2", "fixture read cleanly with its version", "Observed v1", Describe(lab.App()), lab.App() is { Installed: true, VersionCode: 1 });

        // ---- L2: real shell, successful round trips with exact read-back ----
        await Scenario("L2", "0 -> 3 -> 0 (switch off, then back on to the recorded default)", "Done, Done, final 0", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            var off = await lab.DoAsync(DeviceAction.Disable);
            var o1 = Oracle();
            var on = await lab.DoAsync(DeviceAction.Restore);
            return ($"{off.Kind}, {on.Kind}, final {Oracle()} (after off {o1})", off.Kind == ChangeResultKind.Done && o1 == 3 && on.Kind == ChangeResultKind.Done && on.Message.Contains("recorded state", StringComparison.Ordinal) && Oracle() == 0);
        });
        await Scenario("L2", "1 -> 3 -> 1 (explicitly enabled is restored as enabled, not default)", "Done, Done, final 1", async () =>
        {
            Cli("shell", "pm", "enable", "--user", "0", Fixture);
            var off = await lab.DoAsync(DeviceAction.Disable);
            var on = await lab.DoAsync(DeviceAction.Restore);
            return ($"{off.Kind}, {on.Kind}, final {Oracle()}", off.Kind == ChangeResultKind.Done && on.Kind == ChangeResultKind.Done && Oracle() == 1);
        });

        // ---- L3: adversarial guard on the real shell ----
        await Scenario("L3", "state 1 -> 0 changed by another tool after the box showed it (host sent COMMIT)", "NotMade, box exit 6 STALE, final 0", async () =>
        {
            Cli("shell", "pm", "enable", "--user", "0", Fixture);
            var r = await lab.DoAsync(DeviceAction.Disable, new ChangeSender { WhileChallenged = () => { Cli("shell", "pm", "default-state", "--user", "0", Fixture); return Task.CompletedTask; } });
            return ($"{r.Kind}: {r.Message}; final {Oracle()}", r.Kind == ChangeResultKind.NotMade && r.Message.Contains("changed just before", StringComparison.Ordinal) && Oracle() == 0);
        });
        await Scenario("L3", "app updated (v1 -> v2) after the box showed it", "NotMade, not switched off", async () =>
        {
            Cli("install", "-r", apk1);
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            var r = await lab.DoAsync(DeviceAction.Disable, new ChangeSender { WhileChallenged = () => { Cli("install", "-r", apk2); return Task.CompletedTask; } });
            var state = Oracle();
            Cli("install", "-r", "-d", apk1);
            return ($"{r.Kind}: {r.Message}; final {state}", r.Kind == ChangeResultKind.NotMade && state != 3);
        });
        await Scenario("L3", "keyboard setting changed after the box showed it", "NotMade, not switched off", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            var before = Cli("shell", "settings", "get", "secure", "default_input_method").Trim();
            var r = await lab.DoAsync(DeviceAction.Disable, new ChangeSender
            {
                WhileChallenged = () => { Cli("shell", "settings", "put", "secure", "default_input_method", Fixture + "/.LabIme"); return Task.CompletedTask; },
            });
            var state = Oracle();
            Cli("shell", "settings", "put", "secure", "default_input_method", before);
            return ($"{r.Kind}: {r.Message}; final {state}", r.Kind == ChangeResultKind.NotMade && state == 0);
        });
        await Scenario("L3", "confirmation withdrawn while the box waits", "NotMade (ABORT), final 0", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            ChangeApproval? current = null;
            var r = await lab.DoAsync(DeviceAction.Disable, new ChangeSender { WhileChallenged = () => { lab.Ws.Revoke(current!); return Task.CompletedTask; } }, a => current = a);
            return ($"{r.Kind}: {r.Message}; final {Oracle()}", r.Kind == ChangeResultKind.NotMade && Oracle() == 0);
        });
        await Scenario("L3", "Allow changes switched off while the box waits", "NotMade (ABORT), final 0", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            var r = await lab.DoAsync(DeviceAction.Disable, new ChangeSender { WhileChallenged = () => { lab.Ws.Permissions.Set(lab.View.Device.DeviceId, false); return Task.CompletedTask; } });
            lab.Ws.Permissions.Set(lab.View.Device.DeviceId, true);
            return ($"{r.Kind}: {r.Message}; final {Oracle()}", r.Kind == ChangeResultKind.NotMade && Oracle() == 0);
        });
        await Scenario("L3", "partial reply line (COMMIT without newline, then end of input)", "NotMade, final 0", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            var r = await lab.DoAsync(DeviceAction.Disable, new ChangeSender { PartialReply = true });
            return ($"{r.Kind}: {r.Message}; final {Oracle()}", r.Kind == ChangeResultKind.NotMade && Oracle() == 0);
        });
        await Scenario("L3", "no answer within the box's 30 s wait (host answers after 35 s)", "not changed; NotMade or UNKNOWN, final 0", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            var r = await lab.DoAsync(DeviceAction.Disable, new ChangeSender { WhileChallenged = () => Task.Delay(TimeSpan.FromSeconds(35)) });
            return ($"{r.Kind}: {r.Message}; final {Oracle()}", r.Kind is ChangeResultKind.NotMade or ChangeResultKind.Unknown && Oracle() == 0);
        });
        await Scenario("L3", "connection dropped right after COMMIT was written", "UNKNOWN (never Done or NotMade)", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            using var cts = new CancellationTokenSource();
            var r = await lab.DoAsync(DeviceAction.Disable, new ChangeSender { Answered = cts.Cancel }, ct: cts.Token);
            var state = Oracle();
            await Task.Delay(2000);
            var settled = Oracle();
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            return ($"{r.Kind}; box state right after {state}, 2 s later {settled}", r.Kind == ChangeResultKind.Unknown);
        });

        await Scenario("L3", "an UNKNOWN ends the session; on a new session it still blocks the app until a later complete scan settles it", "session ended; second change not offered", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            using var cts = new CancellationTokenSource();
            var first = await lab.DoAsync(DeviceAction.Disable, new ChangeSender { Answered = cts.Cancel }, ct: cts.Token);
            var ended = lab.Ws.Refresh(lab.View).SessionEnded;
            await lab.RediscoverAsync();
            var app = lab.View.Apps.Single(a => a.PackageId == Fixture);
            var offered = app.Actions.Any(a => a.Available);
            var why = app.Actions.First(a => a.Action == (app.State?.EnabledState == EnabledState.DisabledUser ? DeviceAction.Restore : DeviceAction.Disable)).Reason;
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            return ($"first {first.Kind}; session ended={ended}; new session valid={!lab.View.SessionEnded}; offered={offered} ({why[..Math.Min(45, why.Length)]})",
                first.Kind == ChangeResultKind.Unknown && ended && !lab.View.SessionEnded && !offered && why.Contains("UNKNOWN", StringComparison.Ordinal));
        });

        // ---- Transport reuse (DD-100/report 25 L3): a reconnect gets a new transport id; the old one reaches nothing ----
        await Scenario("L3", "reconnect: the old session's transport id is never reused and an old plan sends nothing", "new id > old; Blocked, nothing sent, final 0", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            await lab.RescanAsync();
            lab.QualifyCurrent();
            var (a, _) = lab.Ws.RequestApproval(lab.View, Fixture, DeviceAction.Disable);
            var confirmed = a is not null && lab.Ws.Confirm(a);
            var oldId = lab.TransportOf(lab.Source);
            Cli("disconnect", _serial);
            Cli("connect", _serial);
            for (var i = 0; i < 15 && !Cli("devices").Contains(_serial + "\tdevice", StringComparison.Ordinal); i++) await Task.Delay(1000);
            var r = a is null ? null : await lab.Ws.ApplyChangeAsync(lab.View, a, CancellationToken.None);
            var state = Oracle();
            await lab.RediscoverAsync();
            var newId = lab.TransportOf(lab.Current);
            return ($"confirmed={confirmed}; old id {oldId}, new id {newId}; {r?.Kind}: {r?.Message}; state {state}",
                confirmed && newId > oldId && r?.Kind == ChangeResultKind.Blocked && state == 0);
        });
        Note("Not run: a real endpoint swap (a second emulator answering on the same address). One emulator per job; the identity re-check is covered by the fake server and the boot/identity guard tests.");

        // ---- L5: policy on the real box ----
        await Scenario("L5", "unconfirmed plan applied directly", "Blocked, nothing sent", async () =>
        {
            var before = Oracle();
            lab.QualifyCurrent();
            var (offer, _) = lab.Ws.RequestApproval(lab.View, Fixture, DeviceAction.Disable);
            var r = offer is null ? null : await lab.Ws.ApplyChangeAsync(lab.View, offer, CancellationToken.None);
            return ($"{r?.Kind}; state {before} -> {Oracle()}", r?.Kind == ChangeResultKind.Blocked && Oracle() == before);
        });
        await Scenario("L5", "qualification for another version does not apply", "not offered", async () =>
        {
            Cli("install", "-r", apk2);
            await lab.RescanAsync();
            var offered = lab.View.Apps.Single(a => a.PackageId == Fixture).Actions.Single(a => a.Action == DeviceAction.Disable).Available;
            Cli("install", "-r", "-d", apk1);
            await lab.RescanAsync();
            return ($"offered={offered}", !offered);
        });

        // ---- Restart: the session ends, an old plan is never used ----
        await Scenario("L3", "box restarted after the owner confirmed", "Blocked, nothing sent; new session sees a new boot id", async () =>
        {
            Cli("shell", "pm", "default-state", "--user", "0", Fixture);
            await lab.RescanAsync();
            lab.QualifyCurrent();
            var (a, _) = lab.Ws.RequestApproval(lab.View, Fixture, DeviceAction.Disable);
            var confirmed = a is not null && lab.Ws.Confirm(a);
            var oldBoot = lab.Source.BootId;
            Cli("reboot");
            await WaitForBootAsync();
            var r = a is null ? null : await lab.Ws.ApplyChangeAsync(lab.View, a, CancellationToken.None);
            var state = Oracle();
            var fresh = await Lab.StartAsync(_port, _serial);
            var newBoot = fresh.Source.BootId;
            lab = fresh;
            return ($"confirmed={confirmed}; {r?.Kind}: {r?.Message}; state {state}; boot changed={oldBoot != newBoot && !string.IsNullOrEmpty(newBoot)}",
                confirmed && r?.Kind == ChangeResultKind.Blocked && state == 0 && oldBoot != newBoot);
        });

        var failed = Results.Count(r => !r.Pass);
        var md = new StringBuilder();
        md.AppendLine("# G4c laboratory results (disposable emulator)").AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"{Results.Count - failed} passed, {failed} failed, in {watch.Elapsed.TotalSeconds:F0} s. Fixture: {Fixture} (synthetic, emulator only).").AppendLine();
        foreach (var n in Notes) md.AppendLine("- " + n);
        md.AppendLine().AppendLine("| Gate | Scenario | Expected | Observed | Result |").AppendLine("|---|---|---|---|---|");
        foreach (var r in Results) md.AppendLine(CultureInfo.InvariantCulture, $"| {r.Gate} | {r.Name} | {r.Expected} | {r.Got.Replace("|", "/", StringComparison.Ordinal)} | {(r.Pass ? "PASS" : "FAIL")} |");
        File.WriteAllText(Path.Combine(outDir, "lab-results.md"), md.ToString());
        Console.WriteLine(md.ToString());
        return failed == 0 ? 0 : 1;
    }

    private static readonly List<string> Notes = [];
    private static Func<Task> Fresh = () => Task.CompletedTask;
    private static void Note(string s) { Notes.Add(s); Console.WriteLine("NOTE " + s); }

    private static void Record(string gate, string name, string expected, string got, bool pass)
    {
        Results.Add((gate, name, expected, got, pass));
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")}  [{gate}] {name}: {got}");
    }

    private static async Task Scenario(string gate, string name, string expected, Func<Task<(string Got, bool Pass)>> run)
    {
        try
        {
            // Each scenario starts from a fresh record: an UNKNOWN left by one (correctly) blocks the app for the next.
            await Fresh();
            var (got, pass) = await run();
            Record(gate, name, expected, got, pass);
        }
        catch (Exception ex)
        {
            Record(gate, name, expected, "exception: " + ex.GetType().Name + " " + ex.Message, false);
        }
    }

    private static string Describe(PackageObservation? p) => p is null ? "not read" : $"installed={p.Installed} enabled={(int)p.EnabledState} v{p.VersionCode}";

    /// <summary>The independent oracle: the fixture's enabled value as the adb command line sees it.</summary>
    private static int Oracle()
    {
        var text = Cli("shell", "dumpsys", "package", Fixture);
        var m = System.Text.RegularExpressions.Regex.Match(text, @"User 0:.* enabled=(\d)");
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
    }

    /// <summary>The lab's own adb command line (setup and oracle only), on the lab's private server.</summary>
    public static string Cli(params string[] args)
    {
        var psi = new ProcessStartInfo(_adb) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-P");
        psi.ArgumentList.Add(_port.ToString(CultureInfo.InvariantCulture));
        if (args[0] is not ("connect" or "disconnect" or "devices"))
        {
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(_serial);
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(120_000)) { p.Kill(true); throw new TimeoutException("adb " + string.Join(' ', args)); }
        return o.Result + e.Result;
    }

    private static async Task WaitForBootAsync()
    {
        await Task.Delay(5000);
        for (var i = 0; i < 90; i++)
        {
            Cli("connect", _serial);
            if (Cli("shell", "getprop", "sys.boot_completed").Trim() == "1") { await Task.Delay(5000); return; }
            await Task.Delay(2000);
        }
        throw new TimeoutException("emulator did not come back");
    }

    /// <summary>The workspace on the emulator, with a catalogue entry for the fixture and nothing else.</summary>
    private sealed class Lab
    {
        public required Workspace Ws { get; init; }
        public required IDeviceSource Source { get; init; }
        public required SwitchableSender Sender { get; init; }
        public required LiveDiscovery Discovery { get; init; }
        public IDeviceSource Current { get; set; } = null!;
        public DeviceView View { get; set; } = null!;

        /// <summary>The owner's Find boxes: a new session for the same box in the same workspace and record.</summary>
        public async Task RediscoverAsync()
        {
            Cli("connect", _serial);
            var found = await Discovery.DiscoverAsync(CancellationToken.None);
            Ws.SetSources(found.Sources);
            Current = found.Sources.Single(s => s.DeviceId == Source.DeviceId);
            await RescanAsync();
        }

        public long TransportOf(IDeviceSource s) => ((LiveReadExecutor)s.Reader).TransportId;

        public PackageObservation? App() => View.Apps.FirstOrDefault(a => a.PackageId == Fixture)?.State;

        public static async Task<Lab> StartAsync(int port, string serial)
        {
            Cli("connect", serial);
            var client = AdbHostClient.Loopback(new LabServerCheck(), port);
            var discovery = new LiveDiscovery(client, InstallationSecret.ForTests(RandomNumberGenerator.GetBytes(64)), new MemoryEnrolment(addEverything: true));
            var found = await discovery.DiscoverAsync(CancellationToken.None);
            var source = found.Sources.Single(s => !s.IdentityFingerprint.IsEmpty);
            var catalogue = Catalogue.Load(new MemoryStream(Encoding.UTF8.GetBytes(
                """{"catalogueVersion":"lab-1","notice":"G4c lab fixture only.","entries":[{"packageId":"dev.doctordudu.fixture","label":"Lab fixture","purpose":"A synthetic app that exists only on the lab emulator.","whatYouLose":"Nothing: it does nothing.","risk":"Optional","protected":false,"dependsOn":[],"neededBy":[],"evidence":[{"id":"lab:fixture","claim":"Synthetic lab fixture.","appliesToModel":"any"}]}]}""")));
            var dir = Path.Combine(Path.GetTempPath(), "dd-lab-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var sender = new SwitchableSender();
            var ws = new Workspace(found.Sources, Path.Combine(dir, "lab.db"), TimeProvider.System, catalogue, sender);
            ws.Permissions.Set(source.DeviceId, true);
            var lab = new Lab { Ws = ws, Source = source, Sender = sender, Discovery = discovery, Current = source };
            lab.View = await ws.ScanAsync(source.DeviceId, CancellationToken.None);
            return lab;
        }

        public async Task RescanAsync() => View = await Ws.ScanAsync(Source.DeviceId, CancellationToken.None);

        public void QualifyCurrent()
        {
            if (App()?.VersionCode is not { } v) return;
            Ws.Permissions.Qualify(new Qualification(View.Device.DeviceId, View.Device.Firmware.BuildFingerprint, QualifiedFeatures.SwitchOffOn, Fixture, v, "lab-emulator"));
            View = Ws.Refresh(View);
        }

        /// <summary>The owner's path with a lab sender: fresh scan, qualification record for this version, plan, Yes, apply.</summary>
        public async Task<ChangeResult> DoAsync(DeviceAction action, ChangeSender? sender = null, Action<ChangeApproval>? issued = null, CancellationToken ct = default)
        {
            await RescanAsync();
            QualifyCurrent();
            Sender.Current = sender ?? new ChangeSender();
            var (a, why) = Ws.RequestApproval(View, Fixture, action);
            if (a is null) return new ChangeResult(ChangeResultKind.Blocked, "not offered: " + why, View);
            issued?.Invoke(a);
            if (!Ws.Confirm(a)) return new ChangeResult(ChangeResultKind.Blocked, "not confirmed", View);
            var r = await Ws.ApplyChangeAsync(View, a, ct);
            View = r.View;
            return r;
        }
    }

    /// <summary>Lets each scenario use a ChangeSender with its own lab hook; the workspace and its records stay the same.</summary>
    private sealed class SwitchableSender : IChangeSender
    {
        public ChangeSender Current { get; set; } = new();
        public Task<SendResult> SendAsync(IDeviceSource source, ChangeOrder order, CancellationToken ct) => Current.SendAsync(source, order, ct);
    }

    /// <summary>Linux lab only: the private server was started by the CI step on this disposable runner.</summary>
    private sealed class LabServerCheck : IAdbServerCheck
    {
        public string? Problem(int port) => null;
    }
}
