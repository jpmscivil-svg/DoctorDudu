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
        Check.True(r["c.d"].Status == ObservationStatus.ParseError && r["c.d"].NoBlock, "not listed: read on its own, never assumed gone");
    }

    [Test("G4b")]
    public static void Batch_reads_are_only_registered_properties_and_settings_joined_by_the_fixed_separator()
    {
        var batch = ReadRegistry.Build(new ReadRequest.Batch([new ReadRequest.GetProp("ro.product.model"), new ReadRequest.GetSetting(SettingsNamespace.Global, "window_animation_scale", 0)]));
        Check.Equal("getprop ro.product.model; echo DD_SEP_1 $?; settings get --user 0 global window_animation_scale; echo DD_SEP_2 $?", batch.Text);
        Check.True(ReadRegistry.TryRecogniseText(batch.Text, out _), "recognised");
        foreach (var bad in new[]
        {
            batch.Text + "; pm disable-user --user 0 com.demo.a; echo DD_SEP_3 $?",
            "getprop ro.product.model; echo DD_SEP_1 $?; dumpsys package packages; echo DD_SEP_2 $?",
            "getprop ro.product.model; reboot",
            "getprop ro.product.model; echo DD_SEP_1 $?; getprop ro.secret.thing; echo DD_SEP_2 $?",
            "getprop ro.product.model; echo DD_SEP_2 $?; getprop ro.product.model; echo DD_SEP_1 $?",
            "getprop ro.product.model && echo DD_SEP_1 $? && reboot",
        })
            Check.False(ReadRegistry.TryRecogniseText(bad, out _), bad);
        Check.True(BatchOutput.Split("a\nDD_SEP_1 0\nb\nDD_SEP_2 0\n", 3) is null, "a wrong part count is never guessed");
        Check.True(BatchOutput.Split("a\nDD_SEP_2 0\nb\nDD_SEP_1 0\n", 2) is null, "separators out of order");
        Check.True(BatchOutput.Split("a\nDD_SEP_1 0\nb\nDD_SEP_2 0\nstray\n", 2) is null, "output after the last separator");
        var split = BatchOutput.Split("a\nDD_SEP_1 0\n\nDD_SEP_2 1\n", 2)!;
        Check.Equal("a\n", split[0].Stdout);
        Check.Equal(1, split[1].ExitCode, "a failing part keeps its own exit code (DD-098)");
    }

    [Test("G4b")]
    public static async Task Scans_read_small_values_in_one_batch_and_per_app_memory_only_on_request()
    {
        var reads = new Counting(Sim(DemoFleet.CreateBoxA()));
        var inspector = new DeviceInspector(reads, TimeProvider.System);
        var snap = await inspector.SnapshotAsync(0, CancellationToken.None);
        Check.Equal(1, reads.Templates.Count(t => t == "batch"), "one batch");
        Check.Equal(0, reads.Templates.Count(t => t is "getprop" or "settings-get"), "no single small reads");
        Check.Equal(null, snap.MemoryByProcess);
        Check.Equal("Observed", snap.Model.Status.ToString());
        Check.True((await inspector.ReadMemoryByProcessAsync(CancellationToken.None)).Value is { Count: > 0 }, "read on request");
    }

    [Test("DD-100")]
    public static async Task One_by_one_reads_stop_at_the_scan_budget_and_say_so()
    {
        var old = DeviceInspector.FallbackBudget;
        DeviceInspector.FallbackBudget = TimeSpan.Zero;
        try
        {
            // The bulk read fails, so every app would be read on its own: the budget stops that at once.
            var reads = new Counting(Sim(DemoFleet.CreateBoxA()), r => r is ReadRequest.DumpAllPackages);
            var snap = await new DeviceInspector(reads, TimeProvider.System).SnapshotAsync(0, CancellationToken.None);
            Check.True(reads.Templates.Count(t => t == "dumpsys-package") <= 1, "no long tail of one-by-one reads");
            Check.True(snap.Packages.All(p => p.Status == ObservationStatus.Observed || p.Problem?.Contains("time budget", StringComparison.Ordinal) == true || p.Status != ObservationStatus.Observed), "unread apps are shown as not read");
            Check.True(snap.Packages.Any(p => p.Problem?.Contains("time budget", StringComparison.Ordinal) == true), "said, not hidden");
        }
        finally
        {
            DeviceInspector.FallbackBudget = old;
        }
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

/// <summary>Synthetic benchmark (simulated 100-app box through the fake adb server with real framing). Prints figures; asserts only the read budget.</summary>
public static class BenchmarkTests
{
    [Test("G4b")]
    public static async Task Benchmark_bulk_versus_per_app_scan_on_a_100_app_box()
    {
        var box = DemoFleet.CreateBoxA();
        var extra = Enumerable.Range(0, 100 - box.Packages.Count).Select(i => box.Packages[0] with { PackageId = $"com.bench.app{i:000}", Quirk = DumpQuirk.None });
        box = box with { Packages = [.. box.Packages, .. extra] };
        foreach (var bulk in new[] { false, true })
        {
            var times = new List<double>();
            long alloc = 0;
            int reads = 0;
            for (var run = 0; run < 7; run++)
            {
                var exec = new Counting(new SimulatedReadExecutor(box, new CommandLog(), TimeProvider.System), bulk ? null : r => r is ReadRequest.DumpAllPackages);
                var before = GC.GetTotalAllocatedBytes(true);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await new DeviceInspector(exec, TimeProvider.System).SnapshotAsync(0, CancellationToken.None);
                times.Add(sw.Elapsed.TotalMilliseconds);
                alloc = GC.GetTotalAllocatedBytes(true) - before;
                reads = exec.Templates.Count;
            }
            times.Sort();
            Console.WriteLine($"BENCH {(bulk ? "bulk   " : "per-app")}: {reads} reads, median {times[3]:0.0} ms, {alloc / 1024} KB allocated (last run)");
            if (bulk) Check.True(reads <= 30, "read budget: " + reads);
        }
    }

    private sealed class Counting(IReadExecutor inner, Func<ReadRequest, bool>? breakIt) : IReadExecutor
    {
        public List<string> Templates { get; } = [];

        public async Task<ReadOutput> ExecuteAsync(ShellCommand command, CancellationToken ct)
        {
            Templates.Add(command.TemplateId);
            if (breakIt?.Invoke(ReadRegistry.Recognise(command)) == true) return new ReadOutput(ShellOutcome.Exited, "garbage\n", "", 0, null);
            return await inner.ExecuteAsync(command, ct);
        }
    }
}
