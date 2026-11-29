using System.Globalization;
using System.Text.RegularExpressions;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Device.Write;

/// <summary>
/// The only device-changing command in Doctor Dudu: one fixed shell template. On the box, in one stream, it
/// (1) recomputes the identity digest (same salt as the reads) and compares it with the digest read at discovery,
/// and checks the firmware fingerprint; (2) checks the app is still in the state the owner approved (compare-and-set,
/// DD-064); only then (3) runs exactly one change and prints a completion marker with its exit code. If (1) fails it
/// prints DD_GUARD_MISMATCH and exits 3; if (2) fails it prints DD_STATE_CHANGED and exits 4, having changed nothing.
/// </summary>
public static partial class GuardedCommand
{
    public const string RefusedMarker = "DD_GUARD_MISMATCH";
    public const string StateChangedMarker = "DD_STATE_CHANGED";
    public const string DoneMarker = "DD_POST";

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

    /// <summary>The one command line for each verb. Always for one user (never all users), never with -k or other options.
    /// Nothing is stopped or killed: keeping an app out of the background changes one setting only (DD-069).</summary>
    private static string Action(ChangeVerb verb, string u, string packageId) => verb switch
    {
        ChangeVerb.PutBack => $"cmd package install-existing --user {u} {packageId}",
        ChangeVerb.BlockBackground => $"cmd appops set --user {u} {packageId} RUN_ANY_IN_BACKGROUND ignore",
        ChangeVerb.BackgroundDefault => $"cmd appops set --user {u} {packageId} RUN_ANY_IN_BACKGROUND default",
        ChangeVerb.BackgroundAllow => $"cmd appops set --user {u} {packageId} RUN_ANY_IN_BACKGROUND allow",
        _ => $"pm {VerbText(verb)} --user {u} {packageId}",
    };

    /// <summary>
    /// The on-box check that the app is still as the owner saw it. Uses "pm list packages" with fixed-string,
    /// whole-line matching, so a package id with dots never matches another app.
    /// </summary>
    private static string Expect(ExpectedPackageState expected, string u, string packageId) => expected switch
    {
        ExpectedPackageState.Enabled => $"pm list packages --user {u} -e | grep -qxF package:{packageId}",
        ExpectedPackageState.Disabled => $"pm list packages --user {u} -d | grep -qxF package:{packageId}",
        ExpectedPackageState.Installed => $"pm list packages --user {u} | grep -qxF package:{packageId}",
        ExpectedPackageState.RemovedForUser => $"! pm list packages --user {u} | grep -qxF package:{packageId} && pm list packages --user {u} -u | grep -qxF package:{packageId}",
        _ => throw new ArgumentOutOfRangeException(nameof(expected)),
    };

    /// <summary>Android 9's exact success reply for each verb (PackageManagerShellCommand: runSetEnabledSetting, runUninstall, runInstallExisting).</summary>
    public static string ExpectedReply(ChangeVerb verb, string packageId, int userId = 0) => verb switch
    {
        ChangeVerb.SwitchOff => $"Package {packageId} new state: disabled-user",
        ChangeVerb.SwitchOnEnabled => $"Package {packageId} new state: enabled",
        ChangeVerb.SwitchOnDefault => $"Package {packageId} new state: default",
        ChangeVerb.Remove => "Success",
        ChangeVerb.PutBack => $"Package {packageId} installed for user: {userId.ToString(CultureInfo.InvariantCulture)}",
        // "cmd appops set" prints nothing on success; the read-back decides.
        ChangeVerb.BlockBackground or ChangeVerb.BackgroundDefault or ChangeVerb.BackgroundAllow => "",
        _ => throw new ArgumentOutOfRangeException(nameof(verb)),
    };

    public static ShellCommand Build(string saltHex, string deviceDigestHex, string buildFingerprint, ChangeVerb verb, string packageId,
        ExpectedPackageState expected, int userId = 0)
    {
        if (!Hex64(saltHex) || !Hex64(deviceDigestHex)) throw new ArgumentException("Bad identity values.");
        if (!Fingerprint().IsMatch(buildFingerprint)) throw new ArgumentException("Unexpected characters in the firmware fingerprint.", nameof(buildFingerprint));
        PackageId.Require(packageId);
        if (userId is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(userId));
        var u = userId.ToString(CultureInfo.InvariantCulture);
        var text =
            $"d=$(printf %s \"{ShellCommand.IdentityPrefix}|user={u}|salt={saltHex}|id=$(settings get --user {u} secure android_id)\" | sha256sum); " +
            $"if [ \"${{d%% *}}\" = \"{deviceDigestHex}\" ] && [ \"$(getprop ro.build.fingerprint)\" = \"{buildFingerprint}\" ]; " +
            $"then if {Expect(expected, u, packageId)}; then {Action(verb, u, packageId)}; echo {DoneMarker} $?; " +
            $"else echo {StateChangedMarker}; exit 4; fi; else echo {RefusedMarker}; exit 3; fi";
        return ShellCommand.FromVerifiedTemplate("guarded-change", text, t => Pattern().IsMatch(t));
    }

    public static bool Matches(string text) => Pattern().IsMatch(text);

    private static bool Hex64(string s) => s is { Length: 64 } && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    [GeneratedRegex(@"\A[A-Za-z0-9._/:-]{1,160}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Fingerprint();

    private const string Pkg = @"[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+";

    [GeneratedRegex(@"\Ad=\$\(printf %s ""DoctorDudu/identity/v2\|user=(?<u>0|[1-9][0-9]{0,3})\|salt=[0-9a-f]{64}\|id=\$\(settings get --user \k<u> secure android_id\)"" \| sha256sum\); " +
                    @"if \[ ""\$\{d%% \*\}"" = ""[0-9a-f]{64}"" \] && \[ ""\$\(getprop ro\.build\.fingerprint\)"" = ""[A-Za-z0-9._/:-]{1,160}"" \]; " +
                    @"then if (?:pm list packages --user \k<u>(?: -e| -d)? \| grep -qxF package:(?<p>" + Pkg + @")" +
                    @"|! pm list packages --user \k<u> \| grep -qxF package:(?<p>" + Pkg + @") && pm list packages --user \k<u> -u \| grep -qxF package:\k<p>); " +
                    @"then (?:(?:pm (?:disable-user|enable|default-state|uninstall)|cmd package install-existing) --user \k<u> \k<p>" +
                    @"|cmd appops set --user \k<u> \k<p> RUN_ANY_IN_BACKGROUND (?:allow|default|ignore)); echo DD_POST \$\?; " +
                    @"else echo DD_STATE_CHANGED; exit 4; fi; else echo DD_GUARD_MISMATCH; exit 3; fi\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
