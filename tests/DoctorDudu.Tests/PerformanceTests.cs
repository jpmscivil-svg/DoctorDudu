using DoctorDudu.Android.Read;
using DoctorDudu.Domain;
using DoctorDudu.Simulation;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Tests;

/// <summary>G4b: the fast inventory path must give exactly the same answers as reading each app on its own.</summary>
public static class PerformanceTests
{
    private sealed class Counting(IReadExecutor inner, Func<ReadRequest, bool>? breakIt = null) : IReadExecutor
    {
        public List<string> Templates { get; } = [];
        public long Bytes { get; private set; }

        public async Task<ReadOutput> ExecuteAsync(ShellCommand command, CancellationToken ct)
        {
            Templates.Add(command.TemplateId);
            if (breakIt?.Invoke(ReadRegistry.Recognise(command)) == true) return new ReadOutput(ShellOutcome.Exited, "garbage\n", "", 0, null);
            var o = await inner.ExecuteAsync(command, ct);
            Bytes += o.Stdout.Length;
            return o;
        }
    }

    private static IReadExecutor Sim(SimulatedDevice d) => new SimulatedReadExecutor(d, new CommandLog(), TimeProvider.System);

    [Test("G4b")]
    public static async Task Bulk_inventory_matches_reading_every_app_on_its_own_including_quirks()
    {
        foreach (var box in new[] { DemoFleet.CreateBoxA(), DemoFleet.CreateBoxB() })
        {
            var fast = new Counting(Sim(box));
            var slow = new Counting(Sim(box), r => r is ReadRequest.DumpAllPackages);
            var a = await new DeviceInspector(fast, TimeProvider.System).SnapshotAsync(0, CancellationToken.None);
            var b = await new DeviceInspector(slow, TimeProvider.System).SnapshotAsync(0, CancellationToken.None);
            Check.Equal(b.Packages.Count, a.Packages.Count, box.Model);
            foreach (var (x, y) in a.Packages.Zip(b.Packages))
            {
                Check.Equal(y.PackageId, x.PackageId);
                Check.Equal(y.Status, x.Status, x.PackageId);
                Check.Equal(y.Uid, x.Uid, x.PackageId);
                Check.True(Equals(y.State is null ? null : y.State with { ObservedAt = default }, x.State is null ? null : x.State with { ObservedAt = default }), "same state: " + x.PackageId);
            }
            Check.True(a.InventoryComplete && b.InventoryComplete, "inventory complete");
            var targetedFast = fast.Templates.Count(t => t == "dumpsys-package");
            var targetedSlow = slow.Templates.Count(t => t == "dumpsys-package");
            Check.True(targetedFast < targetedSlow / 3, $"far fewer single-app reads: {targetedFast} vs {targetedSlow}");
            Check.True(fast.Templates.Count < slow.Templates.Count, "fewer reads overall");
        }
    }

    [Test("G4b")]
    public static void Bulk_parser_refuses_two_packages_sections_and_flags_duplicates_and_missing()
    {
        var at = DateTimeOffset.UnixEpoch;
        Check.Equal(null, PackageDumpParser.ParseAll("Packages:\n  Package [a.b] (1):\nPackages:\n", ["a.b"], 0, "t", at), "two sections");
        Check.Equal(null, PackageDumpParser.ParseAll("Activity Resolver Table:\n", ["a.b"], 0, "t", at), "no section");
        var block = "  Package [a.b] (1f):\n    userId=10001\n    pkgFlags=[ HAS_CODE ]\n    User 0: installed=true enabled=0\n";
        var r = PackageDumpParser.ParseAll("Packages:\n" + block + block.Replace("(1f)", "(2f)", StringComparison.Ordinal), ["a.b", "c.d"], 0, "t", at)!;
        Check.Equal(ObservationStatus.Ambiguous, r["a.b"].Status, "listed twice");
        Check.Equal(ObservationStatus.Absent, r["c.d"].Status, "not listed: read on its own");
    }

    [Test("G4b")]
    public static async Task Scans_do_not_read_network_use_until_the_network_page_asks()
    {
        var reads = new Counting(Sim(DemoFleet.CreateBoxA()));
        var snap = await new DeviceInspector(reads, TimeProvider.System).SnapshotAsync(0, CancellationToken.None);
        Check.Equal(null, snap.Network);
        Check.False(reads.Templates.Any(t => t is "netstats" or "proc-net"), "no network reads in a scan");
    }
}
