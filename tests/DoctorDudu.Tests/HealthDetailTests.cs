using DoctorDudu.Android.Read;
using DoctorDudu.Knowledge;
using DoctorDudu.Presentation;

namespace DoctorDudu.Tests;

public static class HealthDetailTests
{
    [Test("Health")]
    public static void Diskstats_and_meminfo_parse_android_9_output()
    {
        var disk = DiskStatsParser.Parse("Latency: 1ms [512B Data Write]\nData-Free: 100K / 200K total = 50% free\nApp Size: 1000\nApp Data Size: 2000\nApp Cache Size: 300\n" +
            "Photos Size: 0\nVideos Size: 5000\nAudio Size: 0\nDownloads Size: 10\nSystem Size: 9000\nOther Size: 7\n" +
            "Package Names: [\"com.a.b\",\"com.c.d\",\"bad id;rm\"]\nApp Sizes: [100,200,1]\nApp Data Sizes: [10,20,1]\nCache Sizes: [1,2,1]\n");
        Check.True(disk is { AppsBytes: 1000, AppDataBytes: 2000, VideosBytes: 5000 }, "totals");
        Check.Equal(2, disk!.Apps.Count, "invalid ids dropped");
        Check.Equal(222L, disk.Apps.Single(a => a.PackageId == "com.c.d").Total);
        Check.True(DiskStatsParser.Parse("Data-Free: 1K / 2K total = 50% free\n") is null, "no breakdown cached yet");
        Check.True(DiskStatsParser.Parse("App Size: 1\nApp Data Size: 1\nApp Cache Size: 1\nPhotos Size: 0\nVideos Size: 0\nAudio Size: 0\nDownloads Size: 0\nSystem Size: 0\nOther Size: 0\nPackage Names: [\"a.b\"]\nApp Sizes: [1,2]\nApp Data Sizes: [1]\nCache Sizes: [1]\n")
            is { Apps.Count: 0 }, "mismatched arrays give no per-app list");

        var mem = MemoryByProcessParser.Parse("Applications Memory Usage (in Kilobytes):\n\nTotal PSS by process:\n    142,512K: system (pid 512)\n    9,104K: com.app.x:service (pid 900 / activities)\n\nTotal PSS by OOM adjustment:\n    1K: x\n");
        Check.Equal(2, mem!.Count);
        Check.Equal(142512L, mem[0].Kb);
        Check.Equal("com.app.x:service", mem[1].Name);

        // Android 9 OOM groups label each process.
        var roles = MemoryByProcessParser.Parse("Total PSS by process:\n    50,000K: system (pid 1)\n    20,000K: com.files (pid 2)\n    9,000K: com.player:svc (pid 3)\n\n" +
            "Total PSS by OOM adjustment:\n    50,000K: System\n        50,000K: system (pid 1)\n    9,000K: B Services\n        9,000K: com.player:svc (pid 3)\n" +
            "    20,000K: Cached\n        20,000K: com.files (pid 2 / activities)\n\nTotal PSS by category:\n")!;
        Check.Equal(ProcessRole.AndroidCore, roles.Single(p => p.Name == "system").Role);
        Check.Equal(ProcessRole.Background, roles.Single(p => p.Name == "com.player:svc").Role);
        Check.Equal(ProcessRole.Cached, roles.Single(p => p.Name == "com.files").Role);
    }

    [Test("Health")]
    public static async Task Every_health_card_opens_a_detail_panel_with_storage_and_memory_breakdowns()
    {
        var sources = Simulation.DemoFleet.CreateSources(TimeProvider.System, out _);
        using var dir = new TempDir();
        using var ws = new Application.Workspace(sources, dir.File("h.db"), TimeProvider.System);
        var vm = new MainViewModel(ws);
        await vm.InitializeAsync();
        var health = vm.HealthPage;
        foreach (var card in health.Cards)
        {
            health.SelectedCard = card;
            Check.True(health.Detail is { Title.Length: > 0, Summary.Length: > 0 }, "detail for " + card.Title);
        }
        health.SelectedCard = health.Cards.Single(c => c.Title == "App storage free");
        Check.True(health.Detail!.List.Count is > 0 and <= 10, "biggest apps listed");
        Check.True(health.Detail.Facts.Any(f => f.Label == "Videos"), "categories shown");
        var top = health.Detail.List[0];
        Check.True(top.CanOpen, "storage rows open the app");
        top.Open!.Execute(null);
        Check.True(vm.CurrentPage == vm.AppsPage && vm.AppsPage.SelectedRow is { } sel && health.Detail.List[0].Label.Contains(sel.DisplayName, StringComparison.Ordinal) | sel.PackageId.Length > 0, "jumped to Apps with the app selected");
        Check.True(vm.AppsPage.Rows.Contains(vm.AppsPage.SelectedRow!), "its filter shows it");
        health.SelectedCard = health.Cards.Single(c => c.Title == "Memory available");
        Check.True(health.Detail!.Extra.Count == 1 && health.Detail.Extra[0].Note.StartsWith("running in the background", StringComparison.Ordinal), "background app flagged");
        Check.True(health.Detail.List.Any(r => r.Note.StartsWith("cached", StringComparison.Ordinal)), "cached apps labelled as harmless");
        Check.True(health.Detail!.List.Any(r => r.Label == "System UI" || r.Label == "com.android.systemui" || r.Note == "system"), "processes listed");
        health.SelectedCard = health.Cards.Single(c => c.Title == "Firmware");
        Check.Contains("does not know this model", health.Detail!.Summary);
    }

    [Test("Health")]
    public static async Task Apps_no_longer_on_the_box_are_not_listed_as_using_space()
    {
        // Android's per-app sizes are a cached snapshot; an app removed since must not appear as a row.
        var sources = Simulation.DemoFleet.CreateSources(TimeProvider.System, out _);
        using var dir = new TempDir();
        using var ws = new Application.Workspace(sources, dir.File("g.db"), TimeProvider.System);
        var view = await ws.ScanAsync(sources[0].DeviceId, CancellationToken.None);
        var b = view.Snapshot.StorageBreakdown!.Value!;
        var stale = new AppStorage("pt.example.gone", 100_000_000, 5_000_000, 1_000_000);
        var withGone = b with { Apps = [.. b.Apps, stale] };
        var v2 = view with { Snapshot = view.Snapshot with { StorageBreakdown = view.Snapshot.StorageBreakdown with { Value = withGone } } };
        var health = new HealthPageViewModel();
        health.Load(v2, "ok");
        health.SelectedCard = health.Cards.Single(c => c.Title == "App storage free");
        Check.False(health.Detail!.List.Any(r => r.Note.Contains("pt.example.gone", StringComparison.Ordinal) || r.Label == "pt.example.gone"), "gone app not listed");
        Check.Contains("pt.example.gone (101 MB at the last count)", health.Detail.Footnote);
        Check.False(health.Detail.List.Any(r => r.CanOpen), "no navigation wired, nothing claims to open");
    }

    [Test("Health")]
    public static void The_mi_box_s_profile_knows_a_newer_firmware_exists_and_says_where_that_comes_from()
    {
        var profile = Catalogue.LoadEmbeddedKnowledge().FindDevice("MIBOX4");
        Check.True(profile?.NewestKnown is { SecurityPatch: "2023-09-05", Android: "12" }, "Android TV 12, build 4560");
        Check.True(string.CompareOrdinal("2021-07-05", profile!.NewestKnown!.SecurityPatch) < 0, "the box's patch is older");
        Check.True(profile.FirmwareNotes.All(n => n.SourceName.Length > 0 && n.Licence.Length > 0), "every note sourced");
        Check.True(profile.ConnectionNotes.Any(n => n.Text.Contains("USB", StringComparison.Ordinal)), "USB power caveat");
        Check.Equal("5 years 4 months", Formatting.Age("2021-07-05", new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero)));
        Check.Equal("Kodi", Evidence.Fetch.WebResearch.CleanPlayTitle("Kodi \u2013 Apps on Google Play"));
        Check.Equal("Up - Down", Evidence.Fetch.WebResearch.CleanPlayTitle("Up - Down - Apps on Google Play"));
        Check.Equal("28 September 2021", Formatting.UnixDate("1632787200"));
    }
}
