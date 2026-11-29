using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Simulation;
using DoctorDudu.Tests.Fakes;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Tests;

public static class TransportTests
{
    [Test]
    public static void SmartSocket_known_vector_uses_byte_length_in_lowercase_hex()
    {
        Check.Equal("000chost:version", Encoding.ASCII.GetString(SmartSocket.EncodeRequest("host:version")));
        var service = new string('a', 255);
        Check.Equal("00ff", Encoding.ASCII.GetString(SmartSocket.EncodeRequest(service), 0, 4));
    }

    [Test]
    public static void SmartSocket_rejects_empty_non_ascii_control_and_overlong_requests()
    {
        Check.Throws<ArgumentException>(() => SmartSocket.EncodeRequest(""));
        Check.Throws<ArgumentException>(() => SmartSocket.EncodeRequest("host:versión"));
        Check.Throws<ArgumentException>(() => SmartSocket.EncodeRequest("host:ver\nsion"));
        Check.Throws<ArgumentException>(() => SmartSocket.EncodeRequest(new string('a', SmartSocket.MaxServiceBytes + 1)));
        Check.Throws<ArgumentOutOfRangeException>(() => SmartSocket.TransportIdService(0));
    }

    [Test]
    public static async Task SmartSocket_parses_okay_and_fail_with_framed_reason()
    {
        var okay = await SmartSocket.ReadStatusAsync(new MemoryStream("OKAY"u8.ToArray()), default);
        Check.True(okay is SmartSocketStatus.Okay, "OKAY");
        var fail = await SmartSocket.ReadStatusAsync(new MemoryStream("FAIL0010device not found"u8.ToArray()), default);
        Check.Equal("device not found", ((SmartSocketStatus.Fail)fail).Reason);
        await Check.ThrowsAsync<AdbProtocolException>(async () => await SmartSocket.ReadStatusAsync(new MemoryStream("OKEY"u8.ToArray()), default));
        await Check.ThrowsAsync<AdbProtocolException>(async () => await SmartSocket.ReadStatusAsync(new MemoryStream("FAILzz10"u8.ToArray()), default));
        await Check.ThrowsAsync<AdbProtocolException>(async () => await SmartSocket.ReadStatusAsync(new MemoryStream("FAIL0010short"u8.ToArray()), default));
    }

    [Test]
    public static void ShellV2_known_byte_vector_is_id_then_little_endian_length()
    {
        var bytes = ShellV2.Encode(ShellPacketId.Stdout, "hi"u8);
        Check.Equal("01-02-00-00-00-68-69", BitConverter.ToString(bytes));
        Check.Equal("03-01-00-00-00-00", BitConverter.ToString(ShellV2.Encode(ShellPacketId.Exit, [0])));
        Check.Equal("04-00-00-00-00", BitConverter.ToString(ShellV2.Encode(ShellPacketId.CloseStdin, [])));
    }

    [Test]
    public static void ShellV2_decoder_handles_one_byte_fragments_and_coalesced_packets()
    {
        var stream = ShellV2.Encode(ShellPacketId.Stdout, "abc"u8).Concat(ShellV2.Encode(ShellPacketId.Stderr, "e"u8))
            .Concat(ShellV2.Encode(ShellPacketId.Stdout, "def"u8)).Concat(ShellV2.Encode(ShellPacketId.Exit, [7])).ToArray();
        var fragmented = new ShellV2Decoder(1024);
        foreach (var b in stream) Check.True(fragmented.Feed([b]), "feed byte");
        Check.Equal("abcdef", Encoding.ASCII.GetString(fragmented.Stdout));
        Check.Equal("e", Encoding.ASCII.GetString(fragmented.Stderr));
        Check.Equal(7, fragmented.ExitCode);
        var whole = new ShellV2Decoder(1024);
        Check.True(whole.Feed(stream), "feed all");
        Check.Equal(7, whole.ExitCode);
    }

    [Test]
    public static void ShellV2_decoder_rejects_protocol_violations()
    {
        Bad(ShellV2.Encode(ShellPacketId.Stdin, "x"u8), "stdin id from device");
        Bad(new byte[] { 9, 0, 0, 0, 0 }, "unknown id");
        Bad(new byte[] { 3, 2, 0, 0, 0, 0, 0 }, "exit with two bytes");
        Bad(new byte[] { 1, 0xFF, 0xFF, 0xFF, 0x7F }, "oversize length");
        Bad(ShellV2.Encode(ShellPacketId.Exit, [0]).Concat(ShellV2.Encode(ShellPacketId.Exit, [0])).ToArray(), "duplicate exit");
        Bad(ShellV2.Encode(ShellPacketId.Exit, [0]).Concat(new byte[] { 1 }).ToArray(), "bytes after exit");
        var limited = new ShellV2Decoder(4);
        Check.False(limited.Feed(ShellV2.Encode(ShellPacketId.Stdout, "12345"u8)), "limit");
        Check.True(limited.LimitExceeded, "limit flag");

        static void Bad(byte[] data, string what)
        {
            var d = new ShellV2Decoder(1 << 20);
            Check.False(d.Feed(data), what);
            Check.NotNull(d.Error, what + " error");
        }
    }

    [Test]
    public static void ShellCommand_rejects_shell_metacharacters_and_hostile_text()
    {
        string[] hostile = ["getprop x; reboot", "getprop x|sh", "getprop $(id)", "getprop `id`", "getprop 'a'", "getprop \"a\"",
            "getprop x\nreboot", "getprop x\0", "getprop x && reboot", "getprop >/data/x", "getprop *", "getprop ?", "getprop \\x",
            " getprop x", "getprop x ", "", new string('a', ShellCommand.MaxLength + 1)];
        foreach (var h in hostile) Check.False(ShellCommand.IsSafe(h), "unsafe: " + h.Replace("\0", "\\0").Replace("\n", "\\n"));
        Check.True(ShellCommand.IsSafe("dumpsys package com.android.vending"), "safe read");
    }

    [Test]
    public static void Registry_builds_only_allowlisted_reads()
    {
        Check.Equal("getprop ro.product.model", ReadRegistry.Build(new ReadRequest.GetProp("ro.product.model")).Text);
        Check.Equal("pm list packages --user 0 -d", ReadRegistry.Build(new ReadRequest.ListPackages(0, PackageListKind.Disabled)).Text);
        Check.Throws<ReadDeniedException>(() => ReadRegistry.Build(new ReadRequest.GetProp("persist.sys.anything")));
        Check.Throws<ReadDeniedException>(() => ReadRegistry.Build(new ReadRequest.DumpPackage("com.x;reboot")));
        Check.Throws<ReadDeniedException>(() => ReadRegistry.Build(new ReadRequest.GetSetting(SettingsNamespace.Global, "adb_enabled", 0)));
        Check.Throws<ReadDeniedException>(() => ReadRegistry.Build(new ReadRequest.ListPackages(-1, PackageListKind.All)));
    }

    [Test]
    public static void Registry_refuses_write_commands_and_tampered_templates_even_when_characters_are_safe()
    {
        string[] writes = ["pm disable-user --user 0 com.demo.oem.analytics", "pm enable com.demo.oem.analytics",
            "pm default-state --user 0 com.demo.oem.analytics", "settings put global window_animation_scale 0",
            "pm uninstall com.demo.oem.analytics", "pm clear com.demo.oem.analytics", "reboot", "getprop  ro.product.model"];
        foreach (var w in writes)
        {
            Check.True(ShellCommand.IsSafe(w) || w.Contains("  "), "characters alone are not the defence: " + w);
            Check.False(ReadRegistry.TryRecogniseText(w, out _), "refused: " + w);
            if (ShellCommand.IsSafe(w)) Check.Throws<ReadDeniedException>(() => ReadRegistry.Recognise(new ShellCommand("getprop", w)), w);
        }
        Check.Throws<ReadDeniedException>(() => ReadRegistry.Recognise(new ShellCommand("meminfo", "getprop ro.product.model")), "template id mismatch");
    }

    [Test]
    public static void TrackDevices_proto_round_trips_and_skips_unknown_fields()
    {
        var devices = new[] { new TrackedDevice("127.0.0.1:5555", AdbConnectionState.Device, "DD-Box S", AdbConnectionType.Socket, 3) };
        var encoded = DevicesProto.Encode(devices);
        // Append an unknown field (field 15, varint) inside a second device to prove skipping.
        var decoded = DevicesProto.Decode(encoded);
        Check.Equal(1, decoded.Count);
        Check.Equal(3L, decoded[0].TransportId);
        Check.Equal(AdbConnectionState.Device, decoded[0].State);
        var withUnknown = encoded.Concat(new byte[] { 0x78, 0x01 }).ToArray();
        Check.Equal(1, DevicesProto.Decode(withUnknown).Count);
        Check.Throws<AdbProtocolException>(() => DevicesProto.Decode(new byte[] { 0x0A, 0x05, 0x01 }));
    }

    [Test("E2-sim")]
    public static void BindingWatch_invalidates_permanently_on_offline_missing_or_serial_change()
    {
        var w = new TransportBindingWatch(4, "127.0.0.1:5555");
        Check.Equal(BindingVerdict.StillValid, w.Observe([new("127.0.0.1:5555", AdbConnectionState.Device, "m", AdbConnectionType.Socket, 4)]));
        Check.Equal(BindingVerdict.Invalidated, w.Observe([new("127.0.0.1:5555", AdbConnectionState.Offline, "m", AdbConnectionType.Socket, 4)]));
        Check.Equal(BindingVerdict.Invalidated, w.Observe([new("127.0.0.1:5555", AdbConnectionState.Device, "m", AdbConnectionType.Socket, 4)]));
        var missing = new TransportBindingWatch(4, "s");
        Check.Equal(BindingVerdict.Invalidated, missing.Observe([]));
        var serial = new TransportBindingWatch(4, "s");
        Check.Equal(BindingVerdict.Invalidated, serial.Observe([new("other", AdbConnectionState.Device, "m", AdbConnectionType.Socket, 4)]));
    }

    [Test]
    public static async Task Fake_server_runs_a_registered_read_over_real_framing_with_fragmented_writes()
    {
        var server = new FakeAdbServer { FragmentWrites = true };
        var id = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        var exec = new FakeAdbReadExecutor(server, id);
        var output = await exec.ExecuteAsync(ReadRegistry.Build(new ReadRequest.GetProp("ro.build.fingerprint")), default);
        Check.Equal(ShellOutcome.Exited, output.Outcome);
        Check.Equal(DemoFleet.BoxAFingerprint + "\n", output.Stdout);
        Check.Equal("host:transport-id:" + id, server.ServiceLog[0]);
        Check.Equal("shell,v2,raw:getprop ro.build.fingerprint", server.ServiceLog[1]);
    }

    [Test]
    public static async Task Fake_server_fails_unknown_transport_and_never_selects_a_default()
    {
        var server = new FakeAdbServer();
        server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        await using var session = new AdbSession(server.Connect());
        var status = await session.SelectTransportAsync(99, default);
        Check.True(status is SmartSocketStatus.Fail, "unknown id fails");
        await using var s2 = new AdbSession(server.Connect());
        await Check.ThrowsAsync<InvalidOperationException>(async () =>
            await s2.RunShellAsync(ReadRegistry.Build(new ReadRequest.MemInfo()), ShellLimits.ReadDefault, default), "no command before selection");
    }

    [Test]
    public static async Task Fake_server_refuses_device_commands_outside_the_registry()
    {
        var server = new FakeAdbServer();
        var id = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        await using var session = new AdbSession(server.Connect());
        await session.SelectTransportAsync(id, default);
        var result = await session.RunShellAsync(new ShellCommand("raw", "pm disable-user --user 0 com.demo.oem.analytics"), ShellLimits.ReadDefault, default);
        Check.Equal(ShellOutcome.ProtocolError, result.Outcome);
        Check.Equal(1, server.RefusedDeviceCommands.Count);
    }

    [Test("E2-sim")]
    public static async Task E2_same_transport_id_reaches_a_different_device_after_tcp_reconnect()
    {
        var server = new FakeAdbServer();
        var id = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        var exec = new FakeAdbReadExecutor(server, id);
        var cmd = ReadRegistry.Build(new ReadRequest.GetProp("ro.build.fingerprint"));
        Check.Contains("PI.DEMO.A", (await exec.ExecuteAsync(cmd, default)).Stdout);
        server.GoOffline(id);
        server.ReplaceDeviceBehindTransport(id, DemoFleet.CreateBoxB());
        server.ComeBackOnline(id);
        // Same id, different device: transport ids are locators only, never identity (DD-024).
        Check.Contains("SP.DEMO.B", (await exec.ExecuteAsync(cmd, default)).Stdout);
    }

    [Test("E2-sim")]
    public static async Task E2_offline_closes_an_open_stream_and_it_is_never_reported_as_exited()
    {
        var server = new FakeAdbServer { Fault = FakeFault.HangAfterStdout };
        var id = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        await using var session = new AdbSession(server.Connect());
        await session.SelectTransportAsync(id, default);
        var run = session.RunShellAsync(ReadRegistry.Build(new ReadRequest.MemInfo()), ShellLimits.ReadDefault, default).AsTask();
        await Task.Delay(100);
        server.GoOffline(id);
        var result = await run;
        Check.Equal(ShellOutcome.EndedWithoutExit, result.Outcome);
        Check.Equal<int?>(null, result.ExitCode);
    }

    [Test("E3-sim")]
    public static void E3_server_restart_reuses_transport_ids()
    {
        var server = new FakeAdbServer();
        var first = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        server.Restart();
        var second = server.Attach(DemoFleet.CreateBoxB(), "127.0.0.1:5556");
        Check.Equal(first, second);
        Check.Equal(2, server.Generation);
    }

    [Test]
    public static async Task Fake_faults_are_reported_without_fake_success()
    {
        foreach (var (fault, expected) in new[]
        {
            (FakeFault.CloseMidHeader, ShellOutcome.EndedWithoutExit),
            (FakeFault.CloseMidBody, ShellOutcome.EndedWithoutExit),
            (FakeFault.NoExitPacket, ShellOutcome.EndedWithoutExit),
            (FakeFault.BytesAfterExit, ShellOutcome.ProtocolError),
            (FakeFault.WrongPacketId, ShellOutcome.ProtocolError),
            (FakeFault.OversizeLength, ShellOutcome.ProtocolError),
        })
        {
            var server = new FakeAdbServer { Fault = fault };
            var id = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
            var output = await new FakeAdbReadExecutor(server, id).ExecuteAsync(ReadRegistry.Build(new ReadRequest.MemInfo()), default);
            Check.Equal(expected, output.Outcome, fault.ToString());
            Check.False(output.Usable, fault + " must not be usable");
        }
    }

    [Test]
    public static async Task Fake_malformed_status_and_failed_selection_are_errors()
    {
        var bad = new FakeAdbServer { Fault = FakeFault.MalformedStatus };
        var id = bad.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        await using var s = new AdbSession(bad.Connect());
        await Check.ThrowsAsync<AdbProtocolException>(async () => await s.SelectTransportAsync(id, default));
        var failing = new FakeAdbServer { Fault = FakeFault.FailTransportSelection };
        var id2 = failing.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        var output = await new FakeAdbReadExecutor(failing, id2).ExecuteAsync(ReadRegistry.Build(new ReadRequest.MemInfo()), default);
        Check.False(output.Usable, "failed selection");
    }

    [Test]
    public static async Task Fake_track_devices_feed_invalidates_binding_when_device_goes_offline()
    {
        var server = new FakeAdbServer();
        var id = server.Attach(DemoFleet.CreateBoxA(), "127.0.0.1:5555");
        var stream = server.Connect();
        await stream.WriteAsync(SmartSocket.EncodeRequest(SmartSocket.TrackDevicesProtoBinary));
        Check.True(await SmartSocket.ReadStatusAsync(stream, default) is SmartSocketStatus.Okay, "OKAY");
        var watch = new TransportBindingWatch(id, "127.0.0.1:5555");
        Check.Equal(BindingVerdict.StillValid, watch.Observe(await ReadEvent(stream)));
        server.GoOffline(id);
        Check.Equal(BindingVerdict.Invalidated, watch.Observe(await ReadEvent(stream)));

        static async Task<IReadOnlyList<TrackedDevice>> ReadEvent(Stream s)
        {
            var len = await SmartSocket.ReadHexLengthAsync(s, default);
            var buf = new byte[len];
            var read = 0;
            while (read < len) read += await s.ReadAsync(buf.AsMemory(read));
            return DevicesProto.Decode(buf);
        }
    }

    [Test]
    public static async Task Full_snapshot_through_fake_transport_makes_zero_mutations()
    {
        var server = new FakeAdbServer();
        var device = DemoFleet.CreateBoxB();
        var before = device.Packages.Select(p => (p.PackageId, p.State)).ToList();
        var id = server.Attach(device, "127.0.0.1:5555");
        var exec = new FakeAdbReadExecutor(server, id);
        var snap = await new DeviceInspector(exec, TimeProvider.System).SnapshotAsync(0, default);
        Check.Equal(device.Packages.Count, snap.Packages.Count);
        Check.Equal(0, server.RefusedDeviceCommands.Count);
        Check.True(before.SequenceEqual(device.Packages.Select(p => (p.PackageId, p.State))), "device state unchanged");
        Check.True(server.ServiceLog.Where(s => s.StartsWith("shell", StringComparison.Ordinal))
            .All(s => ReadRegistry.TryRecogniseText(s["shell,v2,raw:".Length..], out _)), "every device command was a registered read");
        Check.Equal(server.ServiceLog.Count(s => s.StartsWith("shell", StringComparison.Ordinal)), exec.Connections, "one connection per command, no reuse");
        Check.True(exec.Connections >= 5, "several reads");
    }
}
