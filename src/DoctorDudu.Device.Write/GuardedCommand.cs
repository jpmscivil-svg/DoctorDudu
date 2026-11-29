using System.Globalization;
using System.Text.RegularExpressions;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Device.Write;

/// <summary>
/// The only device-changing command in Doctor Dudu: one fixed shell template, run as a two-step session (DD-081/082).
/// On the box it (1) recomputes the identity digest and checks the firmware fingerprint and the boot id of this
/// session; (2) prints the app's full package block and a ready line, then waits for one line on stdin;
/// (3) only if that line is exactly "COMMIT &lt;approval nonce&gt;" runs ONE change, prints its exit code, and prints
/// the app's block and its listing again (the read-back, same session). Doctor Dudu sends COMMIT only after
/// parsing step 2 with the same strict parser as the scans and finding the exact approved state; otherwise it
/// sends ABORT. End-of-file (Doctor Dudu gone) also changes nothing. Exit 3: identity/firmware/boot mismatch;
/// exit 5: not committed. The remaining race (another tool changing the app between step 2 and step 3, well
/// under a second) is documented, not claimed away.
/// </summary>
public static partial class GuardedCommand
{
    public const string RefusedMarker = "DD_GUARD_MISMATCH";
    public const string StateMarker = "DD_STATE";
    public const string ReadyMarker = "DD_READY";
    public const string AbortedMarker = "DD_ABORTED";
    public const string DoneMarker = "DD_POST";
    public const string AfterMarker = "DD_AFTER";
    public const string ListedMarker = "DD_LISTED";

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

    /// <summary>The one command line for each verb. Always for one user (never all users), never with -k or other options. Nothing is stopped or killed (DD-069).</summary>
    private static string Action(ChangeVerb verb, string u, string packageId) => verb switch
    {
        ChangeVerb.PutBack => $"cmd package install-existing --user {u} {packageId}",
        ChangeVerb.BlockBackground => $"cmd appops set --user {u} {packageId} RUN_ANY_IN_BACKGROUND ignore",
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
        ChangeVerb.BlockBackground or ChangeVerb.BackgroundDefault or ChangeVerb.BackgroundAllow => "",
        _ => throw new ArgumentOutOfRangeException(nameof(verb)),
    };

    public static ShellCommand Build(string saltHex, string deviceDigestHex, string buildFingerprint, string bootId, ChangeVerb verb, string packageId,
        string nonce, int userId = 0)
    {
        if (!Hex64(saltHex) || !Hex64(deviceDigestHex)) throw new ArgumentException("Bad identity values.");
        if (!Fingerprint().IsMatch(buildFingerprint)) throw new ArgumentException("Unexpected characters in the firmware fingerprint.", nameof(buildFingerprint));
        if (!BootId().IsMatch(bootId)) throw new ArgumentException("Bad boot id.", nameof(bootId));
        if (nonce is not { Length: 32 } || !nonce.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))) throw new ArgumentException("Bad nonce.", nameof(nonce));
        PackageId.Require(packageId);
        if (userId is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(userId));
        var u = userId.ToString(CultureInfo.InvariantCulture);
        var text =
            $"d=$(printf %s \"{ShellCommand.IdentityPrefix}|user={u}|salt={saltHex}|id=$(settings get --user {u} secure android_id)\" | sha256sum); " +
            $"if [ \"${{d%% *}}\" = \"{deviceDigestHex}\" ] && [ \"$(getprop ro.build.fingerprint)\" = \"{buildFingerprint}\" ] && [ \"$(cat /proc/sys/kernel/random/boot_id)\" = \"{bootId}\" ]; " +
            $"then echo {StateMarker}; dumpsys package {packageId}; echo {ReadyMarker}; read -r c; " +
            $"if [ \"$c\" = \"COMMIT {nonce}\" ]; then {Action(verb, u, packageId)}; echo {DoneMarker} $?; echo {AfterMarker}; dumpsys package {packageId}; " +
            $"echo {ListedMarker}; pm list packages --user {u} -u | grep -cxF package:{packageId}; " +
            $"else echo {AbortedMarker}; exit 5; fi; else echo {RefusedMarker}; exit 3; fi";
        return ShellCommand.FromVerifiedTemplate("guarded-change", text, t => Pattern().IsMatch(t));
    }

    public static bool Matches(string text) => Pattern().IsMatch(text);

    private static bool Hex64(string s) => s is { Length: 64 } && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    [GeneratedRegex(@"\A[A-Za-z0-9._/:-]{1,160}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Fingerprint();

    [GeneratedRegex(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex BootId();

    private const string Pkg = @"[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+";

    [GeneratedRegex(@"\Ad=\$\(printf %s ""DoctorDudu/identity/v2\|user=(?<u>0|[1-9][0-9]{0,3})\|salt=[0-9a-f]{64}\|id=\$\(settings get --user \k<u> secure android_id\)"" \| sha256sum\); " +
                    @"if \[ ""\$\{d%% \*\}"" = ""[0-9a-f]{64}"" \] && \[ ""\$\(getprop ro\.build\.fingerprint\)"" = ""[A-Za-z0-9._/:-]{1,160}"" \] && \[ ""\$\(cat /proc/sys/kernel/random/boot_id\)"" = ""[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"" \]; " +
                    @"then echo DD_STATE; dumpsys package (?<p>" + Pkg + @"); echo DD_READY; read -r c; " +
                    @"if \[ ""\$c"" = ""COMMIT [0-9a-f]{32}"" \]; then " +
                    @"(?:(?:pm (?:disable-user|enable|default-state|uninstall)|cmd package install-existing) --user \k<u> \k<p>" +
                    @"|cmd appops set --user \k<u> \k<p> RUN_ANY_IN_BACKGROUND (?:allow|default|ignore)); echo DD_POST \$\?; echo DD_AFTER; dumpsys package \k<p>; " +
                    @"echo DD_LISTED; pm list packages --user \k<u> -u \| grep -cxF package:\k<p>; " +
                    @"else echo DD_ABORTED; exit 5; fi; else echo DD_GUARD_MISMATCH; exit 3; fi\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
