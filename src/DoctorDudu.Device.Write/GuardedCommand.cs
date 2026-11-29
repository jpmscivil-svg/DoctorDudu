using System.Globalization;
using System.Text.RegularExpressions;
using DoctorDudu.Application;
using DoctorDudu.Domain;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Device.Write;

/// <summary>
/// The only device-changing command in Doctor Dudu: one fixed shell template, run as a two-step session
/// (v0.4 COMMIT protocol; DD-081, DD-103, DD-104, DD-107).
/// <list type="number">
/// <item>On the box: check identity, firmware and boot (function <c>g</c>). Print the app's full package block and
/// the "key" (function <c>k</c>: the app's stable package lines plus the keyboard, accessibility and Home settings),
/// then a ready line, and wait at most <see cref="WaitSeconds"/> seconds for one complete line on stdin.</item>
/// <item>On the host: parse what was printed with the strict scan parser; COMMIT only for the exact approved state,
/// a still-valid confirmation and no protected role.</item>
/// <item>On the box, only for exactly "COMMIT &lt;nonce&gt;": check identity, firmware and boot again and re-read the
/// key; only if it is byte-for-byte unchanged run ONE change, then read the app back and list the user's packages
/// with the exit code of each step. Otherwise print STALE and exit 6 (nothing changed).</item>
/// </list>
/// Every frame line carries a random per-session tag, so nothing the app or Android prints can imitate one.
/// End of input, a partial line, a wrong line or the wait running out all end in ABORTED (exit 5) with nothing changed.
/// What remains is the short gap between the box's last re-check and the change itself, which the public shell
/// cannot close; it is documented, not claimed away.
/// Only enabled-state changes run through this template in this version: removal, put-back and background changes
/// need their own lab qualification first (GPT review 23).
/// </summary>
public static partial class GuardedCommand
{
    public const string RefusedMarker = "DD_GUARD_MISMATCH";

    /// <summary>How long the box waits for the host's decision before giving up on its own (DD-104).</summary>
    public const int WaitSeconds = 30;

    public static string Frame(string name, string tag) => "DD_" + name + "_" + tag;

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

    /// <summary>The verbs this template runs. Everything else is refused before anything is built.</summary>
    public static bool Supports(ChangeVerb verb) => verb is ChangeVerb.SwitchOff or ChangeVerb.SwitchOnEnabled or ChangeVerb.SwitchOnDefault;

    /// <summary>Android 9's exact success reply for each verb (PackageManagerShellCommand.runSetEnabledSetting).</summary>
    public static string ExpectedReply(ChangeVerb verb, string packageId) => verb switch
    {
        ChangeVerb.SwitchOff => $"Package {packageId} new state: disabled-user",
        ChangeVerb.SwitchOnEnabled => $"Package {packageId} new state: enabled",
        ChangeVerb.SwitchOnDefault => $"Package {packageId} new state: default",
        _ => throw new ArgumentOutOfRangeException(nameof(verb)),
    };

    /// <summary>The enabled state each verb leads to.</summary>
    public static EnabledState TargetOf(ChangeVerb verb) => verb switch
    {
        ChangeVerb.SwitchOff => EnabledState.DisabledUser,
        ChangeVerb.SwitchOnEnabled => EnabledState.Enabled,
        ChangeVerb.SwitchOnDefault => EnabledState.Default,
        _ => throw new ArgumentOutOfRangeException(nameof(verb)),
    };

    public static ShellCommand Build(string saltHex, string deviceDigestHex, string buildFingerprint, string bootId, ChangeVerb verb, string packageId,
        string nonce, string tag, int userId = 0)
    {
        if (!Hex(saltHex, 64) || !Hex(deviceDigestHex, 64)) throw new ArgumentException("Bad identity values.");
        if (!Fingerprint().IsMatch(buildFingerprint)) throw new ArgumentException("Unexpected characters in the firmware fingerprint.", nameof(buildFingerprint));
        if (!BootId().IsMatch(bootId)) throw new ArgumentException("Bad boot id.", nameof(bootId));
        if (!Hex(nonce, 32)) throw new ArgumentException("Bad nonce.", nameof(nonce));
        if (!Hex(tag, 16)) throw new ArgumentException("Bad frame tag.", nameof(tag));
        if (!Supports(verb)) throw new ArgumentException("This kind of change is not available until it has its own lab qualification.", nameof(verb));
        PackageId.Require(packageId);
        if (userId is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(userId));
        var u = userId.ToString(CultureInfo.InvariantCulture);
        var p = packageId;
        string F(string name) => Frame(name, tag);
        var text =
            $"g(){{ d=$(printf %s \"{ShellCommand.IdentityPrefix}|user={u}|salt={saltHex}|id=$(settings get --user {u} secure android_id)\" | sha256sum); " +
            $"[ \"${{d%% *}}\" = \"{deviceDigestHex}\" ] && [ \"$(getprop ro.build.fingerprint)\" = \"{buildFingerprint}\" ] && [ \"$(cat /proc/sys/kernel/random/boot_id)\" = \"{bootId}\" ]; }}; " +
            // k: the key of ONE package capture given as $1 (DD-113), plus the three role reads, each checked (DD-114).
            $"k(){{ printf '%s\\n' \"$1\" | grep -E '^ *(versionCode|codePath|pkgFlags|firstInstallTime|lastUpdateTime)=|^ *User {u}: ' || return 1; " +
            $"i=$(settings get --user {u} secure default_input_method) || return 1; a=$(settings get --user {u} secure enabled_accessibility_services) || return 1; " +
            $"h=$(cmd package resolve-activity --brief --user {u} -a android.intent.action.MAIN -c android.intent.category.HOME) || return 1; " +
            // The installed set, so a protected dependant installed meanwhile is caught by the box itself (DD-115).
            $"l=$(pm list packages --user {u}) || return 1; " +
            $"echo {F("IME")}; printf '%s\\n' \"$i\"; echo {F("A11Y")}; printf '%s\\n' \"$a\"; echo {F("HOME")}; printf '%s\\n' \"$h\"; echo {F("PKGS")}; printf '%s\\n' \"$l\" | sha256sum; }}; " +
            $"if g; then s0=$(dumpsys package {p}); e=$?; echo {F("STATE")}; printf '%s\\n' \"$s0\"; echo {F("STATE_END")} $e; " +
            $"k0=$(k \"$s0\"); x=$?; echo {F("KEY")} $x; printf '%s\\n' \"$k0\"; echo {F("READY")}; " +
            $"if read -r -t {WaitSeconds.ToString(CultureInfo.InvariantCulture)} c && [ \"$c\" = \"COMMIT {nonce}\" ]; then " +
            $"if g; then " +
            $"if [ $e -eq 0 ] && [ $x -eq 0 ] && s1=$(dumpsys package {p}) && k1=$(k \"$s1\") && [ \"$k1\" = \"$k0\" ]; then echo {F("GO")}; pm {VerbText(verb)} --user {u} {p}; echo {F("POST")} $?; " +
            $"echo {F("AFTER")}; dumpsys package {p}; echo {F("AFTER_END")} $?; " +
            $"l=$(pm list packages --user {u}); echo {F("LISTED")} $? $(printf '%s\\n' \"$l\" | grep -c .) $(printf '%s\\n' \"$l\" | grep -cxF package:{p}); echo {F("END")}; " +
            $"else echo {F("STALE")}; exit 6; fi; " +
            $"else echo {F("REGUARD")}; exit 7; fi; " +
            $"else echo {F("ABORTED")}; exit 5; fi; " +
            $"else echo {RefusedMarker}_{tag}; exit 3; fi";
        return ShellCommand.FromVerifiedTemplate("guarded-change", text, t => Pattern().IsMatch(t));
    }

    public static bool Matches(string text) => Pattern().IsMatch(text);

    private static bool Hex(string s, int length) => s is not null && s.Length == length && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    [GeneratedRegex(@"\A[A-Za-z0-9._/:-]{1,160}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Fingerprint();

    [GeneratedRegex(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex BootId();

    private const string Pkg = @"[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+";

    // The exact template, with every variable part constrained. Back-references keep user, app and tag the same throughout.
    [GeneratedRegex(
        @"\Ag\(\)\{ d=\$\(printf %s ""DoctorDudu/identity/v2\|user=(?<u>0|[1-9][0-9]{0,3})\|salt=[0-9a-f]{64}\|id=\$\(settings get --user \k<u> secure android_id\)"" \| sha256sum\); " +
        @"\[ ""\$\{d%% \*\}"" = ""[0-9a-f]{64}"" \] && \[ ""\$\(getprop ro\.build\.fingerprint\)"" = ""[A-Za-z0-9._/:-]{1,160}"" \] && \[ ""\$\(cat /proc/sys/kernel/random/boot_id\)"" = ""[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"" \]; \}; " +
        @"k\(\)\{ printf '%s\\n' ""\$1"" \| grep -E '\^ \*\(versionCode\|codePath\|pkgFlags\|firstInstallTime\|lastUpdateTime\)=\|\^ \*User \k<u>: ' \|\| return 1; " +
        @"i=\$\(settings get --user \k<u> secure default_input_method\) \|\| return 1; a=\$\(settings get --user \k<u> secure enabled_accessibility_services\) \|\| return 1; " +
        @"h=\$\(cmd package resolve-activity --brief --user \k<u> -a android\.intent\.action\.MAIN -c android\.intent\.category\.HOME\) \|\| return 1; " +
        @"l=\$\(pm list packages --user \k<u>\) \|\| return 1; " +
        @"echo DD_IME_(?<t>[0-9a-f]{16}); printf '%s\\n' ""\$i""; echo DD_A11Y_\k<t>; printf '%s\\n' ""\$a""; echo DD_HOME_\k<t>; printf '%s\\n' ""\$h""; echo DD_PKGS_\k<t>; printf '%s\\n' ""\$l"" \| sha256sum; \}; " +
        @"if g; then s0=\$\(dumpsys package (?<p>" + Pkg + @")\); e=\$\?; echo DD_STATE_\k<t>; printf '%s\\n' ""\$s0""; echo DD_STATE_END_\k<t> \$e; " +
        @"k0=\$\(k ""\$s0""\); x=\$\?; echo DD_KEY_\k<t> \$x; printf '%s\\n' ""\$k0""; echo DD_READY_\k<t>; " +
        @"if read -r -t 30 c && \[ ""\$c"" = ""COMMIT [0-9a-f]{32}"" \]; then " +
        @"if g; then " +
        @"if \[ \$e -eq 0 \] && \[ \$x -eq 0 \] && s1=\$\(dumpsys package \k<p>\) && k1=\$\(k ""\$s1""\) && \[ ""\$k1"" = ""\$k0"" \]; then echo DD_GO_\k<t>; pm (?:disable-user|enable|default-state) --user \k<u> \k<p>; echo DD_POST_\k<t> \$\?; " +
        @"echo DD_AFTER_\k<t>; dumpsys package \k<p>; echo DD_AFTER_END_\k<t> \$\?; " +
        @"l=\$\(pm list packages --user \k<u>\); echo DD_LISTED_\k<t> \$\? \$\(printf '%s\\n' ""\$l"" \| grep -c \.\) \$\(printf '%s\\n' ""\$l"" \| grep -cxF package:\k<p>\); echo DD_END_\k<t>; " +
        @"else echo DD_STALE_\k<t>; exit 6; fi; " +
        @"else echo DD_REGUARD_\k<t>; exit 7; fi; " +
        @"else echo DD_ABORTED_\k<t>; exit 5; fi; " +
        @"else echo DD_GUARD_MISMATCH_\k<t>; exit 3; fi\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
