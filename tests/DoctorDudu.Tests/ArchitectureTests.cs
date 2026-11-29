using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DoctorDudu.Domain;

namespace DoctorDudu.Tests;

/// <summary>T15 artifact audit for the G3 build: the only network code is the loopback adb client in Transport.Live; the only change commands live in Device.Write.</summary>
public static class ArchitectureTests
{
    public static readonly Assembly[] Shipped =
    [
        typeof(Domain.PackageId).Assembly,
        typeof(Transport.Adb.SmartSocket).Assembly,
        typeof(Android.Read.ReadRegistry).Assembly,
        typeof(Storage.MedicalRecordStore).Assembly,
        typeof(Knowledge.Catalogue).Assembly,
        typeof(Advisory.ClaimValidator).Assembly,
        typeof(Evidence.Fetch.UrlGate).Assembly,
        typeof(Application.Workspace).Assembly,
        typeof(Simulation.DemoFleet).Assembly,
        typeof(Presentation.MainViewModel).Assembly,
        typeof(Transport.Live.AdbHostClient).Assembly,
        typeof(Device.Write.GuardedCommand).Assembly,
        typeof(Evidence.Web.HttpEvidenceFetcher).Assembly,
        typeof(Transport.WebOS.WebOsConnector).Assembly,
        typeof(AdbHost.OwnedAdbServer).Assembly,
    ];

    private static readonly Assembly WebOs = typeof(Transport.WebOS.WebOsConnector).Assembly;

    /// <summary>The LG module may open WebSockets to a TV on the home network, and nothing else.</summary>
    private static readonly string[] WebOsAllowedTypes = ["System.Net.WebSockets.ClientWebSocket", "System.Net.WebSockets.ClientWebSocketOptions"];

    private static readonly Assembly Web = typeof(Evidence.Web.HttpEvidenceFetcher).Assembly;

    /// <summary>The internet types the evidence fetcher may use; nothing else may use them.</summary>
    private static readonly string[] WebAllowedTypes =
        ["System.Net.Http.HttpClient", "System.Net.Http.HttpMessageHandler", "System.Net.Http.SocketsHttpHandler", "System.Net.Dns",
         "System.Net.Sockets.Socket", "System.Net.Sockets.NetworkStream"];

    private static readonly Assembly Write = typeof(Device.Write.GuardedCommand).Assembly;

    /// <summary>
    /// Change verbs that exist only in the write module. "am force-stop" is there only as part of the one
    /// keep-out-of-the-background template (owner request: keep an app out of memory until it is opened).
    /// </summary>
    // The write module holds the change verbs and the host COMMIT line of the guarded session (v0.4 protocol, DD-082).
    private static readonly string[] WriteOnlyLiterals = ["disable-user", "default-state", "COMMIT "];

    private static readonly Assembly Live = typeof(Transport.Live.AdbHostClient).Assembly;

    /// <summary>
    /// The only network types the live transport may use: a client connection to the local adb server (Socket only to
    /// read that connection's own local port for the exact-tuple check, DD-102).
    /// </summary>
    private static readonly string[] LiveAllowedTypes = ["System.Net.Sockets.TcpClient", "System.Net.Sockets.NetworkStream", "System.Net.Sockets.Socket"];

    private static readonly Assembly Host = typeof(AdbHost.OwnedAdbServer).Assembly;

    /// <summary>The one place that may start a program: the owned adb server (GPT 23 permitted this narrow exception).</summary>
    private static readonly string[] HostAllowedTypes = ["System.Diagnostics.Process", "System.Diagnostics.ProcessStartInfo"];

    private static readonly string[] ForbiddenTypes =
    [
        "System.Net.Sockets.Socket", "System.Net.Sockets.TcpClient", "System.Net.Sockets.TcpListener", "System.Net.Sockets.UdpClient",
        "System.Net.Sockets.NetworkStream", "System.Net.Http.HttpClient", "System.Net.Http.HttpMessageHandler", "System.Net.Http.SocketsHttpHandler",
        "System.Net.Dns", "System.Net.WebRequest", "System.Net.WebClient", "System.Diagnostics.Process", "System.Diagnostics.ProcessStartInfo",
        "System.Net.WebSockets.ClientWebSocket", "System.Net.WebSockets.ClientWebSocketOptions",
    ];

    private static readonly string[] ForbiddenLiterals =
        ["disable-user", "default-state", "pm enable", "pm disable", "settings put", "settings delete", "pm uninstall", "pm clear", "COMMIT ", "reboot", "am force-stop", "kill-all"];

    private static MetadataReader Reader(Assembly a, out PEReader pe)
    {
        pe = new PEReader(File.OpenRead(a.Location));
        return pe.GetMetadataReader();
    }

    [Test("T15")]
    public static void G3_build_flags_say_guarded_writes_live_transport_no_fetch()
    {
        Check.True(BuildCapabilities.DeviceWritesCompiledIn, "guarded writes");
        Check.True(BuildCapabilities.LiveTransportCompiledIn, "transport");
        Check.False(BuildCapabilities.WebFetchCompiledIn, "fetch");
        Check.Equal("G3 guarded changes", BuildCapabilities.Stage);
    }

    [Test("T15")]
    public static void Shipped_assemblies_reference_no_socket_http_dns_or_process_types()
    {
        foreach (var a in Shipped)
        {
            var md = Reader(a, out var pe);
            using (pe)
            {
                foreach (var h in md.TypeReferences)
                {
                    var t = md.GetTypeReference(h);
                    var full = md.GetString(t.Namespace) + "." + md.GetString(t.Name);
                    if (a == Live && LiveAllowedTypes.Contains(full)) continue;
                    if (a == Web && WebAllowedTypes.Contains(full)) continue;
                    if (a == WebOs && WebOsAllowedTypes.Contains(full)) continue;
                    if (a == Host && HostAllowedTypes.Contains(full)) continue;
                    Check.False(ForbiddenTypes.Contains(full), $"{a.GetName().Name} references {full}");
                }
            }
        }
    }

    [Test("T15")]
    public static void Shipped_assemblies_contain_no_write_command_or_commit_literals()
    {
        foreach (var a in Shipped)
        {
            var md = Reader(a, out var pe);
            using (pe)
            {
                var handle = MetadataTokens.UserStringHandle(1);
                var heapSize = md.GetHeapSize(HeapIndex.UserString);
                while (!handle.IsNil && MetadataTokens.GetHeapOffset(handle) < heapSize)
                {
                    var s = md.GetUserString(handle);
                    foreach (var bad in ForbiddenLiterals.Where(b => a != Write || !WriteOnlyLiterals.Contains(b)))
                        Check.False(s.Contains(bad, StringComparison.Ordinal), $"{a.GetName().Name} contains \"{bad}\" in \"{(s.Length > 60 ? s[..60] : s)}\"");
                    if (a == Write)
                        foreach (var never in new[] { "clear", "disable-until-used", "suspend", "hide", "pm disable ", "pm install ", "install-create", "install-write", "--user all", " -k ", "settings put", "reboot" })
                            Check.False(s.Contains(never, StringComparison.Ordinal), $"write module contains \"{never}\"");
                    handle = md.GetNextHandle(handle);
                }
            }
        }
    }

    [Test("T15")]
    public static void Assembly_reference_rules_keep_advice_away_from_devices()
    {
        static HashSet<string> Refs(Assembly a) => a.GetReferencedAssemblies().Select(n => n.Name!).Where(n => n.StartsWith("DoctorDudu", StringComparison.Ordinal)).ToHashSet();
        Check.True(Refs(typeof(Advisory.ClaimValidator).Assembly).SetEquals(["DoctorDudu.Domain", "DoctorDudu.Knowledge"]), "Advisory refs");
        Check.True(Refs(typeof(Knowledge.Catalogue).Assembly).SetEquals(["DoctorDudu.Domain"]), "Knowledge refs");
        Check.Equal(0, Refs(typeof(Evidence.Fetch.UrlGate).Assembly).Count, "Fetch refs");
        Check.Equal(0, Refs(typeof(Transport.Adb.SmartSocket).Assembly).Count, "Transport refs");
        Check.True(Refs(typeof(Storage.MedicalRecordStore).Assembly).SetEquals(["DoctorDudu.Domain"]), "Storage refs");
        Check.False(Refs(typeof(Presentation.MainViewModel).Assembly).Overlaps(["DoctorDudu.Transport.Adb", "DoctorDudu.Transport.Live"]), "Presentation must not reference transport");
        Check.True(Refs(Live).SetEquals(["DoctorDudu.Domain", "DoctorDudu.Transport.Adb", "DoctorDudu.Android.Read", "DoctorDudu.Application"]), "Live refs");
        foreach (var a in Shipped.Where(a => a != Live && a != Write && a != Host))
            Check.False(Refs(a).Contains("DoctorDudu.Transport.Live"), $"{a.GetName().Name} must not reference the live transport");
        // The process-starting assembly knows only the live transport's check types, and nothing shipped references it but the app.
        Check.True(Refs(Host).SetEquals(["DoctorDudu.Transport.Live"]), "AdbHost refs: " + string.Join(",", Refs(Host)));
        foreach (var a in Shipped.Where(a => a != Host))
            Check.False(Refs(a).Contains("DoctorDudu.AdbHost"), $"{a.GetName().Name} must not reference the adb host");
        // Android.Read: the guarded session is parsed with the same strict read-only parser as the scans (DD-081).
        Check.True(Refs(Write).SetEquals(["DoctorDudu.Domain", "DoctorDudu.Android.Read", "DoctorDudu.Transport.Adb", "DoctorDudu.Transport.Live", "DoctorDudu.Application"]),
            "Write refs: " + string.Join(",", Refs(Write)));
        Check.True(Refs(Web).SetEquals(["DoctorDudu.Evidence.Fetch"]), "the web fetcher knows nothing about boxes, storage or changes");
        foreach (var a in Shipped.Where(a => a != Web))
            Check.False(Refs(a).Contains("DoctorDudu.Evidence.Web"), $"{a.GetName().Name} must not reference the web fetcher");
        foreach (var a in Shipped.Where(a => a != Write))
            Check.False(Refs(a).Contains("DoctorDudu.Device.Write"), $"{a.GetName().Name} must not reference the write module");
        Check.True(Refs(WebOs).SetEquals(["DoctorDudu.Application"]), "the LG module knows nothing about adb, storage or changes");
        foreach (var a in Shipped.Where(a => a != WebOs))
            Check.False(Refs(a).Contains("DoctorDudu.Transport.WebOS"), $"{a.GetName().Name} must not reference the LG module");
    }

    [Test("T15")]
    public static void LG_module_sends_only_read_requests_and_opening_settings()
    {
        var md = Reader(WebOs, out var pe);
        using (pe)
        {
            var strings = new List<string>();
            var handle = MetadataTokens.UserStringHandle(1);
            var heapSize = md.GetHeapSize(HeapIndex.UserString);
            while (!handle.IsNil && MetadataTokens.GetHeapOffset(handle) < heapSize)
            {
                strings.Add(md.GetUserString(handle));
                handle = md.GetNextHandle(handle);
            }
            var uris = strings.Where(s => s.StartsWith("ssap://", StringComparison.Ordinal)).ToHashSet();
            Check.True(uris.SetEquals(Transport.WebOS.WebOsProtocol.Allowed.Keys), "ssap requests: " + string.Join(", ", uris));
            foreach (var bad in new[] { "luna://", "turnOff", "createAlert", "setSystemSettings", "setConfigs", "CONTROL_", "WRITE_", "installApp", "removeApp", "uninstall" })
                Check.False(strings.Any(s => s.Contains(bad, StringComparison.Ordinal)), "LG module contains " + bad);
            Check.False(strings.Any(s => System.Text.RegularExpressions.Regex.IsMatch(s, @"\d+\.\d+\.\d+\.\d+")), "no IP literal in the LG module");
        }
        Check.True(Transport.WebOS.WebOsProtocol.Permissions.All(p => p.StartsWith("READ_", StringComparison.Ordinal) || p == "LAUNCH"), "read permissions plus LAUNCH");
        Check.Throws<ArgumentException>(() => Transport.WebOS.WebOsProtocol.Request("x", "ssap://system/turnOff"));
    }

    [Test("T15")]
    public static void No_shipped_type_named_like_a_writer_or_executor_exists()
    {
        foreach (var a in Shipped.Where(a => a != Write))
        foreach (var t in a.GetTypes())
        {
            Check.False(t.Name.Contains("Writer", StringComparison.Ordinal) && t.Namespace?.StartsWith("DoctorDudu", StringComparison.Ordinal) == true &&
                        !t.Name.Contains("Stream", StringComparison.Ordinal), $"unexpected type {t.FullName}");
            Check.False(t.Name.Contains("Guard", StringComparison.Ordinal) || t.Name.Contains("Executor", StringComparison.Ordinal) && !t.Name.Contains("Read", StringComparison.Ordinal),
                $"guard/executor type shipped: {t.FullName}");
        }
    }

    [Test("T15")]
    public static void Device_sources_are_only_the_demo_boxes_and_the_live_read_only_source()
    {
        var sources = Shipped.SelectMany(a => a.GetTypes()).Where(t => typeof(Application.IDeviceSource).IsAssignableFrom(t) && !t.IsInterface).ToList();
        Check.True(sources.All(t => t.Assembly == typeof(Simulation.DemoFleet).Assembly || t == typeof(Transport.Live.LiveDeviceSource)),
            "unexpected device source: " + string.Join(", ", sources.Select(t => t.FullName)));
        var demo = Simulation.DemoFleet.CreateSources(TimeProvider.System, out _);
        Check.True(demo.All(s => s.IsSimulated && s.Connection == ConnectionKind.Simulated), "demo is simulated");
    }

    [Test("T15")]
    public static void Live_transport_talks_only_to_the_local_adb_server_with_allowed_host_services()
    {
        Check.Equal(5038, Transport.Live.AdbHostClient.OwnServerPort, "Doctor Dudu's own adb server, never the shared default");
        Check.Throws<ArgumentException>(() => Transport.Live.AdbHostClient.Loopback(new Transport.Live.WindowsAdbServerCheck("adb.exe", () => null), 5037));
        var md = Reader(Live, out var pe);
        using (pe)
        {
            var strings = new List<string>();
            var handle = MetadataTokens.UserStringHandle(1);
            var heapSize = md.GetHeapSize(HeapIndex.UserString);
            while (!handle.IsNil && MetadataTokens.GetHeapOffset(handle) < heapSize)
            {
                strings.Add(md.GetUserString(handle));
                handle = md.GetNextHandle(handle);
            }
            var hostServices = strings.Where(s => s.StartsWith("host", StringComparison.Ordinal) && s.Contains(':', StringComparison.Ordinal)).ToList();
            Check.True(hostServices.All(s => s is "host:devices-l" or "host:connect:" or "host:kill"), "host services: " + string.Join(", ", hostServices));
            Check.False(strings.Any(s => System.Text.RegularExpressions.Regex.IsMatch(s, @"\d+\.\d+\.\d+\.\d+")), "no IP literal in the live transport");
            Check.False(strings.Any(s => s.Contains("ADB_SERVER_SOCKET", StringComparison.Ordinal) || (s.Contains("kill", StringComparison.Ordinal) && s != "host:kill") ||
                                         s.Contains("tcpip", StringComparison.Ordinal) || s.Contains("root", StringComparison.Ordinal)), "no server-control services");
        }
    }
}
