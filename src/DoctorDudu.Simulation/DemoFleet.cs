using System.Security.Cryptography;
using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Application;
using DoctorDudu.Domain;

namespace DoctorDudu.Simulation;

/// <summary>
/// Two synthetic boxes of the same model with different firmware, mirroring the owner's real situation
/// (two identical boxes that may run different Android versions) without any real data.
/// </summary>
public static class DemoFleet
{
    public static readonly Guid BoxA = Guid.Parse("0d0c70d0-0000-4000-8000-00000000000a");
    public static readonly Guid BoxB = Guid.Parse("0d0c70d0-0000-4000-8000-00000000000b");

    public const string DemoModel = "DD-Box S";
    public const string DemoManufacturer = "Doctor Dudu Demo";
    public const string BoxAFingerprint = "doctordudu/ddbox/ddbox:9/PI.DEMO.A/0001:user/release-keys";
    public const string BoxBFingerprint = "doctordudu/ddbox/ddbox:12/SP.DEMO.B/0002:user/release-keys";

    /// <summary>Placeholder serial shared by both boxes: the common real-world case that forces identity tier B.</summary>
    public const string SharedPlaceholderSerial = "0123456789ABCDEF";

    public static SimulatedDevice CreateBoxA() => new(
        BoxA, "Demo Box A", DemoManufacturer, DemoModel, BoxAFingerprint, "9", 28, SharedPlaceholderSerial, "demo-identity-box-a",
        VendorExtraKeys: false, MemTotalKb: 2_008_812, MemAvailableKb: 812_400, DataSizeKb: 5_120_000, DataUsedKb: 3_402_000,
        ThermalStatus: "0", Packages: CommonPackages(boxB: false), Settings:
        [
            new(SettingsNamespace.Global, "window_animation_scale", SettingPresence.Value, "1.0"),
            new(SettingsNamespace.Global, "transition_animation_scale", SettingPresence.Value, "1.0"),
            new(SettingsNamespace.Global, "animator_duration_scale", SettingPresence.LiteralNullOrAbsent),
            new(SettingsNamespace.Global, "stay_on_while_plugged_in", SettingPresence.Value, "0"),
            new(SettingsNamespace.System, "screen_off_timeout", SettingPresence.Value, "1800000"),
        ]);

    public static SimulatedDevice CreateBoxB() => new(
        BoxB, "Demo Box B", DemoManufacturer, DemoModel, BoxBFingerprint, "12", 31, SharedPlaceholderSerial, "demo-identity-box-b",
        VendorExtraKeys: true, MemTotalKb: 2_008_812, MemAvailableKb: 455_100, DataSizeKb: 5_120_000, DataUsedKb: 4_610_000,
        ThermalStatus: null, Packages: CommonPackages(boxB: true), Settings:
        [
            new(SettingsNamespace.Global, "window_animation_scale", SettingPresence.Value, "0.5"),
            new(SettingsNamespace.Global, "transition_animation_scale", SettingPresence.Value, "0.5"),
            new(SettingsNamespace.Global, "animator_duration_scale", SettingPresence.Value, "1.0"),
            new(SettingsNamespace.Global, "stay_on_while_plugged_in", SettingPresence.LiteralNullOrAbsent),
            new(SettingsNamespace.System, "screen_off_timeout", SettingPresence.Unsupported),
        ]);

    private static List<SimulatedPackage> CommonPackages(bool boxB)
    {
        var list = new List<SimulatedPackage>
        {
            new(boxB ? "com.google.android.apps.tv.launcherx" : "com.google.android.tvlauncher", true, boxB ? "1.0.512" : "1.0.233", boxB ? 512 : 233, EnabledState.Default),
            new("com.android.systemui", true, boxB ? "12" : "9", boxB ? 31 : 28, EnabledState.Default),
            new("com.android.tv.settings", true, "1.0", 1, EnabledState.Default),
            new("com.google.android.gms", true, "24.12.15", 241215, EnabledState.Default),
            new("com.google.android.webview", true, "118.0.5993", 599301, EnabledState.Default),
            new("com.google.android.leanback.ime", true, "4.2", 42, EnabledState.Default),
            new("com.google.android.tv.remote.service", true, "5.3", 53, EnabledState.Default),
            new("com.google.android.packageinstaller", true, boxB ? "12" : "9", 1, EnabledState.Default),
            new("com.android.providers.tv", true, "1.0", 1, EnabledState.Default),
            new("com.google.android.tungsten.setupwraith", true, "2.1", 21, EnabledState.Default),
            new("com.android.vending", true, "38.1.10", 83811000, EnabledState.Default, boxB ? DumpQuirk.HiddenSystemCopy : DumpQuirk.None),
            new("com.google.android.katniss", true, "4.31", 431, EnabledState.Default),
            new("com.google.android.apps.mediashell", true, "1.68", 168, EnabledState.Default),
            new("com.google.android.backdrop", true, "1.9", 19, EnabledState.Default),
            new("com.google.android.play.games", true, "2024.03", 202403, boxB ? EnabledState.Disabled : EnabledState.Default),
            new("com.android.printspooler", true, boxB ? "12" : "9", 1, EnabledState.Default),
            new("com.google.android.youtube.tv", true, "4.10", 410, EnabledState.Default),
            new("com.demo.oem.analytics", true, "3.2", 32, boxB ? EnabledState.DisabledUser : EnabledState.Default),
            new("com.demo.oem.screensaver", true, "1.4", 14, EnabledState.Default),
            new("com.demo.oem.appstore", true, "2.0", 20, EnabledState.Default),
            new("com.demo.oem.updater", true, "6.1", 61, EnabledState.Default),
            new("com.demo.oem.remoteconfig", true, "1.1", 11, EnabledState.Default, boxB ? DumpQuirk.DuplicateBlock : DumpQuirk.None),
            new("com.demo.oem.diagnostics", true, "0.9", 9, EnabledState.Default, boxB ? DumpQuirk.Denied : DumpQuirk.MissingUserLine),
            new("com.example.demo.streamplayer", false, "7.4.1", 741, EnabledState.Default),
            new("com.example.demo.weatherwidget", false, "2.2", 22, EnabledState.Enabled),
        };
        return list;
    }

    /// <summary>Demo identity fingerprints, computed at runtime from labelled seeds with a non-secret demo key.</summary>
    public static byte[] DemoIdentityFingerprint(SimulatedDevice d) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes("DoctorDudu/demo-identity-key/not-a-secret"), Encoding.UTF8.GetBytes(d.IdentitySeed));

    public static IReadOnlyList<IDeviceSource> CreateSources(TimeProvider clock, out IReadOnlyDictionary<Guid, CommandLog> logs)
    {
        var map = new Dictionary<Guid, CommandLog>();
        var sources = new List<IDeviceSource>();
        foreach (var d in new[] { CreateBoxA(), CreateBoxB() })
        {
            var log = new CommandLog();
            map[d.DeviceId] = log;
            sources.Add(new SimulatedSource(d, new SimulatedReadExecutor(d, log, clock), DemoIdentityFingerprint(d)));
        }
        logs = map;
        return sources;
    }

    private sealed class SimulatedSource(SimulatedDevice device, IReadExecutor reader, byte[] fingerprint) : IDeviceSource
    {
        public Guid DeviceId => device.DeviceId;
        public string Alias => device.Alias;
        public bool IsSimulated => true;
        public ConnectionKind Connection => ConnectionKind.Simulated;
        public IReadExecutor Reader => reader;
        public ReadOnlyMemory<byte> IdentityFingerprint => fingerprint;
    }
}
