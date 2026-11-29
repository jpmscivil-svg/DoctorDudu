using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using DoctorDudu.Domain;

namespace DoctorDudu.Tests;

/// <summary>T15 artifact audit for the G1 build: no live transport, no write program, no network in shipped assemblies.</summary>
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
    ];

    private static readonly string[] ForbiddenTypes =
    [
        "System.Net.Sockets.Socket", "System.Net.Sockets.TcpClient", "System.Net.Sockets.TcpListener", "System.Net.Sockets.UdpClient",
        "System.Net.Sockets.NetworkStream", "System.Net.Http.HttpClient", "System.Net.Http.HttpMessageHandler", "System.Net.Http.SocketsHttpHandler",
        "System.Net.Dns", "System.Net.WebRequest", "System.Net.WebClient", "System.Diagnostics.Process", "System.Diagnostics.ProcessStartInfo",
    ];

    private static readonly string[] ForbiddenLiterals =
        ["disable-user", "default-state", "pm enable", "pm disable", "settings put", "settings delete", "pm uninstall", "pm clear", "COMMIT ", "reboot", "am force-stop", "kill-all"];

    private static MetadataReader Reader(Assembly a, out PEReader pe)
    {
        pe = new PEReader(File.OpenRead(a.Location));
        return pe.GetMetadataReader();
    }

    [Test("T15")]
    public static void G1_build_flags_say_no_writes_no_live_transport_no_fetch()
    {
        Check.False(BuildCapabilities.DeviceWritesCompiledIn, "writes");
        Check.False(BuildCapabilities.LiveTransportCompiledIn, "transport");
        Check.False(BuildCapabilities.WebFetchCompiledIn, "fetch");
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
                    foreach (var bad in ForbiddenLiterals)
                        Check.False(s.Contains(bad, StringComparison.Ordinal), $"{a.GetName().Name} contains \"{bad}\" in \"{(s.Length > 60 ? s[..60] : s)}\"");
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
        Check.False(Refs(typeof(Presentation.MainViewModel).Assembly).Contains("DoctorDudu.Transport.Adb"), "Presentation must not reference transport");
    }

    [Test("T15")]
    public static void No_shipped_type_named_like_a_writer_or_executor_exists()
    {
        foreach (var a in Shipped)
        foreach (var t in a.GetTypes())
        {
            Check.False(t.Name.Contains("Writer", StringComparison.Ordinal) && t.Namespace?.StartsWith("DoctorDudu", StringComparison.Ordinal) == true &&
                        !t.Name.Contains("Stream", StringComparison.Ordinal), $"unexpected type {t.FullName}");
            Check.False(t.Name.Contains("Guard", StringComparison.Ordinal) || t.Name.Contains("Executor", StringComparison.Ordinal) && !t.Name.Contains("Read", StringComparison.Ordinal),
                $"guard/executor type shipped: {t.FullName}");
        }
    }

    [Test("T15")]
    public static void Every_shipped_device_source_is_simulated()
    {
        var sources = Simulation.DemoFleet.CreateSources(TimeProvider.System, out _);
        Check.Equal(2, sources.Count);
        Check.True(sources.All(s => s.IsSimulated && s.Connection == ConnectionKind.Simulated), "simulated only");
    }
}
