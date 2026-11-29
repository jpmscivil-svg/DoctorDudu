using System.Globalization;
using System.Text.RegularExpressions;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Device.Write;

/// <summary>
/// The only device-changing command in Doctor Dudu: one fixed shell template. On the box, it first recomputes
/// the identity digest (same salt as the reads) and compares it with the digest read at discovery, and checks
/// the firmware fingerprint; only if both match does it run exactly one package-state change. Otherwise it
/// prints a marker and exits 3 having changed nothing. Verbs are limited to the four allowed transitions.
/// </summary>
public static partial class GuardedCommand
{
    public const string RefusedMarker = "DD_GUARD_MISMATCH";

    public static string VerbText(ChangeVerb verb) => verb switch
    {
        ChangeVerb.SwitchOff => "disable-user",
        ChangeVerb.SwitchOnEnabled => "enable",
        ChangeVerb.SwitchOnDefault => "default-state",
        ChangeVerb.Remove => "uninstall",
        ChangeVerb.PutBack => "install-existing",
        ChangeVerb.BlockBackground => "background-ignore",
        ChangeVerb.BackgroundDefault => "background-default",
        ChangeVerb.BackgroundAllow => "background-allow",
        _ => throw new ArgumentOutOfRangeException(nameof(verb)),
    };

    /// <summary>The one command line for each verb. Always for one user (never all users), never with -k or other options.</summary>
    private static string Action(ChangeVerb verb, string u, string packageId) => verb switch
    {
        ChangeVerb.PutBack => $"cmd package install-existing --user {u} {packageId}",
        // Keep out of the background, and stop it now so it leaves memory until it is next opened.
        ChangeVerb.BlockBackground => $"cmd appops set --user {u} {packageId} RUN_ANY_IN_BACKGROUND ignore && am force-stop --user {u} {packageId}",
        ChangeVerb.BackgroundDefault => $"cmd appops set --user {u} {packageId} RUN_ANY_IN_BACKGROUND default",
        ChangeVerb.BackgroundAllow => $"cmd appops set --user {u} {packageId} RUN_ANY_IN_BACKGROUND allow",
        _ => $"pm {VerbText(verb)} --user {u} {packageId}",
    };

    /// <summary>Android 9's exact success reply for each verb (PackageManagerShellCommand: runSetEnabledSetting, runUninstall, runInstallExisting).</summary>
    public static string ExpectedReply(ChangeVerb verb, string packageId, int userId = 0) => verb switch
    {
        ChangeVerb.SwitchOff => $"Package {packageId} new state: disabled-user",
        ChangeVerb.SwitchOnEnabled => $"Package {packageId} new state: enabled",
        ChangeVerb.SwitchOnDefault => $"Package {packageId} new state: default",
        ChangeVerb.Remove => "Success",
        ChangeVerb.PutBack => $"Package {packageId} installed for user: {userId.ToString(CultureInfo.InvariantCulture)}",
        // "cmd appops set" and "am force-stop" print nothing on success; the read-back decides.
        ChangeVerb.BlockBackground or ChangeVerb.BackgroundDefault or ChangeVerb.BackgroundAllow => "",
        _ => throw new ArgumentOutOfRangeException(nameof(verb)),
    };

    public static ShellCommand Build(string saltHex, string deviceDigestHex, string buildFingerprint, ChangeVerb verb, string packageId, int userId = 0)
    {
        if (!Hex64(saltHex) || !Hex64(deviceDigestHex)) throw new ArgumentException("Bad identity values.");
        if (!Fingerprint().IsMatch(buildFingerprint)) throw new ArgumentException("Unexpected characters in the firmware fingerprint.", nameof(buildFingerprint));
        PackageId.Require(packageId);
        if (userId is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(userId));
        var u = userId.ToString(CultureInfo.InvariantCulture);
        var text =
            $"d=$(printf %s \"{ShellCommand.IdentityPrefix}|user={u}|salt={saltHex}|id=$(settings get --user {u} secure android_id)\" | sha256sum); " +
            $"if [ \"${{d%% *}}\" = \"{deviceDigestHex}\" ] && [ \"$(getprop ro.build.fingerprint)\" = \"{buildFingerprint}\" ]; " +
            $"then {Action(verb, u, packageId)}; else echo {RefusedMarker}; exit 3; fi";
        return ShellCommand.FromVerifiedTemplate("guarded-change", text, t => Pattern().IsMatch(t));
    }

    public static bool Matches(string text) => Pattern().IsMatch(text);

    private static bool Hex64(string s) => s is { Length: 64 } && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    [GeneratedRegex(@"\A[A-Za-z0-9._/:-]{1,160}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Fingerprint();

    [GeneratedRegex(@"\Ad=\$\(printf %s ""DoctorDudu/identity/v2\|user=(?<u>0|[1-9][0-9]{0,3})\|salt=[0-9a-f]{64}\|id=\$\(settings get --user \k<u> secure android_id\)"" \| sha256sum\); " +
                    @"if \[ ""\$\{d%% \*\}"" = ""[0-9a-f]{64}"" \] && \[ ""\$\(getprop ro\.build\.fingerprint\)"" = ""[A-Za-z0-9._/:-]{1,160}"" \]; " +
                    @"then (?:(?:pm (?:disable-user|enable|default-state|uninstall)|cmd package install-existing) --user \k<u> [A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+" +
                    @"|cmd appops set --user \k<u> (?<p>[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+) RUN_ANY_IN_BACKGROUND (?:allow|default|ignore && am force-stop --user \k<u> \k<p>))" +
                    @"; else echo DD_GUARD_MISMATCH; exit 3; fi\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
