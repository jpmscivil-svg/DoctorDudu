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
                await RunGuardedSessionAsync(server, transport, text);
                return;
            }
            if (!ReadRegistry.TryRecogniseText(text, out var request))
            {
                lock (_gate) RefusedDeviceCommands.Add(text);
                await Fail(server, "command not permitted by fake");
                return;
            }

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

    /// <summary>Lets a test change the box between Doctor Dudu's fresh read and the guarded command (DD-064).</summary>
    public Action<FakeTransport>? BeforeGuardedChange { get; set; }
    /// <summary>Lets a test change the box between the change and Doctor Dudu's read-back.</summary>
    public Action<FakeTransport>? AfterGuardedChange { get; set; }

    /// <summary>What the host answered in each guarded session ("COMMIT nonce", "ABORT", or "" for end-of-file).</summary>
    public List<string> GuardAnswers { get; } = [];
    /// <summary>Lets a test change the box after it showed the app's state and before the host's answer arrives.</summary>
    public Action<FakeTransport>? WhileWaitingForCommit { get; set; }

    /// <summary>
    /// Emulates the two-step guarded session: identity, firmware and boot check; print the app's block and DD_READY;
    /// wait for one stdin line; only on the exact COMMIT line apply the change, then print DD_POST, the block again
    /// and the listing count. Faults drop the connection before or after applying.
    /// </summary>
    private async Task RunGuardedSessionAsync(PipeEnd server, FakeTransport transport, string text)
    {
        BeforeGuardedChange?.Invoke(transport);
        var m = System.Text.RegularExpressions.Regex.Match(text,
            @"salt=(?<salt>[0-9a-f]{64})\|.*\$\{d%% \*\}"" = ""(?<digest>[0-9a-f]{64})"" \] && \[ ""\$\(getprop ro\.build\.fingerprint\)"" = ""(?<fp>[^""]+)"" \] && \[ ""\$\(cat /proc/sys/kernel/random/boot_id\)"" = ""(?<boot>[^""]+)"" \]; " +
            @"then echo DD_STATE; dumpsys package (?<pkg>[A-Za-z0-9_.]+); echo DD_READY; read -r c; if \[ ""\$c"" = ""COMMIT (?<nonce>[0-9a-f]{32})"" \]; then " +
            @"(?:(?:pm |cmd package )(?<verb>[a-z-]+) --user (?<u>\d+) [A-Za-z0-9_.]+|(?<appops>cmd appops set) --user (?<u>\d+) [A-Za-z0-9_.]+ RUN_ANY_IN_BACKGROUND (?<mode>allow|default|ignore)); echo DD_POST");
        if (!m.Success) { await WriteShellAsync(server, new ReadOutput(ShellOutcome.Exited, "", "sh: syntax error\n", 2, null)); return; }
        var pkg = m.Groups["pkg"].Value;
        SimulatedDevice d;
        lock (_gate) d = transport.Device;
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
            ShellCommand.IdentityPreimage(m.Groups["salt"].Value, int.Parse(m.Groups["u"].Value, System.Globalization.CultureInfo.InvariantCulture), SyntheticOutput.SyntheticAndroidId(d)))));
        if (digest != m.Groups["digest"].Value || d.Fingerprint != m.Groups["fp"].Value || d.BootId != m.Groups["boot"].Value)
        {
            await WriteShellAsync(server, new ReadOutput(ShellOutcome.Exited, "DD_GUARD_MISMATCH\n", "", 3, null));
            return;
        }
        var shown = "DD_STATE\n" + SyntheticOutput.Render(d, new ReadRequest.DumpPackage(pkg)).Stdout;
        await WritePacketsAsync(server, ShellPacketId.Stdout, Encoding.UTF8.GetBytes(shown));
        WhileWaitingForCommit?.Invoke(transport);
        await WritePacketsAsync(server, ShellPacketId.Stdout, "DD_READY\n"u8.ToArray());
        var answer = await ReadStdinLineAsync(server);
        lock (_gate) GuardAnswers.Add(answer);
        if (answer != "COMMIT " + m.Groups["nonce"].Value)
        {
            await FinishAsync(server, "DD_ABORTED\n", "", 5);
            return;
        }
        if (Fault == FakeFault.DropBeforeChange) { server.Dispose(); return; }
        string o, e;
        int x;
        lock (_gate)
        {
            var cur = transport.Device;
            (o, e, x) = Change(transport, cur, m, pkg, cur.Packages.FirstOrDefault(p => p.PackageId == pkg));
        }
        AfterGuardedChange?.Invoke(transport);
        if (Fault == FakeFault.DropAfterChange) { server.Dispose(); return; }
        SimulatedDevice now;
        lock (_gate) now = transport.Device;
        var listed = SyntheticOutput.Render(now, new ReadRequest.ListPackages(0, PackageListKind.IncludingRemoved)).Stdout.Split('\n').Contains("package:" + pkg) ? "1" : "0";
        var tail = o + $"DD_POST {x}\nDD_AFTER\n" + SyntheticOutput.Render(now, new ReadRequest.DumpPackage(pkg)).Stdout + "DD_LISTED\n" + listed + "\n";
        await FinishAsync(server, tail, e, listed == "1" ? 0 : 1);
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

    /// <summary>Reads shell-v2 stdin packets until a newline or close-stdin; "" means end-of-file.</summary>
    private static async Task<string> ReadStdinLineAsync(Stream s)
    {
        var line = new List<byte>();
        var header = new byte[5];
        while (true)
        {
            if (!await ReadExactAsync(s, header)) return Encoding.ASCII.GetString(line.ToArray());
            var len = BitConverter.ToInt32(header, 1);
            var payload = new byte[len];
            if (len > 0 && !await ReadExactAsync(s, payload)) return "";
            if ((ShellPacketId)header[0] == ShellPacketId.CloseStdin) return Encoding.ASCII.GetString(line.ToArray()).TrimEnd('\n');
            if ((ShellPacketId)header[0] != ShellPacketId.Stdin) continue;
            foreach (var b in payload)
            {
                if (b == (byte)'\n') return Encoding.ASCII.GetString(line.ToArray());
                line.Add(b);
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
        if (m.Groups["appops"].Success)
        {
            var blocked = new HashSet<string>(d.BackgroundBlocked, StringComparer.Ordinal);
            if (m.Groups["mode"].Value == "ignore") blocked.Add(pkg); else blocked.Remove(pkg);
            transport.Device = d with { BackgroundBlocked = blocked };
            return ("", "", 0);
        }
        switch (m.Groups["verb"].Value)
        {
            case "uninstall":
                transport.Device = d with
                {
                    // A built-in app stays on the system image (installed=false); an app you installed is gone.
                    Packages = target!.IsSystem
                        ? d.Packages.Select(p => p.PackageId == pkg ? p with { Installed = false } : p).ToList()
                        : d.Packages.Where(p => p.PackageId != pkg).ToList(),
                };
                return ("Success\n", "", 0);
            case "install-existing":
                if (target is null || !target.IsSystem) return ($"android.content.pm.PackageManager$NameNotFoundException: Package {pkg} doesn't exist\n", "", 1);
                transport.Device = d with { Packages = d.Packages.Select(p => p.PackageId == pkg ? p with { Installed = true, State = EnabledState.Default } : p).ToList() };
                return ($"Package {pkg} installed for user: 0\n", "", 0);
        }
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
