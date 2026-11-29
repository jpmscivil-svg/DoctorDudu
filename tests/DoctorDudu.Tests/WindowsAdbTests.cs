using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DoctorDudu.AdbHost;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Tests;

/// <summary>
/// G4c lab L1 (DD-101/102) on real Windows (the CI Windows job, with Google's platform-tools from the runner's
/// Android SDK). Doctor Dudu verifies the adb files before running anything, starts adb as its own child in a job
/// object, binds every connection to that child by its exact ports, never stops anything it did not start, and the
/// child dies with its owner. On Linux these report SKIP (not PASS); the parts that need no Windows run everywhere.
/// </summary>
public static class WindowsAdbTests
{
    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new SkipException("needs Windows (the CI Windows job runs it)");
    }

    /// <summary>Google's platform-tools on this machine (the GitHub Windows image has the Android SDK), or skip.</summary>
    private static string PlatformTools()
    {
        foreach (var root in new[] { Environment.GetEnvironmentVariable("ANDROID_HOME"), Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"), @"C:\Android\android-sdk" })
            if (root is not null && File.Exists(Path.Combine(root, "platform-tools", "adb.exe"))) return Path.Combine(root, "platform-tools");
        throw new SkipException("Google's platform-tools are not installed here");
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static AdbOwner Self() =>
        new((uint)Environment.ProcessId, WindowsAdbServerCheck.CreationTime((uint)Environment.ProcessId) ?? 0, () => true);

    [Test("L1")]
    public static void Off_Windows_the_check_refuses_everything()
    {
        if (OperatingSystem.IsWindows()) throw new SkipException("this is the non-Windows case");
        var check = new WindowsAdbServerCheck("adb.exe", Self);
        Check.Contains("only be checked on Windows", check.Problem(5038) ?? "");
        Check.Contains("only be checked on Windows", check.VerifyConnection(5038, 50000) ?? "");
        Check.Contains("only be started on Windows", OwnedAdbServer.Start(null!, 5038, TimeSpan.Zero) is var (s, why) && s is null ? why ?? "" : "");
    }

    [Test("L1")]
    public static void Files_are_checked_before_anything_runs()
    {
        using var dir = new TempDir();
        static string? Google(string _, FileStream __) => "CN=Google LLC, O=Google LLC, L=Mountain View, S=California, C=US";
        Check.Contains("missing", AdbToolset.Open(dir.Path, Google).Problem ?? "", "no files");
        foreach (var f in AdbToolset.Files) File.WriteAllText(dir.File(f), "synthetic " + f);
        var (ok, _) = AdbToolset.Open(dir.Path, Google);
        Check.NotNull(ok, "all three, signed");
        Check.Equal(3, ok!.Pin.Split(';').Length, "the pin covers all three files");
        var pin = ok.Pin;
        ok.Dispose();
        Check.Contains("signature from Google", AdbToolset.Open(dir.Path, (_, _) => null).Problem ?? "", "unsigned");
        Check.Contains("signature from Google", AdbToolset.Open(dir.Path, (_, _) => "CN=Someone Else, O=Other Ltd").Problem ?? "", "signed by someone else");
        File.WriteAllText(dir.File("AdbWinApi.dll"), "changed");
        using (var changed = AdbToolset.Open(dir.Path, Google).Toolset)
            Check.True(changed is not null && changed.Pin != pin, "a changed DLL changes the pin (the owner is asked again)");
        File.Delete(dir.File("AdbWinUsbApi.dll"));
        Check.Contains("AdbWinUsbApi.dll is missing", AdbToolset.Open(dir.Path, Google).Problem ?? "");
        // The environment adb gets is built from scratch.
        var env = OwnedAdbServer.Environment(n => n switch { "SystemRoot" => @"C:\Windows", "USERPROFILE" => @"C:\Users\x", "ADB_SERVER_SOCKET" => "tcp:evil:1", "ANDROID_SERIAL" => "x", "ADB_VENDOR_KEYS" => "k", _ => null });
        Check.Equal("0", env["ADB_USB"]);
        Check.Equal("0", env["ADB_MDNS"]);
        Check.Equal("0", env["ADB_EMU"]);
        Check.False(env.ContainsKey("ADB_SERVER_SOCKET") || env.ContainsKey("ANDROID_SERIAL") || env.ContainsKey("ADB_VENDOR_KEYS"), "nothing inherited that could redirect adb");
        Check.Equal(@"C:\Windows\System32", env["PATH"]);
    }

    [Test("L1")]
    public static void A_program_not_signed_by_Google_is_never_run()
    {
        RequireWindows();
        using var dir = new TempDir();
        // A real Windows program renamed adb.exe (signed by Microsoft, not Google) with a sentinel-writing script beside it.
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), dir.File("adb.exe"));
        foreach (var f in new[] { "AdbWinApi.dll", "AdbWinUsbApi.dll" }) File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), dir.File(f));
        var (toolset, problem) = AdbToolset.Open(dir.Path);
        Check.Equal(null, toolset, "refused");
        Check.Contains("signature from Google", problem ?? "");
    }

    [Test("L1")]
    public static void Google_adb_is_verified_while_held_and_cannot_be_replaced()
    {
        RequireWindows();
        var tools = PlatformTools();
        using var dir = new TempDir();
        foreach (var f in AdbToolset.Files) File.Copy(Path.Combine(tools, f), dir.File(f));
        var (toolset, problem) = AdbToolset.Open(dir.Path);
        Check.NotNull(toolset, "Google's own adb passes: " + problem);
        using (toolset)
        {
            Check.Contains("Google LLC", toolset!.Publisher ?? "");
            Check.Throws<IOException>(() => File.WriteAllText(dir.File("adb.exe"), "swapped"), "cannot be overwritten while held");
            Check.Throws<IOException>(() => File.Move(dir.File("AdbWinApi.dll"), dir.File("moved.dll")), "cannot be renamed while held");
        }
    }

    [Test("L1")]
    public static async Task Doctor_Dudu_starts_and_owns_its_adb_and_binds_each_connection_to_it()
    {
        RequireWindows();
        var tools = PlatformTools();
        var port = FreePort();
        var (toolset, problem) = AdbToolset.Open(tools);
        Check.NotNull(toolset, problem ?? "");
        var (server, why) = OwnedAdbServer.Start(toolset!, port, TimeSpan.FromSeconds(15));
        Check.NotNull(server, why ?? "");
        var pid = server!.Owner.Pid;
        try
        {
            var check = new WindowsAdbServerCheck(server.AdbPath, () => server.Owner);
            Check.Equal(null, check.Problem(port), "listener: the started child, on 127.0.0.1");
            var client = AdbHostClient.Loopback(check, port);
            var devices = await client.ListDevicesAsync(CancellationToken.None);
            Check.Equal(0, devices.Count(d => !d.Serial.Contains(':', StringComparison.Ordinal)), "no USB devices, no emulators (ADB_USB=0, ADB_EMU=0)");

            // The exact tuple: a connection this process holds whose ports do not match is refused.
            using (var tcp = new TcpClient(AddressFamily.InterNetwork))
            {
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                var local = ((IPEndPoint)tcp.Client.LocalEndPoint!).Port;
                Check.Equal(null, check.VerifyConnection(port, local), "this very connection's server end is the child");
                Check.Contains("could not match", check.VerifyConnection(port, local == 65535 ? 65534 : local + 1) ?? "", "a port with no matching rows");
            }
            // A record with the right PID but the wrong start time (PID reuse) is refused.
            var stale = new WindowsAdbServerCheck(server.AdbPath, () => server.Owner with { Created = server.Owner.Created - 1 });
            Check.Contains("replaced", stale.Problem(port) ?? "");
            Check.Contains("not the verified adb", new WindowsAdbServerCheck(Path.Combine(Path.GetTempPath(), "adb.exe"), () => server.Owner).Problem(port) ?? "", "path mismatch");

            // A second start on the same port is refused, and the running child is untouched.
            var (again, _) = AdbToolset.Open(tools);
            var (second, refusal) = OwnedAdbServer.Start(again!, port, TimeSpan.FromSeconds(2));
            again!.Dispose();
            Check.Equal(null, second);
            Check.Contains("already using port", refusal ?? "");
            Check.False(Process.GetProcessById((int)pid).HasExited, "the existing server was not stopped");

            // The child stopped by someone else: every later connection is refused.
            Process.GetProcessById((int)pid).Kill();
            for (var i = 0; i < 50 && server.Owner.Running(); i++) await Task.Delay(100);
            Check.Contains("stopped", check.Problem(port) ?? "");
        }
        finally
        {
            server.Dispose();
        }
        Check.True(Exited((int)pid), "gone after Dispose");
    }

    private static bool Exited(int pid)
    {
        try { return Process.GetProcessById(pid).WaitForExit(5000); }
        catch (ArgumentException) { return true; }
    }

    [Test("L1")]
    public static async Task Foreign_and_separately_started_listeners_get_no_bytes_and_are_never_stopped()
    {
        RequireWindows();
        var tools = PlatformTools();
        // 1. Some other program listening on the port (here: this test process, a plain TCP listener).
        var foreign = new TcpListener(IPAddress.Loopback, 0);
        foreign.Start();
        var port = ((IPEndPoint)foreign.LocalEndpoint).Port;
        try
        {
            var (t, _) = AdbToolset.Open(tools);
            var (s, why) = OwnedAdbServer.Start(t!, port, TimeSpan.FromSeconds(2));
            t!.Dispose();
            Check.Equal(null, s);
            Check.Contains("already using port", why ?? "");
            var accepted = foreign.AcceptTcpClientAsync();
            Check.False(accepted.Wait(300), "the check never connected to it");
        }
        finally
        {
            foreign.Stop();
        }

        // 2. A wildcard listener (every address) is refused even if it belongs to the expected process.
        var wild = new TcpListener(IPAddress.Any, 0);
        wild.Start();
        try
        {
            var wport = ((IPEndPoint)wild.LocalEndpoint).Port;
            Check.Contains("every network address", new WindowsAdbServerCheck(Environment.ProcessPath!, Self).Problem(wport) ?? "");
        }
        finally
        {
            wild.Stop();
        }

        // 3. The genuine adb started separately (not by Doctor Dudu) on the port: refused as not ours, and left running.
        var other = FreePort();
        Run(Path.Combine(tools, "adb.exe"), "-P", other.ToString(System.Globalization.CultureInfo.InvariantCulture), "start-server");
        try
        {
            var listeners = WindowsAdbServerCheck.Listeners(other);
            Check.True(listeners is { Count: > 0 }, "the separately started adb is listening");
            var check = new WindowsAdbServerCheck(Path.Combine(tools, "adb.exe"), Self);
            Check.Contains("Another program", check.Problem(other) ?? "", "the same adb.exe, but not Doctor Dudu's child");
            var client = AdbHostClient.Loopback(check, other);
            await Check.ThrowsAsync<AdbServerNotTrustedException>(() => client.ListDevicesAsync(CancellationToken.None), "nothing sent to it");
            Check.True(WindowsAdbServerCheck.Listeners(other) is { Count: > 0 }, "and it was not stopped");
        }
        finally
        {
            Run(Path.Combine(tools, "adb.exe"), "-P", other.ToString(System.Globalization.CultureInfo.InvariantCulture), "kill-server");
        }
    }

    [Test("L1")]
    public static async Task The_child_dies_with_its_owner_even_when_the_owner_is_killed()
    {
        RequireWindows();
        var tools = PlatformTools();
        var port = FreePort();
        // A separate Doctor Dudu-like owner: this test program in its helper mode starts and holds an owned adb.
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(typeof(Runner).Assembly.Location);
        foreach (var a in new[] { "--hold-adb", tools, port.ToString(System.Globalization.CultureInfo.InvariantCulture) }) psi.ArgumentList.Add(a);
        using var owner = Process.Start(psi)!;
        var line = await owner.StandardOutput.ReadLineAsync();
        Check.True(line is not null && line.StartsWith("CHILD ", StringComparison.Ordinal), "helper started adb: " + line);
        var child = int.Parse(line![6..], System.Globalization.CultureInfo.InvariantCulture);
        Check.False(Process.GetProcessById(child).HasExited, "adb running under its owner");
        owner.Kill(); // a crash: no clean-up code runs in the owner
        Check.True(Exited(child), "the job object ended adb with its owner");
        Check.True(WindowsAdbServerCheck.Listeners(port) is { Count: 0 }, "nothing left listening");
    }

    /// <summary>Helper mode for the crash test: start and hold an owned adb, print its PID, wait to be killed.</summary>
    public static int HoldAdb(string tools, int port)
    {
        var (t, problem) = AdbToolset.Open(tools);
        if (t is null) { Console.WriteLine("FAIL " + problem); return 1; }
        var (s, why) = OwnedAdbServer.Start(t, port, TimeSpan.FromSeconds(15));
        if (s is null) { Console.WriteLine("FAIL " + why); return 1; }
        Console.WriteLine("CHILD " + s.Owner.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Console.Out.Flush();
        Thread.Sleep(TimeSpan.FromMinutes(2));
        return 0;
    }

    private static void Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit(30_000);
    }

    [Test("DD-080")]
    public static async Task A_server_whose_check_fails_after_connecting_gets_no_bytes()
    {
        var server = new Fakes.FakeAdbServer();
        IAdbServerCheck check = new FailAfterConnect();
        // The same order as the real loopback client: connect, verify the peer, only then hand over the stream.
        var client = new AdbHostClient(_ => check.VerifyConnection(5038, 50000) is { } wrong
            ? throw new AdbServerNotTrustedException(wrong)
            : ValueTask.FromResult(server.Connect()));
        var result = await new LiveDiscovery(client, InstallationSecret.ForTests(new byte[64]), new MemoryEnrolment(addEverything: true)).DiscoverAsync(CancellationToken.None);
        Check.Contains("answered on Doctor Dudu's adb port", result.Problem ?? "");
        Check.Equal(0, server.ServiceLog.Count, "no service request reached the server");
    }

    private sealed class FailAfterConnect : IAdbServerCheck
    {
        public string? Problem(int port) => null;
        public string? VerifyConnection(int serverPort, int localPort) => "Another program (x.exe) answered on Doctor Dudu's adb port, so nothing was sent to it.";
    }
}
