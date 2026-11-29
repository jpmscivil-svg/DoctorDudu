using System.Globalization;
using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Domain;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Simulation;

/// <summary>Renders realistic command output for registered reads of a simulated device.</summary>
public static class SyntheticOutput
{
    public static ReadOutput Render(SimulatedDevice d, ReadRequest request) => request switch
    {
        ReadRequest.GetProp p => Ok(Prop(d, p.Key) + "\n"),
        ReadRequest.ListPackages l => Ok(ListPackages(d, l)),
        ReadRequest.DumpPackage dp => DumpPackage(d, dp.PackageId),
        ReadRequest.DumpAllPackages => DumpAllPackages(d),
        ReadRequest.SecureRole => Ok("null\n"),
        ReadRequest.HomeActivity => Ok("priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true\n" +
            (d.Packages.FirstOrDefault(p => p.PackageId.Contains("launcher", StringComparison.Ordinal))?.PackageId ?? "com.android.settings") + "/.MainActivity\n"),
        ReadRequest.Batch b => Ok(string.Concat(b.Parts.Select((p, i) => Render(d, p) is var o
            ? o.Stdout + Transport.Adb.ShellCommand.BatchSeparator + (i + 1).ToString(CultureInfo.InvariantCulture) + " " + (o.ExitCode ?? 0).ToString(CultureInfo.InvariantCulture) + "\n"
            : ""))),
        ReadRequest.GetSetting s => Setting(d, s),
        ReadRequest.ShellCapability => Ok("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad  -\nDD_READT 1 1\n"),
        ReadRequest.MemInfo => Ok($"MemTotal:        {d.MemTotalKb} kB\nMemFree:          {d.MemAvailableKb / 3} kB\nMemAvailable:     {d.MemAvailableKb} kB\nBuffers:           20480 kB\nCached:           {d.MemAvailableKb / 2} kB\n"),
        ReadRequest.DataStorage => Ok($"Filesystem     1K-blocks    Used Available Use% Mounted on\n/dev/block/dm-2 {d.DataSizeKb} {d.DataUsedKb} {d.DataSizeKb - d.DataUsedKb} {d.DataUsedKb * 100 / d.DataSizeKb}% /data\n"),
        ReadRequest.Thermal => d.ThermalStatus is null
            ? new ReadOutput(ShellOutcome.Exited, "", "Can't find service: thermalservice\n", 1, null)
            : Ok($"IsStatusOverride: false\nThermal Status: {d.ThermalStatus}\nCached temperatures:\n"),
        ReadRequest.DiskStats => Ok(DiskStats(d)),
        ReadRequest.MemoryByProcess => Ok(MemoryByProcess(d)),
        ReadRequest.NetStats => Ok(NetStats(d)),
        ReadRequest.Sockets k => Ok(Sockets(d, k.Table)),
        ReadRequest.BackgroundBlocked => Ok(d.BackgroundBlocked.Count == 0 ? "No operations.\n" : string.Concat(d.BackgroundBlocked.Order(StringComparer.Ordinal).Select(x => x + "\n"))),
        ReadRequest.BackgroundMode m => Ok(d.BackgroundBlocked.Contains(m.PackageId) ? $"{AppOpsParser.Op}: ignore; time=+2m10s ago\n" : "No operations.\n"),
        ReadRequest.IdentityDigest i => Ok(Digest(d, i.SaltHex, i.UserId)),
        // An identity-bound read: the proof, the marker, then the inner read's output (its exit code and stderr).
        ReadRequest.Bound b => Render(d, b.Inner) is var inner
            ? inner with { Stdout = Digest(d, b.SaltHex, b.UserId) + Transport.Adb.ShellCommand.BoundMarker + "\n" + (d.BootId is { } boot ? boot + "\n" : "") + Transport.Adb.ShellCommand.BootMarker + "\n" + inner.Stdout }
            : throw new InvalidOperationException(),
        _ => throw new ReadDeniedException("Not a registered read."),
    };

    private static string Digest(SimulatedDevice d, string salt, int user) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Transport.Adb.ShellCommand.IdentityPreimage(salt, user, SyntheticAndroidId(d))))) + "  -\n";

    /// <summary>A synthetic Android ID derived at run time from the demo seed (no identifier literal in source).</summary>
    public static string SyntheticAndroidId(SimulatedDevice d) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("synthetic-android-id|" + d.IdentitySeed)))[..16];

    private static ReadOutput Ok(string stdout) => new(ShellOutcome.Exited, stdout, "", 0, null);

    private static string Prop(SimulatedDevice d, string key) => key switch
    {
        "ro.product.manufacturer" => d.Manufacturer,
        "ro.product.model" => d.Model,
        "ro.build.fingerprint" => d.Fingerprint,
        "ro.build.version.release" => d.AndroidRelease,
        "ro.build.version.sdk" => d.Sdk.ToString(CultureInfo.InvariantCulture),
        "ro.serialno" => d.Serial,
        "ro.build.version.security_patch" => d.Sdk >= 31 ? "2023-03-05" : "2021-06-05",
        "ro.build.date.utc" => d.Sdk >= 31 ? "1680000000" : "1630000000",
        "ro.build.display.id" => d.Sdk >= 31 ? "SP.DEMO.B" : "PI.DEMO.A",
        _ => "",
    };

    /// <summary>Stable FNV-1a hash (never string.GetHashCode, which changes per process).</summary>
    private static long Fnv(string text)
    {
        unchecked
        {
            var h = 2166136261u;
            foreach (var c in text) { h ^= c; h *= 16777619u; }
            return h;
        }
    }

    /// <summary>Synthetic "dumpsys diskstats" in Android 9's format, sized from the demo box's packages.</summary>
    private static string DiskStats(SimulatedDevice d)
    {
        var apps = d.Packages.Where(p => p.Installed).ToList();
        long Size(SimulatedPackage p, int salt) => (Fnv(p.PackageId + salt) % 90 + 5) * 1024 * 1024;
        var sb = new StringBuilder();
        sb.Append("Latency: 2ms [512B Data Write]\n");
        sb.Append(CultureInfo.InvariantCulture, $"Data-Free: {(d.DataSizeKb - d.DataUsedKb)}K / {d.DataSizeKb}K total = {(d.DataSizeKb - d.DataUsedKb) * 100 / d.DataSizeKb}% free\n");
        sb.Append(CultureInfo.InvariantCulture, $"App Size: {apps.Sum(p => Size(p, 1))}\nApp Data Size: {apps.Sum(p => Size(p, 2))}\nApp Cache Size: {apps.Sum(p => Size(p, 3) / 4)}\n");
        sb.Append("Photos Size: 0\nVideos Size: 524288000\nAudio Size: 0\nDownloads Size: 10485760\nSystem Size: 1073741824\nOther Size: 52428800\n");
        sb.Append("Package Names: [").Append(string.Join(",", apps.Select(p => "\"" + p.PackageId + "\""))).Append("]\n");
        sb.Append("App Sizes: [").Append(string.Join(",", apps.Select(p => Size(p, 1).ToString(CultureInfo.InvariantCulture)))).Append("]\n");
        sb.Append("App Data Sizes: [").Append(string.Join(",", apps.Select(p => Size(p, 2).ToString(CultureInfo.InvariantCulture)))).Append("]\n");
        sb.Append("Cache Sizes: [").Append(string.Join(",", apps.Select(p => (Size(p, 3) / 4).ToString(CultureInfo.InvariantCulture)))).Append("]\n");
        return sb.ToString();
    }

    private static string MemoryByProcess(SimulatedDevice d)
    {
        var apps = d.Packages.Where(p => p.Installed && EnabledStateText.IsEffectivelyEnabled(p.State)
            && p.PackageId is not ("com.android.systemui" or "com.google.android.tvlauncher")).Take(5).ToList();
        string Line(string indent, long kb, string name) => string.Create(CultureInfo.InvariantCulture, $"{indent}{kb:N0}K: {name} (pid {Fnv(name) % 5000 + 2000})\n");
        var sb = new StringBuilder("Applications Memory Usage (in Kilobytes):\nUptime: 1000 Realtime: 1000\n\nTotal PSS by process:\n");
        sb.Append("    142,512K: system (pid 512)\n    96,104K: com.android.systemui (pid 900)\n    74,880K: com.google.android.tvlauncher (pid 1400 / activities)\n");
        foreach (var p in apps) sb.Append(Line("    ", Fnv(p.PackageId) % 40000 + 8000, p.PackageId));
        sb.Append("\nTotal PSS by OOM adjustment:\n");
        sb.Append("    142,512K: System\n        142,512K: system (pid 512)\n");
        sb.Append("    96,104K: Persistent\n        96,104K: com.android.systemui (pid 900)\n");
        sb.Append("    74,880K: Home\n        74,880K: com.google.android.tvlauncher (pid 1400 / activities)\n");
        if (apps.Count > 0)
        {
            // The first app runs a background service; any that are blocked from the background stay cached.
            var background = apps.Where(p => !d.BackgroundBlocked.Contains(p.PackageId)).Take(1).ToList();
            sb.Append("    9,000K: B Services\n");
            foreach (var p in background) sb.Append(Line("        ", Fnv(p.PackageId) % 40000 + 8000, p.PackageId));
            sb.Append("    9,000K: Cached\n");
            foreach (var p in apps.Except(background)) sb.Append(Line("        ", Fnv(p.PackageId) % 40000 + 8000, p.PackageId));
        }
        sb.Append("\nTotal PSS by category:\n");
        return sb.ToString();
    }

    /// <summary>The app's Linux uid as the synthetic package dump shows it ("userId=10xxx").</summary>
    public static int Uid(SimulatedPackage p) => 10_000 + 100 + (int)(Convert.ToUInt32(Hash(p.PackageId, 0), 16) % 900);

    private static string NetStats(SimulatedDevice d)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 7200 * 7200;
        var sb = new StringBuilder("Active interfaces:\n  iface=eth0 ident=[{type=ETHERNET, subType=COMBINED, metered=false, defaultNetwork=true}]\nDev stats:\n  Pending bytes: 0\n");
        sb.Append("UID stats:\n  Pending bytes: 0\n  Complete history:\n");
        foreach (var (p, i) in d.Packages.Where(p => p.Installed && EnabledStateText.IsEffectivelyEnabled(p.State)).Take(4).Select((p, i) => (p, i)))
        {
            sb.Append("  ident=[{type=ETHERNET, subType=COMBINED, metered=false, defaultNetwork=true}] uid=").Append(Uid(p)).Append(" set=DEFAULT tag=0x0\n");
            sb.Append("    NetworkStatsHistory: bucketDuration=7200\n");
            for (var b = 0; b < 3; b++)
                sb.Append(CultureInfo.InvariantCulture, $"      st={now - (b * 2 + i) * 36000} rb={(Fnv(p.PackageId + b) % 90 + 10) * 1_000_000 / (i + 1)} rp=1000 tb={(Fnv(p.PackageId + b) % 9 + 1) * 100_000} tp=900 op=0\n");
        }
        sb.Append("UID tag stats:\n  Pending bytes: 0\n");
        return sb.ToString();
    }

    private static string Sockets(SimulatedDevice d, SocketTable table)
    {
        var sb = new StringBuilder(table is SocketTable.Tcp or SocketTable.Udp
            ? "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n"
            : "  sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n");
        if (table != SocketTable.Tcp6) return sb.ToString();
        // Synthetic remote ends in the documentation range, built at run time; written as IPv4-mapped IPv6 like Android does.
        foreach (var (p, i) in d.Packages.Where(p => p.Installed && EnabledStateText.IsEffectivelyEnabled(p.State)).Take(3).Select((p, i) => (p, i)))
        {
            byte[] remote = [203, 0, 113, (byte)(10 + i)];
            var mapped = "0000000000000000FFFF0000" + string.Concat(remote.Reverse().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
            sb.Append(CultureInfo.InvariantCulture, $"   {i}: 0000000000000000FFFF00000100007F:9C4{i} {mapped}:01BB 01 00000000:00000000 00:00000000 00000000 {Uid(p)}        0 4{i}123 1 0000000000000000 20 4 30 10 -1\n");
        }
        return sb.ToString();
    }

    private static string ListPackages(SimulatedDevice d, ReadRequest.ListPackages l)
    {
        var sb = new StringBuilder();
        IEnumerable<SimulatedPackage> items = l.Kind switch
        {
            PackageListKind.IncludingRemoved => d.Packages,
            PackageListKind.System => d.Packages.Where(p => p.Installed && p.IsSystem),
            PackageListKind.ThirdParty => d.Packages.Where(p => p.Installed && !p.IsSystem),
            PackageListKind.Disabled => d.Packages.Where(p => p.Installed && !EnabledStateText.IsEffectivelyEnabled(p.State)),
            _ => d.Packages.Where(p => p.Installed),
        };
        // Every real box lists Android's framework package too (seen on the G4c emulator); third-party and disabled lists do not.
        if (l.Kind is PackageListKind.All or PackageListKind.IncludingRemoved or PackageListKind.System) sb.Append("package:android\n");
        foreach (var p in items) sb.Append("package:").Append(p.PackageId).Append('\n');
        return sb.ToString();
    }

    private static ReadOutput DumpPackage(SimulatedDevice d, string packageId)
    {
        var p = d.Packages.FirstOrDefault(x => x.PackageId == packageId);
        if (p is null) return Ok("Activity Resolver Table:\n\nDexopt state:\n");
        if (p.Quirk == DumpQuirk.Denied)
            return new ReadOutput(ShellOutcome.Exited, "", "Permission Denial: can't dump package\n", 255, null);

        var sb = new StringBuilder();
        sb.Append("Activity Resolver Table:\n  Non-Data Actions:\n      android.intent.action.MAIN:\n\n");
        sb.Append("Key Set Manager:\n  [").Append(p.PackageId).Append("]\n      Signing KeySets: 1\n\n");
        sb.Append("Packages:\n");
        AppendBlock(sb, d, p, Hash(p.PackageId, 0), includeUser: p.Quirk != DumpQuirk.MissingUserLine);
        if (p.Quirk == DumpQuirk.DuplicateBlock) AppendBlock(sb, d, p, Hash(p.PackageId, 1), includeUser: true);
        sb.Append('\n');
        if (p.Quirk == DumpQuirk.HiddenSystemCopy)
        {
            sb.Append("Hidden system packages:\n");
            AppendBlock(sb, d, p with { State = EnabledState.Default, VersionName = "1.0", VersionCode = 1 }, Hash(p.PackageId, 2), includeUser: true);
            sb.Append('\n');
        }
        sb.Append("Queries:\n  system apps queryable: false\n");
        return Ok(sb.ToString());
    }

    /// <summary>"dumpsys package packages": every package's block in one Packages: section, then hidden system copies.</summary>
    private static ReadOutput DumpAllPackages(SimulatedDevice d)
    {
        var sb = new StringBuilder("Packages:\n");
        foreach (var p in d.Packages.Where(x => x.Quirk != DumpQuirk.Denied))
        {
            AppendBlock(sb, d, p, Hash(p.PackageId, 0), includeUser: p.Quirk != DumpQuirk.MissingUserLine);
            if (p.Quirk == DumpQuirk.DuplicateBlock) AppendBlock(sb, d, p, Hash(p.PackageId, 1), includeUser: true);
        }
        sb.Append('\n');
        var hidden = d.Packages.Where(x => x.Quirk == DumpQuirk.HiddenSystemCopy).ToList();
        if (hidden.Count > 0)
        {
            sb.Append("Hidden system packages:\n");
            foreach (var p in hidden)
                AppendBlock(sb, d, p with { State = EnabledState.Default, VersionName = "1.0", VersionCode = 1 }, Hash(p.PackageId, 2), includeUser: true);
            sb.Append('\n');
        }
        return Ok(sb.ToString());
    }

    private static void AppendBlock(StringBuilder sb, SimulatedDevice d, SimulatedPackage p, string hash, bool includeUser)
    {
        var flags = p.IsSystem ? "[ SYSTEM HAS_CODE ALLOW_CLEAR_USER_DATA ]" : "[ HAS_CODE ALLOW_CLEAR_USER_DATA ALLOW_BACKUP ]";
        sb.Append("  Package [").Append(p.PackageId).Append("] (").Append(hash).Append("):\n");
        sb.Append("    userId=10").Append(100 + (int)(Convert.ToUInt32(hash, 16) % 900)).Append('\n');
        sb.Append("    pkg=Package{").Append(hash).Append(' ').Append(p.PackageId).Append("}\n");
        sb.Append("    versionCode=").Append(p.VersionCode).Append(" minSdk=21 targetSdk=").Append(d.Sdk).Append('\n');
        sb.Append("    codePath=").Append(p.IsSystem ? "/system/app/" : "/data/app/").Append(p.PackageId).Append("-").Append(Hash(p.PackageId + "/" + p.VersionCode, 3)).Append('\n');
        sb.Append("    versionName=").Append(p.VersionName).Append('\n');
        sb.Append("    flags=").Append(flags).Append('\n');
        sb.Append("    pkgFlags=").Append(flags).Append('\n');
        sb.Append("    firstInstallTime=2026-01-0").Append(1 + Convert.ToInt32(Hash(p.PackageId, 4)[..2], 16) % 9).Append(" 10:00:00\n");
        sb.Append("    lastUpdateTime=").Append(p.InstallTime ?? "2026-02-01 10:00:00").Append('\n');
        if (includeUser)
        {
            sb.Append(p.Installed ? "    User 0: ceDataInode=4101 installed=true hidden=false suspended=false " : "    User 0: ceDataInode=0 installed=false hidden=false suspended=false ");
            if (d.VendorExtraKeys) sb.Append("appLockEnabled=false distractionFlags=0 ");
            sb.Append("stopped=false notLaunched=false enabled=").Append((int)p.State).Append(" instant=false virtual=false\n");
            sb.Append("      gids=[3003]\n      runtime permissions:\n");
        }
    }

    private static ReadOutput Setting(SimulatedDevice d, ReadRequest.GetSetting s)
    {
        var setting = d.Settings.FirstOrDefault(x => x.Namespace == s.Namespace && x.Key == s.Key);
        if (setting is null || setting.Presence == SettingPresence.LiteralNullOrAbsent) return Ok("null\n");
        if (setting.Presence == SettingPresence.Unsupported)
            return new ReadOutput(ShellOutcome.Exited, "", "settings: command not found\n", 127, null);
        return Ok(setting.Value + "\n");
    }

    private static string Hash(string id, int salt)
    {
        uint h = 2166136261;
        foreach (var c in id + salt.ToString(CultureInfo.InvariantCulture)) h = (h ^ c) * 16777619;
        return h.ToString("x7", CultureInfo.InvariantCulture)[..7];
    }
}
