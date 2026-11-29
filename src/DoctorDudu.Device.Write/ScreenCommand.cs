using System.Text.RegularExpressions;
using DoctorDudu.Application;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Device.Write;

/// <summary>
/// Opens one fixed settings screen on the TV, for the owner to use with the remote. It changes nothing by itself.
/// Like a change, it runs only if the box's identity digest matches, so the screen opens on the box you picked.
/// Only the screens listed here can be opened; there is no free-form intent.
/// </summary>
public static partial class ScreenCommand
{
    public static string IntentAction(DeviceScreen screen) => screen switch
    {
        DeviceScreen.SystemUpdate => "android.settings.SYSTEM_UPDATE_SETTINGS",
        DeviceScreen.About => "android.settings.DEVICE_INFO_SETTINGS",
        DeviceScreen.AppInfo => "android.settings.APPLICATION_DETAILS_SETTINGS",
        _ => throw new ArgumentOutOfRangeException(nameof(screen)),
    };

    public static ShellCommand Build(string saltHex, string deviceDigestHex, string buildFingerprint, string bootId, DeviceScreen screen, int userId = 0, string? packageId = null)
    {
        if (!Hex64(saltHex) || !Hex64(deviceDigestHex)) throw new ArgumentException("Bad identity values.");
        if (!FpShape().IsMatch(buildFingerprint) || !BootShape().IsMatch(bootId)) throw new ArgumentException("Bad firmware or boot values.");
        if ((screen == DeviceScreen.AppInfo) != (packageId is not null)) throw new ArgumentException("An app screen needs an app, and only it.", nameof(packageId));
        if (packageId is not null) Domain.PackageId.Require(packageId);
        if (userId is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(userId));
        var u = userId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var text =
            $"d=$(printf %s \"{ShellCommand.IdentityPrefix}|user={u}|salt={saltHex}|id=$(settings get --user {u} secure android_id)\" | sha256sum); " +
            $"if [ \"${{d%% *}}\" = \"{deviceDigestHex}\" ]{Session(buildFingerprint, bootId)}; then am start --user {u} -a {IntentAction(screen)}{(packageId is null ? "" : " -d package:" + packageId)}; else echo {GuardedCommand.RefusedMarker}; exit 3; fi";
        return ShellCommand.FromVerifiedTemplate("open-screen", text, t => Pattern().IsMatch(t));
    }

    /// <summary>Android 9's am prints "Starting: Intent { act=... }" on success and "Error: Activity not started, ..." when nothing handles it.</summary>
    public static bool Opened(int? exitCode, string stdout, string stderr) =>
        exitCode == 0 && stdout.StartsWith("Starting: Intent", StringComparison.Ordinal)
        && !stdout.Contains("Error", StringComparison.Ordinal) && !stderr.Contains("Error", StringComparison.Ordinal);

    public static bool Matches(string text) => Pattern().IsMatch(text);

    /// <summary>
    /// Box-wide cache clean-up: "pm trim-caches" asks Android to free space by deleting app caches (temporary files
    /// apps rebuild; never app data). Asking for far more space than exists means every cache is cleared.
    /// Runs only if the identity digest matches. Prints nothing on success.
    /// </summary>
    public static ShellCommand FreeAppCaches(string saltHex, string deviceDigestHex, string buildFingerprint, string bootId, int userId = 0)
    {
        if (!Hex64(saltHex) || !Hex64(deviceDigestHex)) throw new ArgumentException("Bad identity values.");
        if (!FpShape().IsMatch(buildFingerprint) || !BootShape().IsMatch(bootId)) throw new ArgumentException("Bad firmware or boot values.");
        var u = userId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var text =
            $"d=$(printf %s \"{ShellCommand.IdentityPrefix}|user={u}|salt={saltHex}|id=$(settings get --user {u} secure android_id)\" | sha256sum); " +
            $"if [ \"${{d%% *}}\" = \"{deviceDigestHex}\" ]{Session(buildFingerprint, bootId)}; then pm trim-caches 1000G; else echo {GuardedCommand.RefusedMarker}; exit 3; fi";
        return ShellCommand.FromVerifiedTemplate("free-caches", text, t => CachePattern().IsMatch(t));
    }

    public static bool MatchesFreeCaches(string text) => CachePattern().IsMatch(text);

    /// <summary>The same firmware and the same boot as the scan (DD-071/092): no screen opens on a box that changed.</summary>
    private static string Session(string fp, string boot) =>
        $" && [ \"$(getprop ro.build.fingerprint)\" = \"{fp}\" ] && [ \"$(cat /proc/sys/kernel/random/boot_id)\" = \"{boot}\" ]";

    private const string SessionRegex = @" && \[ ""\$\(getprop ro\.build\.fingerprint\)"" = ""[A-Za-z0-9._/:-]{1,160}"" \] && \[ ""\$\(cat /proc/sys/kernel/random/boot_id\)"" = ""[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"" \]";

    [GeneratedRegex(@"\A[A-Za-z0-9._/:-]{1,160}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FpShape();

    [GeneratedRegex(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex BootShape();

    [GeneratedRegex(@"\Ad=\$\(printf %s ""DoctorDudu/identity/v2\|user=(?<u>0|[1-9][0-9]{0,3})\|salt=[0-9a-f]{64}\|id=\$\(settings get --user \k<u> secure android_id\)"" \| sha256sum\); " +
                    @"if \[ ""\$\{d%% \*\}"" = ""[0-9a-f]{64}"" \]" + SessionRegex + @"; then pm trim-caches 1000G; else echo DD_GUARD_MISMATCH; exit 3; fi\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex CachePattern();

    private static bool Hex64(string s) => s is { Length: 64 } && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    [GeneratedRegex(@"\Ad=\$\(printf %s ""DoctorDudu/identity/v2\|user=(?<u>0|[1-9][0-9]{0,3})\|salt=[0-9a-f]{64}\|id=\$\(settings get --user \k<u> secure android_id\)"" \| sha256sum\); " +
                    @"if \[ ""\$\{d%% \*\}"" = ""[0-9a-f]{64}"" \]" + SessionRegex + @"; then am start --user \k<u> -a android\.settings\.(?:SYSTEM_UPDATE_SETTINGS|DEVICE_INFO_SETTINGS|APPLICATION_DETAILS_SETTINGS -d package:[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+); else echo DD_GUARD_MISMATCH; exit 3; fi\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
