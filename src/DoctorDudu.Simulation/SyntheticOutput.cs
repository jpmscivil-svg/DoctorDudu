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
        ReadRequest.GetSetting s => Setting(d, s),
        ReadRequest.MemInfo => Ok($"MemTotal:        {d.MemTotalKb} kB\nMemFree:          {d.MemAvailableKb / 3} kB\nMemAvailable:     {d.MemAvailableKb} kB\nBuffers:           20480 kB\nCached:           {d.MemAvailableKb / 2} kB\n"),
        ReadRequest.DataStorage => Ok($"Filesystem     1K-blocks    Used Available Use% Mounted on\n/dev/block/dm-2 {d.DataSizeKb} {d.DataUsedKb} {d.DataSizeKb - d.DataUsedKb} {d.DataUsedKb * 100 / d.DataSizeKb}% /data\n"),
        ReadRequest.Thermal => d.ThermalStatus is null
            ? new ReadOutput(ShellOutcome.Exited, "", "Can't find service: thermalservice\n", 1, null)
            : Ok($"IsStatusOverride: false\nThermal Status: {d.ThermalStatus}\nCached temperatures:\n"),
        ReadRequest.IdentityDigest i => Ok(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Transport.Adb.ShellCommand.IdentityPreimage(i.SaltHex, i.UserId, SyntheticAndroidId(d))))) + "  -\n"),
        _ => throw new ReadDeniedException("Not a registered read."),
    };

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
        _ => "",
    };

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

    private static void AppendBlock(StringBuilder sb, SimulatedDevice d, SimulatedPackage p, string hash, bool includeUser)
    {
        var flags = p.IsSystem ? "[ SYSTEM HAS_CODE ALLOW_CLEAR_USER_DATA ]" : "[ HAS_CODE ALLOW_CLEAR_USER_DATA ALLOW_BACKUP ]";
        sb.Append("  Package [").Append(p.PackageId).Append("] (").Append(hash).Append("):\n");
        sb.Append("    userId=10").Append(100 + (int)(Convert.ToUInt32(hash, 16) % 900)).Append('\n');
        sb.Append("    pkg=Package{").Append(hash).Append(' ').Append(p.PackageId).Append("}\n");
        sb.Append("    versionCode=").Append(p.VersionCode).Append(" minSdk=21 targetSdk=").Append(d.Sdk).Append('\n');
        sb.Append("    versionName=").Append(p.VersionName).Append('\n');
        sb.Append("    flags=").Append(flags).Append('\n');
        sb.Append("    pkgFlags=").Append(flags).Append('\n');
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
