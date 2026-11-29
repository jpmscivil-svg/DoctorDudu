using System.Text.RegularExpressions;
using DoctorDudu.Android.Read;
using DoctorDudu.Device.Write;
using DoctorDudu.Domain;
using DoctorDudu.Simulation;

namespace DoctorDudu.Tests;

/// <summary>
/// DD-113/114/116: the strict grammar of a guarded session's output, on every platform. Each malformed variant is refused
/// before COMMIT (ABORT) or read as Malformed after it (UNKNOWN), never as a clean "nothing changed".
/// </summary>
public static class TranscriptTests
{
    private const string Pkg = "com.demo.oem.analytics";
    private static readonly string Tag = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("tag"u8))[..16];
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow;

    private static string Dump() => SyntheticOutput.Render(DemoFleet.CreateBoxA(), new ReadRequest.DumpPackage(Pkg)).Stdout.TrimEnd('\n') + "\n";

    private static string KeyOf(string dump) =>
        string.Concat(dump.Split('\n').Where(l => Regex.IsMatch(l, @"^ *(versionCode|codePath|pkgFlags|firstInstallTime|lastUpdateTime)=|^ *User 0: ")).Select(l => l + "\n"));

    private const string Digest = "7777777777777777777777777777777777777777777777777777777777777777  -\n";

    private const string Home = "priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true\ncom.google.android.tvlauncher/.MainActivity\n";

    /// <summary>A valid challenge exactly as template v3 prints it.</summary>
    private static string Challenge(string? dump = null, string? key = null, string stateEnd = "0", string keyExit = "0", string ime = "null\n", string a11y = "null\n", string home = Home, string pkgs = Digest)
    {
        var d = dump ?? Dump();
        return $"DD_STATE_{Tag}\n{d}DD_STATE_END_{Tag} {stateEnd}\nDD_KEY_{Tag} {keyExit}\n{key ?? KeyOf(d)}" +
               $"DD_IME_{Tag}\n{ime}DD_A11Y_{Tag}\n{a11y}DD_HOME_{Tag}\n{home}DD_PKGS_{Tag}\n{pkgs}DD_READY_{Tag}\n";
    }

    private static string Done(string listed = "0 25 1", string post = "0") =>
        $"DD_GO_{Tag}\nPackage {Pkg} new state: disabled-user\nDD_POST_{Tag} {post}\nDD_AFTER_{Tag}\n{Dump()}DD_AFTER_END_{Tag} 0\nDD_LISTED_{Tag} {listed}\nDD_END_{Tag}\n";

    [Test("DD-113")]
    public static void A_valid_challenge_is_read_and_its_key_must_come_from_the_same_capture()
    {
        var ok = GuardedTranscript.ReadChallenge(Challenge(), Tag, Pkg, At);
        Check.Equal(null, ok.Problem, ok.Problem ?? "");
        Check.True(ok.Roles!.Contains("com.google.android.tvlauncher"), "Home holder read");

        var other = Dump().Replace(" enabled=0", " enabled=1", StringComparison.Ordinal);
        foreach (var (what, text) in new[]
        {
            ("key from another capture", Challenge(key: KeyOf(other))),
            ("key line missing", Challenge(key: string.Concat(KeyOf(Dump()).Split('\n').Where(l => !l.Contains("codePath=", StringComparison.Ordinal) && l.Length > 0).Select(l => l + "\n")))),
            ("install fields missing from the state", Challenge(dump: Regex.Replace(Dump(), @"    (codePath|firstInstallTime|lastUpdateTime)=.*\n", ""))),
            ("state read failed", Challenge(stateEnd: "1")),
            ("key or role read failed", Challenge(keyExit: "1")),
            ("key exit missing", Challenge().Replace($"DD_KEY_{Tag} 0", $"DD_KEY_{Tag}", StringComparison.Ordinal)),
            ("extra argument", Challenge().Replace($"DD_STATE_END_{Tag} 0", $"DD_STATE_END_{Tag} 0 0", StringComparison.Ordinal)),
            ("repeated frame", Challenge().Replace($"DD_IME_{Tag}\n", $"DD_IME_{Tag}\nDD_IME_{Tag}\n", StringComparison.Ordinal)),
            ("unknown tagged frame", Challenge().Replace($"DD_READY_{Tag}", $"DD_EXTRA_{Tag}\nDD_READY_{Tag}", StringComparison.Ordinal)),
            ("tag inside other text", Challenge().Replace("    versionName=", $"    versionName=DD_GO_{Tag} ", StringComparison.Ordinal)),
            ("out of order", Challenge().Replace($"DD_IME_{Tag}\nnull\nDD_A11Y_{Tag}\nnull\n", $"DD_A11Y_{Tag}\nnull\nDD_IME_{Tag}\nnull\n", StringComparison.Ordinal)),
            ("output before the state", "hello\n" + Challenge()),
            ("not ending on the ready line", Challenge() + "x"),
            ("installed-set digest missing", Challenge(pkgs: "")),
            ("installed-set digest malformed", Challenge(pkgs: "sha256sum: not found\n")),
            ("installed-set digest with extra lines", Challenge(pkgs: Digest + Digest)),
        })
            Check.True(GuardedTranscript.ReadChallenge(text, Tag, Pkg, At).Problem is not null, what);
    }

    [Test("DD-114")]
    public static void Role_answers_that_are_not_clearly_understood_are_refused()
    {
        foreach (var (what, ime, a11y, home) in new[]
        {
            ("blank keyboard", "\n", "null\n", Home),
            ("keyboard not a component", "com.example.ime\n", "null\n", Home),
            ("keyboard on two lines", "com.a/.Ime\ncom.b/.Ime\n", "null\n", Home),
            ("accessibility not a component", "null\n", "com.a/.Svc:garbage\n", Home),
            ("resolver for Home", "null\n", "null\n", "priority=0\nandroid/com.android.internal.app.ResolverActivity\n"),
            ("no Home", "null\n", "null\n", "No activity found\n"),
            ("empty Home", "null\n", "null\n", "\n"),
            ("two Home components", "null\n", "null\n", "com.a/.Main\ncom.b/.Main\n"),
            ("Home with stray lines", "null\n", "null\n", "priority=0\nwarning\ncom.a/.Main\n"),
            ("Home not a component", "null\n", "null\n", "priority=0\nError: something\n"),
        })
        {
            Check.True(ProtectedRoles.ParseStrict(ime, a11y, home).Problem is not null, what);
            Check.True(GuardedTranscript.ReadChallenge(Challenge(ime: ime, a11y: a11y, home: home), Tag, Pkg, At).Problem is not null, what + " (in a session)");
        }
        var (roles, problem) = ProtectedRoles.ParseStrict("com.a/.Ime\n", "com.b/.Svc:com.c/com.c.Svc\n", "com.d/.Main\n");
        Check.Equal(null, problem);
        Check.True(roles!.SetEquals(["com.a", "com.b", "com.c", "com.d"]), "all four holders");
        Check.Equal(null, ProtectedRoles.ParseStrict("null", "", Home).Problem, "an empty accessibility list is a documented none");
    }

    [Test("DD-116")]
    public static void Only_exact_endings_after_COMMIT_are_clean_and_everything_else_is_malformed()
    {
        var c = Challenge();
        Check.Equal(GuardedTranscript.Ending.Completed, GuardedTranscript.ReadCompletion(c + Done(), Tag, Pkg, At).Ending);
        Check.Equal(GuardedTranscript.Ending.Stale, GuardedTranscript.ReadCompletion(c + $"DD_STALE_{Tag}\n", Tag, Pkg, At).Ending);
        Check.Equal(GuardedTranscript.Ending.Reguard, GuardedTranscript.ReadCompletion(c + $"DD_REGUARD_{Tag}\n", Tag, Pkg, At).Ending);
        Check.Equal(GuardedTranscript.Ending.Aborted, GuardedTranscript.ReadCompletion(c + $"DD_ABORTED_{Tag}\n", Tag, Pkg, At).Ending);
        foreach (var (what, tail) in new[]
        {
            ("POST before STALE", $"DD_POST_{Tag} 0\nDD_STALE_{Tag}\n"),
            ("STALE with an argument", $"DD_STALE_{Tag} 0\n"),
            ("stray output before STALE", $"oops\nDD_STALE_{Tag}\n"),
            ("output after STALE", $"DD_STALE_{Tag}\nmore\n"),
            ("STALE and REGUARD", $"DD_STALE_{Tag}\nDD_REGUARD_{Tag}\n"),
            ("GO then STALE", $"DD_GO_{Tag}\nDD_STALE_{Tag}\n"),
            ("cut after GO", $"DD_GO_{Tag}\n"),
            ("no listing", Done().Replace($"DD_LISTED_{Tag} 0 25 1\n", "", StringComparison.Ordinal)),
            ("listed twice", Done(listed: "0 25 2")),
            ("zero packages listed", Done(listed: "0 0 0")),
            ("more matches than packages", Done(listed: "0 1 1").Replace("0 1 1", "0 0 1", StringComparison.Ordinal)),
            ("output after END", Done() + "late\n"),
            ("repeated POST", Done().Replace($"DD_POST_{Tag} 0\n", $"DD_POST_{Tag} 0\nDD_POST_{Tag} 0\n", StringComparison.Ordinal)),
            ("nothing", ""),
        })
            Check.Equal(GuardedTranscript.Ending.Malformed, GuardedTranscript.ReadCompletion(c + tail, Tag, Pkg, At).Ending, what);
        // A refusal with the app listed exactly zero times is read, but it can never prove "unchanged" (the sender checks Listed).
        var gone = GuardedTranscript.ReadCompletion(c + Done(listed: "0 25 0", post: "1"), Tag, Pkg, At);
        Check.Equal(GuardedTranscript.Ending.Completed, gone.Ending);
        Check.Equal(0, gone.ListMatches!.Value);
    }
}
