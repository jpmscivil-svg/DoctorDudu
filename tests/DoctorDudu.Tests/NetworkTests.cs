using System.Net;
using DoctorDudu.Android.Read;
using DoctorDudu.Presentation;

namespace DoctorDudu.Tests;

public static class NetworkTests
{
    private static IPAddress V4(params byte[] b) => new(b);

    [Test("Network")]
    public static void Netstats_uid_section_is_summed_per_app_with_a_last_day_window()
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var recent = now.ToUnixTimeSeconds() - 3600;
        var old = now.ToUnixTimeSeconds() - 5 * 86400;
        var text = "Dev stats:\n  Pending bytes: 0\n  ident=[{type=ETHERNET}] uid=-1 set=ALL tag=0x0\n    NetworkStatsHistory: bucketDuration=3600\n      st=" + recent + " rb=999 rp=1 tb=999 tp=1 op=0\n" +
                   "UID stats:\n  Pending bytes: 0\n  Complete history:\n" +
                   "  ident=[{type=ETHERNET, subType=COMBINED}] uid=10045 set=DEFAULT tag=0x0\n    NetworkStatsHistory: bucketDuration=7200\n" +
                   "      st=" + old + " rb=1000 rp=1 tb=100 tp=1 op=0\n      st=" + recent + " rb=500 rp=1 tb=50 tp=1 op=0\n" +
                   "  ident=[{type=ETHERNET, subType=COMBINED}] uid=10045 set=FOREGROUND tag=0x0\n    NetworkStatsHistory: bucketDuration=7200\n      st=" + recent + " rb=5 rp=1 tb=5 tp=1 op=0\n" +
                   "  ident=[{type=ETHERNET, subType=COMBINED}] uid=10045 set=DEFAULT tag=0xffffff01\n    NetworkStatsHistory: bucketDuration=7200\n      st=" + recent + " rb=777 rp=1 tb=777 tp=1 op=0\n" +
                   "UID tag stats:\n  Pending bytes: 0\n";
        var t = NetStatsParser.Parse(text, now)!;
        var u = t.ByUid.Single();
        Check.Equal(10045, u.Uid);
        Check.Equal(1505L, u.RxBytes, "both sets, tag 0 only, dev stats ignored");
        Check.Equal(505L, u.RxLastDay);
        Check.Equal(DateTimeOffset.FromUnixTimeSeconds(old), t.Since);
        Check.True(NetStatsParser.Parse("Dev stats:\n", now) is null, "no UID section");
        var clockWrong = NetStatsParser.Parse("UID stats:\n  ident=[{}] uid=10002 set=DEFAULT tag=0x0\n    NetworkStatsHistory: bucketDuration=7200\n      st=1483228800 rb=10 rp=1 tb=10 tp=1 op=0\n      st=" + recent + " rb=1 rp=1 tb=1 tp=1 op=0\n", now)!;
        Check.Equal(DateTimeOffset.FromUnixTimeSeconds(recent), clockWrong.Since, "a 2017 bucket from a wrong clock does not set the start");
        Check.Equal(11L, clockWrong.ByUid[0].RxBytes, "but its bytes still count");
    }

    [Test("Network")]
    public static void Proc_net_tables_decode_kernel_byte_order_and_keep_only_real_connections()
    {
        // 203.0.113.7:443 as the kernel writes it (little-endian word), plus loopback, listening, and LAN rows.
        var tcp = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
                  "   0: 0100007F:13AD 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 1 1 0 100 0 0 10 0\n" +
                  "   1: 0A01A8C0:C350 0771CBCB:01BB 01 00000000:00000000 00:00000000 00000000 10045        0 2 1 0 20 4 30 10 -1\n" +
                  "   2: 0A01A8C0:C351 0100007F:1F90 01 00000000:00000000 00:00000000 00000000 10045        0 3 1 0 20 4 30 10 -1\n" +
                  "   3: 0A01A8C0:C352 0101A8C0:1F49 01 00000000:00000000 00:00000000 00000000 10046        0 4 1 0 20 4 30 10 -1\n";
        var rows = SocketTableParser.Parse(tcp, SocketTable.Tcp)!;
        Check.Equal(2, rows.Count, "listening and loopback dropped");
        var web = rows.Single(r => r.Uid == 10045);
        Check.Equal(V4(203, 203, 113, 7), web.Remote, "byte order");
        Check.Equal(443, web.RemotePort);
        Check.Equal(RemoteKind.Internet, web.Kind);
        Check.Equal(RemoteKind.LocalNetwork, rows.Single(r => r.Uid == 10046).Kind);

        // IPv4-mapped IPv6 (how Android shows most app sockets).
        var tcp6 = "  sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
                   "   0: 0000000000000000FFFF00000A01A8C0:C350 0000000000000000FFFF00000771CBCB:01BB 01 00000000:00000000 00:00000000 00000000 10047        0 5 1 0 20 4 30 10 -1\n";
        var six = SocketTableParser.Parse(tcp6, SocketTable.Tcp6)!.Single();
        Check.Equal(V4(203, 203, 113, 7), six.Remote, "mapped address shown as IPv4");
        Check.True(SocketTableParser.Parse("garbage", SocketTable.Tcp) is null, "no header");
    }

    [Test("Network")]
    public static void Appops_outputs_parse()
    {
        Check.Equal("ignore", AppOpsParser.ParseMode("RUN_ANY_IN_BACKGROUND: ignore; time=+3m2s ago\n"));
        Check.Equal("allow", AppOpsParser.ParseMode("Uid mode: RUN_ANY_IN_BACKGROUND: allow\n"));
        Check.Equal("default", AppOpsParser.ParseMode("No operations.\n"));
        Check.Equal(null, AppOpsParser.ParseMode("Uid mode: RUN_ANY_IN_BACKGROUND: allow\nRUN_ANY_IN_BACKGROUND: ignore\n"), "UID and package disagree: ambiguous (DD-069)");
        Check.Equal("ignore", AppOpsParser.ParseMode("Uid mode: RUN_ANY_IN_BACKGROUND: default\nRUN_ANY_IN_BACKGROUND: ignore\n"));
        Check.Equal(null, AppOpsParser.ParseMode("RUN_ANY_IN_BACKGROUND: ignore\nRUN_ANY_IN_BACKGROUND: allow\n"));
        Check.True(AppOpsParser.ParseMode("Error: Unknown operation string") is null);
        Check.Equal(0, AppOpsParser.ParsePackages("No operations.\n")!.Count);
        Check.True(AppOpsParser.ParsePackages("com.a.b\ncom.c.d\n")!.SetEquals(["com.a.b", "com.c.d"]));
        Check.True(AppOpsParser.ParsePackages("Error: nope; rm -rf\n") is null);
    }

    [Test("Network")]
    public static async Task The_network_page_joins_traffic_and_connections_to_apps_and_opens_them()
    {
        var sources = Simulation.DemoFleet.CreateSources(TimeProvider.System, out _);
        using var dir = new TempDir();
        using var ws = new Application.Workspace(sources, dir.File("n.db"), TimeProvider.System);
        var vm = new MainViewModel(ws);
        await vm.InitializeAsync();
        var page = vm.NetworkPage;
        vm.SelectedSection = vm.Sections.Single(x => x.Key == "network");
        Check.True(vm.CurrentPage == page, "Network is in the sidebar");
        Check.True(page.Rows.Count >= 3, "apps with traffic listed");
        var online = page.Rows.Where(r => r.IsOnlineNow).ToList();
        Check.Equal(3, online.Count, "three apps connected now");
        Check.True(page.Rows.Take(3).All(r => r.IsOnlineNow), "connected apps first");
        Check.True(online.All(r => r.Use.PackageIds.Count == 1 && r.Name != r.Use.PackageIds[0] || r.Name.Length > 0), "named");
        page.SelectedRow = online[0];
        Check.Equal(1, page.Connections.Count);
        Check.Equal("HTTPS (443)", page.Connections[0].PortText);
        Check.Equal("Internet", page.Connections[0].Where);
        Check.False(page.NamesEnabled, "name lookups off by default");
        Check.True(page.CanOpenApp);
        page.OpenAppCommand.Execute(null);
        Check.True(vm.CurrentPage == vm.AppsPage && vm.AppsPage.SelectedRow?.PackageId == online[0].Use.PackageIds[0], "opened in Apps");
        Check.Contains("Last 24 hours", page.Summary);
    }
}
