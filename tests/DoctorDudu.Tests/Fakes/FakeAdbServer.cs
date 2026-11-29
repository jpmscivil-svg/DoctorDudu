using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Domain;
using DoctorDudu.Simulation;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Tests.Fakes;

public enum FakeFault
{
    None,
    FailTransportSelection,
    MalformedStatus,
    CloseMidHeader,
    CloseMidBody,
    NoExitPacket,
    BytesAfterExit,
    WrongPacketId,
    OversizeLength,
    HangAfterStdout,
    /// <summary>Applies a guarded change, then drops the connection before replying.</summary>
    DropAfterChange,
    /// <summary>Drops the connection before applying a guarded change.</summary>
    DropBeforeChange,
}

/// <summary>
/// TEST-ONLY in-memory model of the adb server smart-socket protocol, following the pinned upstream
/// behaviour checked in doc 17: framed requests, OKAY / FAIL+framed reason, legacy host:transport-id
/// (OKAY only, no id bytes), framed device service, then shell-v2 packets. Transport ids reset on restart
/// and persist when a TCP transport reconnects to a different device behind the same address (DD-024).
/// It never opens a socket and only answers registered reads; any other device command is refused and
/// recorded as an attempted mutation.
/// </summary>
public sealed class FakeAdbServer
{
    public sealed class FakeTransport(long id, string serial, SimulatedDevice device)
    {
        public long Id { get; } = id;
        public string Serial { get; } = serial;
        public SimulatedDevice Device { get; set; } = device;
        public bool Online { get; set; } = true;
        /// <summary>Overrides the state shown by host:devices-l (e.g. "unauthorized").</summary>
        public string? ListedState { get; set; }
        public List<PipeEnd> OpenStreams { get; } = [];
        /// <summary>The box's keyboard setting as "settings get secure default_input_method" prints it.</summary>
        public string InputMethod { get; set; } = "null";
    }

    private readonly object _gate = new();
    private readonly Dictionary<long, FakeTransport> _transports = new();
    private readonly List<PipeEnd> _trackers = [];
    private long _nextId = 1;

    public int Generation { get; private set; } = 1;
    public FakeFault Fault { get; set; }
    public List<string> ServiceLog { get; } = [];
    public List<string> RefusedDeviceCommands { get; } = [];
    public List<string> ConnectRequests { get; } = [];
    public List<string> ChangeCommands { get; } = [];
    public string ConnectReply { get; set; } = "connected to box";
    public bool FragmentWrites { get; set; }

    /// <summary>Screen-opening commands received (they change nothing on the fake box).</summary>
    public List<string> ScreenCommands { get; } = [];

    /// <summary>Which settings screens the fake box can open (default: all).</summary>
    public Func<string, bool> ScreenHandled { get; set; } = _ => true;

    public long Attach(SimulatedDevice device, string serial)
    {
        lock (_gate)
        {
            var t = new FakeTransport(_nextId++, serial, device);
            _transports[t.Id] = t;
            PushTrackers();
            return t.Id;
        }
    }

    /// <summary>TCP reconnect behind the same address: the same transport object and id now reach another device.</summary>
    public FakeTransport Transport(long id) { lock (_gate) return _transports[id]; }

    public void ReplaceDeviceBehindTransport(long id, SimulatedDevice replacement)
    {
        lock (_gate) _transports[id].Device = replacement;
    }

    /// <summary>The transport goes offline: every open stream on it is closed (adb.cpp handle_offline).</summary>
    public void GoOffline(long id)
    {
        lock (_gate)
        {
            var t = _transports[id];
            t.Online = false;
            foreach (var s in t.OpenStreams) s.Dispose();
            t.OpenStreams.Clear();
            PushTrackers();
        }
    }

    public void ComeBackOnline(long id)
    {
        lock (_gate) { _transports[id].Online = true; PushTrackers(); }
    }

    /// <summary>Server restart: all transports dropped and ids start again at 1.</summary>
    public void Restart()
    {
        lock (_gate)
        {
            foreach (var t in _transports.Values) foreach (var s in t.OpenStreams) s.Dispose();
            _transports.Clear();
            _nextId = 1;
            Generation++;
            foreach (var tr in _trackers) tr.Dispose();
            _trackers.Clear();
        }
    }

    public Stream Connect()
    {
        var (client, server) = Duplex.Create(FragmentWrites);
        _ = Task.Run(() => HandleAsync(server));
        return client;
    }

    private async Task HandleAsync(PipeEnd server)
    {
        try
        {
            var first = await ReadRequestAsync(server);
            if (first is null) return;
            lock (_gate) ServiceLog.Add(first);

            if (first == SmartSocket.TrackDevicesProtoBinary)
            {
                await server.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
                lock (_gate) { _trackers.Add(server); PushTracker(server); }
                return;
            }

            if (first == "host:devices-l")
            {
                string listing;
                lock (_gate)
                {
                    listing = string.Concat(_transports.Values.OrderBy(t => t.Id).Select(t =>
                        $"{t.Serial,-22} {t.ListedState ?? (t.Online ? "device" : "offline")} product:demo model:{t.Device.Model.Replace(' ', '_')} device:demo transport_id:{t.Id}\n"));
                }
                await server.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
                await WriteProtocolStringAsync(server, listing);
                return;
            }

            if (first.StartsWith("host:connect:", StringComparison.Ordinal))
            {
                lock (_gate) ConnectRequests.Add(first);
                await server.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
                await WriteProtocolStringAsync(server, ConnectReply);
                return;
            }

            if (!first.StartsWith("host:transport-id:", StringComparison.Ordinal))
            {
                await Fail(server, first.StartsWith("shell", StringComparison.Ordinal) ? "no transport selected" : "unknown host service");
                return;
            }

            FakeTransport? transport;
            lock (_gate)
            {
                _transports.TryGetValue(long.TryParse(first["host:transport-id:".Length..], out var id) ? id : -1, out transport);
            }
            if (Fault == FakeFault.MalformedStatus) { await server.WriteAsync(Encoding.ASCII.GetBytes("OKEY")); server.Dispose(); return; }
            if (transport is null || !transport.Online || Fault == FakeFault.FailTransportSelection)
            {
                await Fail(server, "device not found");
                return;
            }
            await server.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
            lock (_gate) transport.OpenStreams.Add(server);

            var service = await ReadRequestAsync(server);
            if (service is null) return;
            lock (_gate) ServiceLog.Add(service);
            const string prefix = "shell,v2,raw:";
            if (!service.StartsWith(prefix, StringComparison.Ordinal)) { await Fail(server, "unsupported service"); return; }
            var text = service[prefix.Length..];
            if (DoctorDudu.Device.Write.ScreenCommand.Matches(text))
            {
                lock (_gate) ScreenCommands.Add(text);
                await server.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
                var m = System.Text.RegularExpressions.Regex.Match(text, @"salt=(?<salt>[0-9a-f]{64})\|.*""(?<digest>[0-9a-f]{64})"" \] && \[ ""\$\(getprop ro\.build\.fingerprint\)"" = ""(?<fp>[^""]+)"" \] && \[ ""\$\(cat /proc/sys/kernel/random/boot_id\)"" = ""(?<boot>[^""]+)"" \]; then am start --user 0 -a (?<act>[A-Za-z._]+)(?: -d package:[A-Za-z0-9_.]+)?;");
                var d = transport.Device;
                var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
                    ShellCommand.IdentityPreimage(m.Groups["salt"].Value, 0, SyntheticOutput.SyntheticAndroidId(d)))));
                var act = m.Groups["act"].Value;
                var reply = digest != m.Groups["digest"].Value || d.Fingerprint != m.Groups["fp"].Value || d.BootId != m.Groups["boot"].Value
                    ? new ReadOutput(ShellOutcome.Exited, "DD_GUARD_MISMATCH\n", "", 3, null)
                    : ScreenHandled(act) ? new ReadOutput(ShellOutcome.Exited, $"Starting: Intent {{ act={act} }}\n", "", 0, null)
                    : new ReadOutput(ShellOutcome.Exited, $"Starting: Intent {{ act={act} }}\n", $"Error: Activity not started, unable to resolve Intent {{ act={act} flg=0x10000000 }}\n", 1, null);
                await WriteShellAsync(server, reply);
                return;
            }
            if (DoctorDudu.Device.Write.ScreenCommand.MatchesFreeCaches(text))
            {
                lock (_gate) ChangeCommands.Add(text);
                await server.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
                lock (_gate)
                {
                    // Caches cleared: about 100 MB comes free on the fake box.
                    var d = transport.Device;
                    transport.Device = d with { DataUsedKb = Math.Max(0, d.DataUsedKb - 100 * 1024) };
                }
                await WriteShellAsync(server, new ReadOutput(ShellOutcome.Exited, "", "", 0, null));
                return;
            }
            if (DoctorDudu.Device.Write.GuardedCommand.Matches(text))
            {
                lock (_gate) ChangeCommands.Add(text);
                await server.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
                if (Shell is { } real) await RunInRealShellAsync(server, transport, text, real);
                else await RunGuardedSessionAsync(server, transport, text);
                return;
            }
            if (!ReadRegistry.TryRecogniseText(text, out var request))
            {
                lock (_gate) RefusedDeviceCommands.Add(text);
                await Fail(server, "command not permitted by fake");
                return;
            }

            BeforeRead?.Invoke(request!);
            await server.WriteAsync(Encoding.ASCII.GetBytes("OKAY"));
            var output = SyntheticOutput.Render(transport.Device, request!);
            await WriteShellAsync(server, output);
        }
        catch (Exception)
        {
            // Closed by an offline/restart event or the client: nothing else to do.
        }
    }

    private static async Task WriteProtocolStringAsync(PipeEnd s, string text)
    {
        var body = Encoding.UTF8.GetBytes(text);
        await s.WriteAsync(Encoding.ASCII.GetBytes(body.Length.ToString("x4", System.Globalization.CultureInfo.InvariantCulture)));
        await s.WriteAsync(body);
        s.Dispose();
    }

    /// <summary>Runs before each recognised read is answered (L4: a crash during Doctor Dudu's fresh reads).</summary>
    public Action<ReadRequest>? BeforeRead { get; set; }

    /// <summary>Lets a test change the box between Doctor Dudu's fresh read and the guarded command (DD-064).</summary>
    public Action<FakeTransport>? BeforeGuardedChange { get; set; }
    /// <summary>Lets a test change the box between the change and Doctor Dudu's read-back.</summary>
    public Action<FakeTransport>? AfterGuardedChange { get; set; }

    /// <summary>What the host answered in each guarded session ("COMMIT nonce", "ABORT", or "" for end-of-file).</summary>
    public List<string> GuardAnswers { get; } = [];
    /// <summary>Lets a test change the box after it showed the app's state and before the host's answer arrives.</summary>
    public Action<FakeTransport>? WhileWaitingForCommit { get; set; }

    /// <summary>When set, guarded sessions run in a real mksh over stub tools instead of being emulated (G4c lab).</summary>
    public RealShell? Shell { get; set; }

    /// <summary>
    /// Bridges one shell-v2 session to a real mksh process: stdout and stderr become packets, stdin packets go to the
    /// process, close-stdin closes its stdin, and its exit code becomes the exit packet. The test hook runs just before
    /// the ready line is passed on. Afterwards the simulated box takes the app's state from the stub files.
    /// </summary>
    private async Task RunInRealShellAsync(PipeEnd server, FakeTransport transport, string text, RealShell real)
    {
        using var p = System.Diagnostics.Process.Start(real.StartInfo(text))!;
        var stdinDone = Task.Run(async () =>
        {
            var header = new byte[5];
            try
            {
                while (await ReadExactAsync(server, header))
                {
                    var len = BitConverter.ToInt32(header, 1);
                    var payload = new byte[len];
                    if (len > 0 && !await ReadExactAsync(server, payload)) break;
                    if ((ShellPacketId)header[0] == ShellPacketId.CloseStdin) break;
                    if ((ShellPacketId)header[0] != ShellPacketId.Stdin) continue;
                    var answer = Encoding.ASCII.GetString(payload);
                    lock (_gate) GuardAnswers.Add(answer.TrimEnd('\n'));
                    await p.StandardInput.BaseStream.WriteAsync(payload);
                    await p.StandardInput.BaseStream.FlushAsync();
                }
            }
            catch (Exception) { /* connection dropped */ }
            try { p.StandardInput.Close(); } catch (IOException) { }
        });
        var errTask = p.StandardError.ReadToEndAsync();
        var buffer = new byte[4096];
        var line = new StringBuilder();
        var hooked = false;
        var dropped = false;
        while (true)
        {
            var n = await p.StandardOutput.BaseStream.ReadAsync(buffer);
            if (n == 0) break;
            var chunk = buffer.AsSpan(0, n).ToArray();
            if (!hooked)
            {
                line.Append(Encoding.ASCII.GetString(chunk));
                if (line.ToString().Contains("\nDD_READY_", StringComparison.Ordinal)) { hooked = true; WhileWaitingForCommit?.Invoke(transport); }
            }
            if (Encoding.ASCII.GetString(chunk).Contains("DD_POST_", StringComparison.Ordinal)) AfterGuardedChange?.Invoke(transport);
            if (Fault == FakeFault.DropAfterChange && Encoding.ASCII.GetString(chunk).Contains("DD_POST_", StringComparison.Ordinal)) { dropped = true; server.Dispose(); }
            if (!dropped) await WritePacketsAsync(server, ShellPacketId.Stdout, chunk);
        }
        await p.WaitForExitAsync();
        var err = await errTask;
        LastRealExit = p.ExitCode;
        lock (_gate)
            transport.Device = transport.Device with
            {
                Packages = transport.Device.Packages.Select(x => real.TryApp(x.PackageId) is var (en, v)
                    ? x with { State = (EnabledState)en, VersionCode = v } : x).ToList(),
            };
        if (!dropped)
        {
            if (err.Length > 0) await server.WriteAsync(ShellV2.Encode(ShellPacketId.Stderr, Encoding.UTF8.GetBytes(err)));
            await server.WriteAsync(ShellV2.Encode(ShellPacketId.Exit, [(byte)p.ExitCode]));
            server.CloseOutput();
        }
        await Task.WhenAny(stdinDone, Task.Delay(1000));
    }

    /// <summary>The real shell's exit code in the last bridged session.</summary>
    public int? LastRealExit { get; private set; }

    /// <summary>Lets a test change the box after its re-check passed and before the change runs (the documented residual gap).</summary>
    public Action<FakeTransport>? AfterRecheck { get; set; }

    private static readonly System.Text.RegularExpressions.Regex KeyLine = new(@"^ *(versionCode|codePath|pkgFlags|firstInstallTime|lastUpdateTime)=|^ *User 0: ");

    /// <summary>What the template's function k prints for one package capture: its stable lines and the three role settings.</summary>
    private static string Key(FakeTransport t, SimulatedDevice d, string dump, string tag) =>
        string.Concat(dump.Split('\n').Where(l => KeyLine.IsMatch(l)).Select(l => l + "\n")) +
        $"DD_IME_{tag}\n{t.InputMethod}\nDD_A11Y_{tag}\nnull\nDD_HOME_{tag}\n" + SyntheticOutput.Render(d, new ReadRequest.HomeActivity(0)).Stdout +
        $"DD_PKGS_{tag}\n" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
            SyntheticOutput.Render(d, new ReadRequest.ListPackages(0, PackageListKind.All)).Stdout.TrimEnd('\n') + "\n"))) + "  -\n";

    /// <summary>"printf '%s\n' "$(cmd)"": the output with trailing newlines removed, then one.</summary>
    private static string Captured(string output) => output.TrimEnd('\n') + "\n";

    /// <summary>When set, Android refuses the change with this message on stderr and exit 1, changing nothing.</summary>
    public string? RefuseChange { get; set; }

    /// <summary>When set, printed on stderr at the end of a committed session (DD-116).</summary>
    public string? StderrAfterCommit { get; set; }

    /// <summary>When set, the listing reports the app this many times (DD-116).</summary>
    public int? ListedMatches { get; set; }

    /// <summary>Counts the package captures a session made (DD-113: exactly one before the ready line).</summary>
    public int GuardedDumps { get; private set; }

    /// <summary>
    /// Emulates the guarded session (template v3): identity, firmware and boot check; ONE package capture printed as the
    /// state, its key and the role settings, then the ready line; one complete stdin line; on the exact COMMIT line the
    /// identity check again (REGUARD if it fails), a new capture and key comparison (STALE if different), then the change,
    /// the read-back and the listing, each with its exit code. Faults drop the connection before or after applying.
    /// </summary>
    private async Task RunGuardedSessionAsync(PipeEnd server, FakeTransport transport, string text)
    {
        BeforeGuardedChange?.Invoke(transport);
        var m = System.Text.RegularExpressions.Regex.Match(text,
            @"salt=(?<salt>[0-9a-f]{64})\|.*\$\{d%% \*\}"" = ""(?<digest>[0-9a-f]{64})"" \] && \[ ""\$\(getprop ro\.build\.fingerprint\)"" = ""(?<fp>[^""]+)"" \] && \[ ""\$\(cat /proc/sys/kernel/random/boot_id\)"" = ""(?<boot>[^""]+)"" \]; \}; " +
            @"k\(\)\{ .*echo DD_IME_(?<t>[0-9a-f]{16});.*s0=\$\(dumpsys package (?<pkg>[A-Za-z0-9_.]+)\).*""COMMIT (?<nonce>[0-9a-f]{32})"".*echo DD_GO_\k<t>; pm (?<verb>[a-z-]+) --user (?<u>\d+) ");
        if (!m.Success) { await WriteShellAsync(server, new ReadOutput(ShellOutcome.Exited, "", "sh: syntax error\n", 2, null)); return; }
        var pkg = m.Groups["pkg"].Value;
        var tag = m.Groups["t"].Value;
        bool G(SimulatedDevice dev) =>
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
                ShellCommand.IdentityPreimage(m.Groups["salt"].Value, int.Parse(m.Groups["u"].Value, System.Globalization.CultureInfo.InvariantCulture), SyntheticOutput.SyntheticAndroidId(dev)))))
            == m.Groups["digest"].Value && dev.Fingerprint == m.Groups["fp"].Value && dev.BootId == m.Groups["boot"].Value;
        string Dump(SimulatedDevice dev) { GuardedDumps++; return Captured(SyntheticOutput.Render(dev, new ReadRequest.DumpPackage(pkg)).Stdout); }
        SimulatedDevice d;
        lock (_gate) d = transport.Device;
        if (!G(d))
        {
            await WriteShellAsync(server, new ReadOutput(ShellOutcome.Exited, $"DD_GUARD_MISMATCH_{tag}\n", "", 3, null));
            return;
        }
        var s0 = Dump(d);
        var key0 = Key(transport, d, s0, tag);
        var shown = $"DD_STATE_{tag}\n" + s0 + $"DD_STATE_END_{tag} 0\nDD_KEY_{tag} 0\n" + key0;
        await WritePacketsAsync(server, ShellPacketId.Stdout, Encoding.UTF8.GetBytes(shown));
        WhileWaitingForCommit?.Invoke(transport);
        await WritePacketsAsync(server, ShellPacketId.Stdout, Encoding.UTF8.GetBytes($"DD_READY_{tag}\n"));
        var (answer, complete) = await ReadStdinLineAsync(server);
        lock (_gate) GuardAnswers.Add(answer);
        if (!complete || answer != "COMMIT " + m.Groups["nonce"].Value)
        {
            await FinishAsync(server, $"DD_ABORTED_{tag}\n", "", 5);
            return;
        }
        lock (_gate) d = transport.Device;
        if (!G(d))
        {
            await FinishAsync(server, $"DD_REGUARD_{tag}\n", StderrAfterCommit ?? "", 7);
            return;
        }
        if (Key(transport, d, Dump(d), tag) != key0)
        {
            await FinishAsync(server, $"DD_STALE_{tag}\n", StderrAfterCommit ?? "", 6);
            return;
        }
        AfterRecheck?.Invoke(transport);
        await WritePacketsAsync(server, ShellPacketId.Stdout, Encoding.UTF8.GetBytes($"DD_GO_{tag}\n"));
        if (Fault == FakeFault.DropBeforeChange) { server.Dispose(); return; }
        string o, e;
        int x;
        lock (_gate)
        {
            var cur = transport.Device;
            (o, e, x) = RefuseChange is { } why ? ("", why + "\n", 1) : Change(transport, cur, m, pkg, cur.Packages.FirstOrDefault(p => p.PackageId == pkg));
        }
        AfterGuardedChange?.Invoke(transport);
        if (Fault == FakeFault.DropAfterChange) { server.Dispose(); return; }
        SimulatedDevice now;
        lock (_gate) now = transport.Device;
        var list = SyntheticOutput.Render(now, new ReadRequest.ListPackages(0, PackageListKind.All)).Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var tail = o + $"DD_POST_{tag} {x}\nDD_AFTER_{tag}\n" + SyntheticOutput.Render(now, new ReadRequest.DumpPackage(pkg)).Stdout +
                   $"DD_AFTER_END_{tag} 0\nDD_LISTED_{tag} 0 {list.Length} {ListedMatches ?? list.Count(l => l == "package:" + pkg)}\nDD_END_{tag}\n";
        await FinishAsync(server, tail, e + (StderrAfterCommit ?? ""), 0);
    }

    private static async Task WritePacketsAsync(PipeEnd s, ShellPacketId id, byte[] data)
    {
        for (var i = 0; i < data.Length; i += 97)
            await s.WriteAsync(ShellV2.Encode(id, data.AsSpan(i, Math.Min(97, data.Length - i))));
    }

    private static async Task FinishAsync(PipeEnd s, string stdout, string stderr, int exit)
    {
        await WritePacketsAsync(s, ShellPacketId.Stdout, Encoding.UTF8.GetBytes(stdout));
        if (stderr.Length > 0) await s.WriteAsync(ShellV2.Encode(ShellPacketId.Stderr, Encoding.UTF8.GetBytes(stderr)));
        await s.WriteAsync(ShellV2.Encode(ShellPacketId.Exit, [(byte)exit]));
        s.CloseOutput();
    }

    /// <summary>Reads shell-v2 stdin packets until a newline (complete) or close-stdin / end of input (incomplete).</summary>
    private static async Task<(string Line, bool Complete)> ReadStdinLineAsync(Stream s)
    {
        var line = new List<byte>();
        var header = new byte[5];
        while (true)
        {
            if (!await ReadExactAsync(s, header)) return (Encoding.ASCII.GetString(line.ToArray()), false);
            var len = BitConverter.ToInt32(header, 1);
            var payload = new byte[len];
            if (len > 0 && !await ReadExactAsync(s, payload)) return ("", false);
            if ((ShellPacketId)header[0] == ShellPacketId.CloseStdin) return (Encoding.ASCII.GetString(line.ToArray()), false);
            if ((ShellPacketId)header[0] != ShellPacketId.Stdin) continue;
            foreach (var b2 in payload)
            {
                if (b2 == (byte)'\n') return (Encoding.ASCII.GetString(line.ToArray()), true);
                line.Add(b2);
            }
        }
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(read));
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static (string Out, string Err, int Exit) Change(FakeTransport transport, SimulatedDevice d, System.Text.RegularExpressions.Match m, string pkg, SimulatedPackage? target)
    {
        if (target is null) return ("", $"Unknown package: {pkg}\n", 1);
        var (state, word) = m.Groups["verb"].Value switch
        {
            "disable-user" => (EnabledState.DisabledUser, "disabled-user"),
            "enable" => (EnabledState.Enabled, "enabled"),
            _ => (EnabledState.Default, "default"),
        };
        transport.Device = d with { Packages = d.Packages.Select(p => p.PackageId == pkg ? p with { State = state } : p).ToList() };
        return ($"Package {pkg} new state: {word}\n", "", 0);
    }

    private async Task WriteShellAsync(PipeEnd s, ReadOutput output)
    {
        var stdout = Encoding.UTF8.GetBytes(output.Stdout);
        var stderr = Encoding.UTF8.GetBytes(output.Stderr);
        switch (Fault)
        {
            case FakeFault.CloseMidHeader:
                await s.WriteAsync(ShellV2.Encode(ShellPacketId.Stdout, stdout).AsMemory(0, 3));
                s.Dispose();
                return;
            case FakeFault.CloseMidBody:
                var packet = ShellV2.Encode(ShellPacketId.Stdout, stdout);
                await s.WriteAsync(packet.AsMemory(0, Math.Max(ShellV2.HeaderSize + 1, packet.Length / 2)));
                s.Dispose();
                return;
            case FakeFault.WrongPacketId:
                await s.WriteAsync(ShellV2.Encode(ShellPacketId.Stdin, stdout));
                s.Dispose();
                return;
            case FakeFault.OversizeLength:
                await s.WriteAsync(new byte[] { 1, 0xFF, 0xFF, 0xFF, 0x7F });
                s.Dispose();
                return;
        }

        for (var i = 0; i < stdout.Length; i += 97)
            await s.WriteAsync(ShellV2.Encode(ShellPacketId.Stdout, stdout.AsSpan(i, Math.Min(97, stdout.Length - i))));
        if (stderr.Length > 0) await s.WriteAsync(ShellV2.Encode(ShellPacketId.Stderr, stderr));
        if (Fault == FakeFault.HangAfterStdout) return; // stream left open, no exit
        if (Fault != FakeFault.NoExitPacket) await s.WriteAsync(ShellV2.Encode(ShellPacketId.Exit, [(byte)(output.ExitCode ?? 0)]));
        if (Fault == FakeFault.BytesAfterExit) await s.WriteAsync(ShellV2.Encode(ShellPacketId.Stdout, "late"u8));
        s.CloseOutput();
    }

    private static async Task Fail(PipeEnd s, string reason)
    {
        var r = Encoding.UTF8.GetBytes(reason);
        await s.WriteAsync(Encoding.ASCII.GetBytes("FAIL" + r.Length.ToString("x4")));
        await s.WriteAsync(r);
        s.CloseOutput();
    }

    private static async Task<string?> ReadRequestAsync(Stream s)
    {
        var header = new byte[4];
        var read = 0;
        while (read < 4)
        {
            var n = await s.ReadAsync(header.AsMemory(read));
            if (n == 0) return null;
            read += n;
        }
        int length;
        try { length = SmartSocket.ParseHexLength(header); }
        catch (AdbProtocolException) { s.Dispose(); return null; }
        if (length == 0 || length > SmartSocket.MaxServiceBytes) { s.Dispose(); return null; }
        var body = new byte[length];
        read = 0;
        while (read < length)
        {
            var n = await s.ReadAsync(body.AsMemory(read));
            if (n == 0) return null;
            read += n;
        }
        if (body.Any(b => b < 0x20 || b > 0x7E)) { s.Dispose(); return null; }
        return Encoding.ASCII.GetString(body);
    }

    private void PushTrackers()
    {
        foreach (var t in _trackers.ToList()) PushTracker(t);
    }

    private void PushTracker(PipeEnd t)
    {
        var devices = _transports.Values.Select(x => new TrackedDevice(x.Serial,
            x.Online ? AdbConnectionState.Device : AdbConnectionState.Offline, x.Device.Model, AdbConnectionType.Socket, x.Id));
        var payload = DevicesProto.Encode(devices);
        try
        {
            t.WriteAsync(Encoding.ASCII.GetBytes(payload.Length.ToString("x4")).Concat(payload).ToArray()).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            _trackers.Remove(t);
        }
    }
}

/// <summary>TEST-ONLY executor that runs registered reads through the real AdbSession against the fake server.</summary>
public sealed class FakeAdbReadExecutor(FakeAdbServer server, long transportId) : IReadExecutor
{
    public int Connections { get; private set; }

    public async Task<ReadOutput> ExecuteAsync(ShellCommand command, CancellationToken ct)
    {
        ReadRegistry.Recognise(command);
        Connections++;
        await using var session = new AdbSession(server.Connect());
        var status = await session.SelectTransportAsync(transportId, ct);
        if (status is SmartSocketStatus.Fail f) return new ReadOutput(ShellOutcome.ProtocolError, "", "", null, f.Reason);
        var result = await session.RunShellAsync(command, ShellLimits.ReadDefault, ct);
        return new ReadOutput(result.Outcome, Encoding.UTF8.GetString(result.Stdout), Encoding.UTF8.GetString(result.Stderr), result.ExitCode, result.Error);
    }
}
