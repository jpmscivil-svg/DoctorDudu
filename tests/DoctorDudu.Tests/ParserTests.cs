using DoctorDudu.Android.Read;
using DoctorDudu.Domain;

namespace DoctorDudu.Tests;

/// <summary>T12 parser fixtures (synthetic).</summary>
public static class ParserTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 6, 0, 0, TimeSpan.Zero);

    private static string Dump(string userLine, string pkg = "com.demo.app", string flags = "[ SYSTEM HAS_CODE ]", string extraBlocks = "", string after = "") =>
        $"""
        Key Set Manager:
          [{pkg}]

        Packages:
          Package [{pkg}] (1a2b3c4):
            userId=10100
            versionCode=42 minSdk=21 targetSdk=28
            versionName=4.2
            pkgFlags={flags}
        {userLine}
              gids=[3003]
        {extraBlocks}
        {after}
        Queries:
          x

        """.Replace("\r\n", "\n");

    private const string AospUser0 = "    User 0: ceDataInode=1 installed=true hidden=false suspended=false stopped=false notLaunched=false enabled=3 instant=false virtual=false";

    private static PackageDumpResult P(string text, string pkg = "com.demo.app", int user = 0) => PackageDumpParser.Parse(text, pkg, user, "test", At);

    [Test("T12")]
    public static void Aosp_user_line_parses_exact_state()
    {
        var r = P(Dump(AospUser0));
        Check.Equal(ObservationStatus.Observed, r.Status);
        Check.Equal(EnabledState.DisabledUser, r.Package!.EnabledState);
        Check.True(r.Package.IsSystem, "system");
        Check.Equal("4.2", r.Package.VersionName);
        Check.Equal(42L, r.Package.VersionCode);
    }

    [Test("T12")]
    public static void Vendor_extra_and_unknown_keys_are_ignored()
    {
        var line = "    User 0: ceDataInode=1 installed=true hidden=false appLockEnabled=false distractionFlags=0 futureKey=xyz stopped=false enabled=0";
        Check.Equal(EnabledState.Default, P(Dump(line)).Package!.EnabledState);
    }

    [Test("T12")]
    public static void Default_and_explicitly_enabled_stay_distinct()
    {
        Check.Equal(EnabledState.Default, P(Dump(AospUser0.Replace("enabled=3", "enabled=0"))).Package!.EnabledState);
        Check.Equal(EnabledState.Enabled, P(Dump(AospUser0.Replace("enabled=3", "enabled=1"))).Package!.EnabledState);
    }

    [Test("T12")]
    public static void Missing_or_invalid_fields_fail_closed()
    {
        Check.Equal(ObservationStatus.ParseError, P(Dump(AospUser0.Replace(" enabled=3", ""))).Status, "no enabled");
        Check.Equal(ObservationStatus.ParseError, P(Dump(AospUser0.Replace(" installed=true", ""))).Status, "no installed");
        Check.Equal(ObservationStatus.ParseError, P(Dump(AospUser0.Replace("enabled=3", "enabled=7"))).Status, "out of range");
        Check.Equal(ObservationStatus.ParseError, P(Dump(AospUser0.Replace("enabled=3", "enabled=-1"))).Status, "negative");
        Check.Equal(ObservationStatus.ParseError, P(Dump(AospUser0.Replace("installed=true", "installed=yes"))).Status, "bad bool");
        Check.Equal(ObservationStatus.ParseError, P(Dump("")).Status, "truncated: no user line");
        Check.Equal(ObservationStatus.ParseError, P(Dump(AospUser0, flags: "").Replace("    pkgFlags=\n", "")).Status, "no pkgFlags");
    }

    [Test("T12")]
    public static void Duplicate_keys_blocks_and_user_lines_are_ambiguous()
    {
        Check.Equal(ObservationStatus.Ambiguous, P(Dump(AospUser0 + " enabled=0")).Status, "duplicate key");
        var dupBlock = Dump(AospUser0, extraBlocks: "  Package [com.demo.app] (5d6e7f8):\n    pkgFlags=[ SYSTEM ]\n" + AospUser0);
        Check.Equal(ObservationStatus.Ambiguous, P(dupBlock).Status, "duplicate block");
        Check.Equal(ObservationStatus.Ambiguous, P(Dump(AospUser0 + "\n" + AospUser0)).Status, "two user-0 lines");
    }

    [Test("T12")]
    public static void Hidden_system_section_is_ignored_and_only_packages_section_counts()
    {
        var hidden = "Hidden system packages:\n  Package [com.demo.app] (9f9f9f9):\n    pkgFlags=[ SYSTEM ]\n" + AospUser0.Replace("enabled=3", "enabled=0");
        var r = P(Dump(AospUser0, after: hidden));
        Check.Equal(ObservationStatus.Observed, r.Status);
        Check.Equal(EnabledState.DisabledUser, r.Package!.EnabledState, "state from Packages section, not hidden copy");
    }

    [Test("T12")]
    public static void Prefix_collision_matches_exact_package_only()
    {
        var other = "  Package [com.demo.app.extra] (aaaaaaa):\n    pkgFlags=[ ]\n" + AospUser0.Replace("enabled=3", "enabled=1");
        var r = P(Dump(AospUser0, extraBlocks: other));
        Check.Equal(EnabledState.DisabledUser, r.Package!.EnabledState);
        var prefix = P(Dump(AospUser0), pkg: "com.demo");
        Check.True(prefix.Status == ObservationStatus.ParseError && prefix.NoBlock, "a prefix of a listed package has no block (never proof of absence, DD-087)");
    }

    [Test("T12")]
    public static void Multi_user_reads_the_requested_user()
    {
        var text = Dump(AospUser0 + "\n" + AospUser0.Replace("User 0:", "User 10:").Replace("enabled=3", "enabled=1"));
        Check.Equal(EnabledState.DisabledUser, P(text, user: 0).Package!.EnabledState);
        Check.Equal(EnabledState.Enabled, P(text, user: 10).Package!.EnabledState);
        Check.Equal(ObservationStatus.ParseError, P(text, user: 11).Status);
    }

    [Test("T12")]
    public static void Nul_crlf_and_absent_package()
    {
        Check.Equal(ObservationStatus.ParseError, P(Dump(AospUser0) + "\0").Status);
        Check.Equal(ObservationStatus.Observed, P(Dump(AospUser0).Replace("\n", "\r\n")).Status, "CRLF tolerated");
        var none = P("Activity Resolver Table:\n\nDexopt state:\n");
        Check.True(none.Status == ObservationStatus.ParseError && none.NoBlock, "no Packages: section is not proof the app is gone (DD-087)");
        foreach (var odd in new[] { "", "\n", "Usage: dumpsys package [-h] ...\n", "Permission Denial: can't dump package\n" })
            Check.True(P(odd).Status != ObservationStatus.Observed && P(odd).Status != ObservationStatus.Absent, "never absent: " + odd);
        Check.Equal(ObservationStatus.Ambiguous, P(Dump(AospUser0) + "Packages:\n").Status, "two Packages sections");
    }

    [Test("T12")]
    public static void Wrong_indentation_of_user_line_is_not_trusted()
    {
        Check.Equal(ObservationStatus.ParseError, P(Dump("      User 0: installed=true enabled=3")).Status, "deeper indent");
        Check.Equal(ObservationStatus.ParseError, P(Dump("  User 0: installed=true enabled=3")).Status, "shallower indent");
    }

    [Test]
    public static void Settings_null_is_ambiguous_never_absent()
    {
        Check.Equal(ObservationStatus.Ambiguous, SettingParser.Parse("null\n").Status);
        Check.Equal("0.5", SettingParser.Parse("0.5\n").Value);
        Check.Equal(ObservationStatus.ParseError, SettingParser.Parse("a\nb\n").Status);
    }

    [Test]
    public static void Getprop_list_meminfo_and_df_parsers()
    {
        Check.Equal(ObservationStatus.Absent, GetPropParser.Parse("\n").Status);
        Check.Equal("DD-Box S", GetPropParser.Parse("DD-Box S\n").Value);
        Check.Equal(ObservationStatus.ParseError, GetPropParser.Parse("a\nb\n").Status);
        var list = PackageListParser.Parse("package:com.a.b\npackage:com.a.b\ngarbage\npackage:bad;id\npackage:com.c.d\n");
        Check.Equal(2, list.Packages.Count);
        Check.Equal(3, list.RejectedLines);
        var mem = MemInfoParser.Parse("MemTotal:        2000 kB\nMemAvailable:     500 kB\n")!;
        Check.Equal(500L, mem.AvailableKb);
        Check.Equal<MemorySnapshot?>(null, MemInfoParser.Parse("MemTotal: 10 kB\nMemAvailable: 20 kB\n"));
        var df = DfParser.Parse("Filesystem 1K-blocks Used Available Use% Mounted on\n/dev/x 100 40 60 40% /data\n")!;
        Check.Equal(60L, df.AvailableKb);
    }

    [Test("T12")]
    public static void The_framework_package_line_is_legitimate_but_never_an_app()
    {
        // Every real Android lists "package:android" (seen on the G4c Android 9 emulator). It must not make the list incomplete.
        var r = DoctorDudu.Android.Read.PackageListParser.Parse("package:android\npackage:com.android.settings\npackage:com.example.app\n");
        Check.Equal(0, r.RejectedLines, "not a rejection");
        Check.True(r.Packages.SequenceEqual(["com.android.settings", "com.example.app"]), "not listed as an app");
        Check.Equal(1, DoctorDudu.Android.Read.PackageListParser.Parse("package:android\npackage:android\npackage:com.example.app\n").RejectedLines, "a duplicate still is");
        Check.Equal(1, DoctorDudu.Android.Read.PackageListParser.Parse("package:androidx\npackage:com.example.app\n").RejectedLines, "only the exact framework name");
    }

    [Test("DD-120")]
    public static void The_framework_entry_is_legitimate_in_app_ops_storage_and_Home_but_never_an_app()
    {
        var ops = DoctorDudu.Android.Read.AppOpsParser.ParsePackages("android\ncom.demo.a\n");
        Check.True(ops is not null && ops.SetEquals(["com.demo.a"]), "android skipped, app kept");
        Check.Equal(null, DoctorDudu.Android.Read.AppOpsParser.ParsePackages("android\nandroid\ncom.demo.a\n"), "framework twice: not understood");
        Check.Equal(null, DoctorDudu.Android.Read.AppOpsParser.ParsePackages("com.demo.a\ncom.demo.a\n"), "an app twice: not understood");
        Check.Equal(null, DoctorDudu.Android.Read.AppOpsParser.ParsePackages("com.demo.a\nError: oops\n"), "stray line: not understood");

        string Disk(string names, string sizes) =>
            "App Size: 1\nApp Data Size: 1\nApp Cache Size: 1\nPhotos Size: 0\nVideos Size: 0\nAudio Size: 0\nDownloads Size: 0\nSystem Size: 1\nOther Size: 0\n" +
            $"Package Names: {names}\nApp Sizes: {sizes}\nApp Data Sizes: {sizes}\nCache Sizes: {sizes}\n";
        var ok = DoctorDudu.Android.Read.DiskStatsParser.Parse(Disk("[\"android\",\"com.demo.a\"]", "[5,7]"))!;
        Check.Equal(1, ok.Apps.Count, "framework not listed as an app");
        Check.Equal(7L, ok.Apps[0].AppBytes, "sizes stay aligned after skipping it");
        Check.Equal(1, DoctorDudu.Android.Read.DiskStatsParser.Parse(Disk("[\"com.demo.a\",\"bad name\"]", "[5,7]"))!.Apps.Count, "a name that is not an app id is dropped (informational list)");
        Check.Equal(0, DoctorDudu.Android.Read.DiskStatsParser.Parse(Disk("[\"com.demo.a\",\"com.demo.a\"]", "[5,7]"))!.Apps.Count, "a repeated app drops it too");

        Check.True(DoctorDudu.Android.Read.ProtectedRoles.ParseStrict("null", "null", "priority=0\nandroid/com.android.internal.app.ResolverActivity\n").Problem is not null, "the framework's chooser never counts as the Home app");
    }
}
