using System.Diagnostics;
using System.Text;
using DoctorDudu.Android.Read;
using DoctorDudu.Simulation;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Tests.Fakes;

/// <summary>
/// G4c lab (L2/L3 without an emulator): runs the guarded template in a REAL mksh (the shell Android uses) behind the
/// fake adb server's shell-v2 framing. Android's own tools (dumpsys, pm, settings, getprop, cmd) are small stub
/// scripts over a state folder made from the simulated box; sha256sum, grep, sed, printf, read and the boot id file
/// are the real ones. Linux only; tests skip where mksh is not installed.
/// </summary>
public sealed class RealShell : IDisposable
{
    public static string? Mksh => new[] { "/usr/bin/mksh", "/bin/mksh" }.FirstOrDefault(File.Exists);

    /// <summary>This machine's real boot id, which the template reads from /proc.</summary>
    public static string HostBootId => File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();

    public string Root { get; private init; } = Path.Combine(Path.GetTempPath(), "dd-realshell-" + Guid.NewGuid().ToString("N"));

    private RealShell() { }

    /// <summary>The same stub box again, as another process left it (L4: the box outlives a crashed Doctor Dudu).</summary>
    public static RealShell Reopen(string root) => new() { Root = root };
    public string State => Path.Combine(Root, "state");
    private string Bin => Path.Combine(Root, "bin");

    public RealShell(SimulatedDevice d)
    {
        Directory.CreateDirectory(Path.Combine(State, "pkgs"));
        Directory.CreateDirectory(Bin);
        File.WriteAllText(Path.Combine(State, "fp"), d.Fingerprint + "\n");
        File.WriteAllText(Path.Combine(State, "android_id"), SyntheticOutput.SyntheticAndroidId(d) + "\n");
        File.WriteAllText(Path.Combine(State, "ime"), "null\n");
        File.WriteAllText(Path.Combine(State, "home"), SyntheticOutput.Render(d, new ReadRequest.HomeActivity(0)).Stdout);
        File.WriteAllText(Path.Combine(State, "list"), SyntheticOutput.Render(d, new ReadRequest.ListPackages(0, PackageListKind.All)).Stdout);
        foreach (var p in d.Packages)
            File.WriteAllText(Path.Combine(State, "pkgs", p.PackageId), SyntheticOutput.Render(d, new ReadRequest.DumpPackage(p.PackageId)).Stdout);
        Stub("getprop", """[ "$1" = ro.build.fingerprint ] && cat "$DD_STATE/fp" """);
        // Each package capture is counted, and an optional hook runs right after it (DD-113: a change between captures).
        Stub("dumpsys", """
            [ "$1" = package ] || exit 0
            echo x >> "$DD_STATE/dumps"
            cat "$DD_STATE/pkgs/$2" 2>/dev/null || printf 'Activity Resolver Table:\n'
            [ -f "$DD_STATE/after-dump" ] && . "$DD_STATE/after-dump"
            exit 0
            """);
        Stub("cmd", """[ "$2" = resolve-activity ] && cat "$DD_STATE/home" """);
        Stub("settings", """
            case "$5" in
              android_id) cat "$DD_STATE/android_id";;
              default_input_method) cat "$DD_STATE/ime"; if [ -f "$DD_STATE/ime-exit" ]; then exit "$(cat "$DD_STATE/ime-exit")"; fi;;
              *) echo null;;
            esac
            """);
        Stub("pm", """
            case "$1" in
              list) cat "$DD_STATE/list"; exit 0;;
              disable-user) n=3; w=disabled-user;;
              enable) n=1; w=enabled;;
              default-state) n=0; w=default;;
              *) echo "Unknown command: $1" >&2; exit 1;;
            esac
            f="$DD_STATE/pkgs/$4"
            [ -f "$f" ] || { echo "Unknown package: $4" >&2; exit 1; }
            sed -i "s/ enabled=[0-9]/ enabled=$n/" "$f"
            echo "Package $4 new state: $w"
            """);
    }

    private void Stub(string name, string body)
    {
        var path = Path.Combine(Bin, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body.Replace("\r", "", StringComparison.Ordinal) + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The enabled value and version of an app as the stub state now shows it.</summary>
    public (int Enabled, long Version) App(string pkg)
    {
        var text = File.ReadAllText(Path.Combine(State, "pkgs", pkg));
        var en = System.Text.RegularExpressions.Regex.Match(text, @" enabled=(\d)").Groups[1].Value;
        var v = System.Text.RegularExpressions.Regex.Match(text, @"versionCode=(\d+)").Groups[1].Value;
        return (int.Parse(en, System.Globalization.CultureInfo.InvariantCulture), long.Parse(v, System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>As <see cref="App"/>, or null when the stub has no readable state for the app (e.g. a denied dump).</summary>
    public (int Enabled, long Version)? TryApp(string pkg)
    {
        var path = Path.Combine(State, "pkgs", pkg);
        if (!File.Exists(path)) return null;
        var text = File.ReadAllText(path);
        var en = System.Text.RegularExpressions.Regex.Match(text, @" enabled=(\d)");
        var v = System.Text.RegularExpressions.Regex.Match(text, @"versionCode=(\d+)");
        return en.Success && v.Success ? (int.Parse(en.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), long.Parse(v.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) : null;
    }

    public void Edit(string pkg, Func<string, string> change)
    {
        var path = Path.Combine(State, "pkgs", pkg);
        File.WriteAllText(path, change(File.ReadAllText(path)));
    }

    public void SetIme(string value) => File.WriteAllText(Path.Combine(State, "ime"), value + "\n");

    /// <summary>The settings read of the keyboard prints its value but exits with this code (DD-114: a failed role read).</summary>
    public void FailImeRead(int exit) => File.WriteAllText(Path.Combine(State, "ime-exit"), exit.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");

    /// <summary>A shell snippet run by dumpsys right after each package capture (sourced; $2 is the package).</summary>
    public void AfterEachDump(string snippet) => File.WriteAllText(Path.Combine(State, "after-dump"), snippet + "\n");

    /// <summary>How many package captures dumpsys has served so far.</summary>
    public int Dumps => File.Exists(Path.Combine(State, "dumps")) ? File.ReadAllLines(Path.Combine(State, "dumps")).Length : 0;

    public ProcessStartInfo StartInfo(string script)
    {
        var psi = new ProcessStartInfo(Mksh!) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.Environment.Clear();
        psi.Environment["PATH"] = Bin + ":/usr/bin:/bin";
        psi.Environment["DD_STATE"] = State;
        psi.Environment["LC_ALL"] = "C";
        return psi;
    }

    /// <summary>Runs a script to the end with the given stdin bytes (null: stdin closed at once). For direct shell-semantics tests.</summary>
    public (string Stdout, string Stderr, int Exit) Run(string script, string? stdin, TimeSpan? delayBeforeStdin = null)
    {
        using var p = Process.Start(StartInfo(script))!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (delayBeforeStdin is { } d) Thread.Sleep(d);
        try
        {
            if (stdin is not null) { p.StandardInput.Write(stdin); p.StandardInput.Flush(); }
            p.StandardInput.Close();
        }
        catch (IOException) { /* the shell already gave up and exited */ }
        if (!p.WaitForExit(60_000)) { p.Kill(true); throw new TimeoutException("shell did not finish"); }
        return (so.Result, se.Result, p.ExitCode);
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
