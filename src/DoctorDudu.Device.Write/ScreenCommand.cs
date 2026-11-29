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
        _ => throw new ArgumentOutOfRangeException(nameof(screen)),
    };

    public static ShellCommand Build(string saltHex, string deviceDigestHex, DeviceScreen screen, int userId = 0)
    {
        if (!Hex64(saltHex) || !Hex64(deviceDigestHex)) throw new ArgumentException("Bad identity values.");
        if (userId is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(userId));
        var u = userId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var text =
            $"d=$(printf %s \"{ShellCommand.IdentityPrefix}|user={u}|salt={saltHex}|id=$(settings get --user {u} secure android_id)\" | sha256sum); " +
            $"if [ \"${{d%% *}}\" = \"{deviceDigestHex}\" ]; then am start --user {u} -a {IntentAction(screen)}; else echo {GuardedCommand.RefusedMarker}; exit 3; fi";
        return ShellCommand.FromVerifiedTemplate("open-screen", text, t => Pattern().IsMatch(t));
    }

    /// <summary>Android 9's am prints "Starting: Intent { act=... }" on success and "Error: Activity not started, ..." when nothing handles it.</summary>
    public static bool Opened(int? exitCode, string stdout, string stderr) =>
        exitCode == 0 && stdout.StartsWith("Starting: Intent", StringComparison.Ordinal)
        && !stdout.Contains("Error", StringComparison.Ordinal) && !stderr.Contains("Error", StringComparison.Ordinal);

    public static bool Matches(string text) => Pattern().IsMatch(text);

    private static bool Hex64(string s) => s is { Length: 64 } && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    [GeneratedRegex(@"\Ad=\$\(printf %s ""DoctorDudu/identity/v2\|user=(?<u>0|[1-9][0-9]{0,3})\|salt=[0-9a-f]{64}\|id=\$\(settings get --user \k<u> secure android_id\)"" \| sha256sum\); " +
                    @"if \[ ""\$\{d%% \*\}"" = ""[0-9a-f]{64}"" \]; then am start --user \k<u> -a android\.settings\.(?:SYSTEM_UPDATE_SETTINGS|DEVICE_INFO_SETTINGS); else echo DD_GUARD_MISMATCH; exit 3; fi\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
