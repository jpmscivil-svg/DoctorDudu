using System.Net;
using System.Net.Sockets;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Tests;

/// <summary>
/// DD-080 on real Windows (the CI Windows job): the listener and the server side of each connection are checked
/// against the expected program before anything is sent. On Linux the check refuses everything, which is tested too.
/// </summary>
public static class WindowsAdbTests
{
    [Test("DD-080")]
    public static async Task The_listener_and_the_connected_peer_must_be_the_expected_program()
    {
        var self = Environment.ProcessPath!;
        if (!OperatingSystem.IsWindows())
        {
            Check.Contains("only be checked on Windows", new WindowsAdbServerCheck(self).Problem(5038) ?? "");
            return;
        }
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var right = new WindowsAdbServerCheck(self);
            Check.Equal(null, right.Problem(port), "our own listener is the expected program");
            Check.Contains("Another program", new WindowsAdbServerCheck(Path.Combine(Path.GetTempPath(), "adb.exe")).Problem(port) ?? "", "a different program on the port");

            using var client = new TcpClient(AddressFamily.InterNetwork);
            var accept = listener.AcceptTcpClientAsync();
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var served = await accept;
            Check.Equal(null, right.VerifyConnection(port), "the server side of this very connection is ours");
            Check.Equal(null, right.VerifyConnection(port), "same process and start time: same session");
            Check.Contains("Another program", new WindowsAdbServerCheck(Path.Combine(Path.GetTempPath(), "adb.exe")).VerifyConnection(port) ?? "", "peer is not the expected program");
        }
        finally
        {
            listener.Stop();
        }
        // Nothing listening any more.
        var freePort = ((IPEndPoint)listener.LocalEndpoint).Port;
        Check.Contains("not running", new WindowsAdbServerCheck(self).Problem(freePort) ?? "");
    }

    [Test("DD-080")]
    public static async Task A_server_whose_check_fails_after_connecting_gets_no_bytes()
    {
        var server = new Fakes.FakeAdbServer();
        IAdbServerCheck check = new FailAfterConnect();
        // The same order as the real loopback client: connect, verify the peer, only then hand over the stream.
        var client = new AdbHostClient(_ => check.VerifyConnection(5038) is { } wrong
            ? throw new AdbServerNotTrustedException(wrong)
            : ValueTask.FromResult(server.Connect()));
        var result = await new LiveDiscovery(client, InstallationSecret.ForTests(new byte[64]), new MemoryEnrolment(addEverything: true)).DiscoverAsync(CancellationToken.None);
        Check.Contains("answered on Doctor Dudu's adb port", result.Problem ?? "");
        Check.Equal(0, server.ServiceLog.Count, "no service request reached the server");
    }

    private sealed class FailAfterConnect : IAdbServerCheck
    {
        public string? Problem(int port) => null;
        public string? VerifyConnection(int serverPort) => "Another program (x.exe) answered on Doctor Dudu's adb port, so nothing was sent to it.";
    }
}
