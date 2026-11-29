using System.Globalization;
using System.IO;
using System.Text.Json;
using DoctorDudu.AdbHost;
using DoctorDudu.Application;
using DoctorDudu.Desktop;
using DoctorDudu.Device.Write;
using DoctorDudu.Domain;
using DoctorDudu.Knowledge;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.FirstTest;

/// <summary>
/// The first physical test (report 26, DD-119): ONE step (switch off, or switch back on) of ONE app on ONE box the owner
/// names, through the production workspace, guard, journal and policy. The only addition is a one-step authorisation the
/// owner creates here by typing the exact step; it is spent when the step starts and is never a qualification.
/// Nothing is retried. Results go to the owner's medical record and a small local file; nothing identifying is printed
/// to a shared place. Usage: DoctorDudu.FirstTest --address A --package P --step off|on [--adb FOLDER]
/// </summary>
public static class Program
{
    private static string? Arg(string[] args, string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();

    public static async Task<int> Main(string[] args)
    {
        var address = Arg(args, "--address");
        var package = Arg(args, "--package");
        var step = Arg(args, "--step");
        if (address is null || package is null || step is not ("off" or "on") || !PackageId.IsValid(package))
        {
            Console.WriteLine("Usage: --address <box address> --package <app id> --step off|on");
            return 1;
        }
        // Doctor Dudu itself must be closed: one copy only, one record, one adb server.
        using var single = new Mutex(true, @"Local\DoctorDudu.SingleInstance", out var first);
        if (!first) return Stop("Doctor Dudu is open. Close it first.");

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DoctorDudu", "live");
        var settingsFile = Path.Combine(root, "settings.json");
        var keyFile = Path.Combine(root, "installation-identity.key");
        if (!File.Exists(keyFile) || !File.Exists(settingsFile)) return Stop("Doctor Dudu has not been set up on this PC yet (run it once and add the box first).");
        var secret = InstallationSecret.LoadOrCreate(keyFile,
            b => System.Security.Cryptography.ProtectedData.Protect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
            b => System.Security.Cryptography.ProtectedData.Unprotect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser));

        // The same adb the owner already approved in Doctor Dudu, verified again; never a new one without the app's own question.
        var folder = AdbFolder(Arg(args, "--adb"));
        if (folder is null) return Stop("adb was not found (Documents\\platform-tools).");
        var (toolset, problem) = AdbToolset.Open(folder);
        if (toolset is null) return Stop(problem!);
        if (Settings.LoadAdbHash(settingsFile) != toolset.Pin) { toolset.Dispose(); return Stop("These adb files are not the ones you approved in Doctor Dudu. Open Doctor Dudu once to approve them."); }
        var (server, why) = OwnedAdbServer.Start(toolset, AdbHostClient.OwnServerPort, TimeSpan.FromSeconds(10));
        if (server is null) { toolset.Dispose(); return Stop(why!); }
        using (server)
        {
            var client = AdbHostClient.Loopback(new WindowsAdbServerCheck(server.AdbPath, () => server.Owner));
            try
            {
                return await RunAsync(client, secret, settingsFile, Path.Combine(root, "medical-record.db"), address, package, step == "off");
            }
            finally
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await client.KillServerAsync(cts.Token); } catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.Sockets.SocketException or AdbServerNotTrustedException) { }
            }
        }
    }

    private static async Task<int> RunAsync(AdbHostClient client, InstallationSecret secret, string settingsFile, string db, string address, string package, bool off)
    {
        var enrolment = new Settings.Enrolment(settingsFile);
        var key = new LiveDiscovery(client, secret, enrolment).KeyForAddress(address);
        if (key is null || !enrolment.TryGet(key, out _)) return Stop("That box is not added in Doctor Dudu, so it is not touched.");
        var discovery = new LiveDiscovery(client, secret, new OneBoxEnrolment(enrolment, key));
        await discovery.ConnectAsync(address, CancellationToken.None);
        var found = await discovery.DiscoverAsync(CancellationToken.None);
        if (found.Sources.Count != 1 || found.Sources[0].IdentityFingerprint.IsEmpty)
            return Stop("The box was not found with a confirmed identity: " + (found.Problem ?? found.Waiting.FirstOrDefault()?.Reason ?? "not ready"));
        var source = found.Sources[0];

        using var ws = new Workspace(found.Sources, db, TimeProvider.System, Catalogue.LoadEmbeddedKnowledge(), new ChangeSender());
        var view = await ws.ScanAsync(source.DeviceId, CancellationToken.None);
        if (string.IsNullOrEmpty(source.BootId) || !source.SessionValid) return Stop("The box's boot id is not readable, so no change is made.");
        var app = view.Apps.FirstOrDefault(a => a.PackageId == package);
        var s = app?.State;
        Console.WriteLine();
        Console.WriteLine($"Box: {view.Device.Alias} (Android {view.Device.Firmware.AndroidRelease}), identity confirmed, boot id readable.");
        if (app is null || app.Status != ObservationStatus.Observed || s is null) return Stop($"{package} was not read cleanly on this box.");
        Console.WriteLine($"App: {app.DisplayName} ({package}), {(s.IsSystem ? "built-in" : "installed by you")}, version {s.VersionCode}, now: {EnabledStateText.Describe(s.EnabledState)} ({(int)s.EnabledState}).");
        if (s.VersionCode is not { } version || s.Install is not { } install) return Stop("The app's version or install details were not read, so nothing is changed.");
        Console.WriteLine($"Install: {install.CodePath}, first installed {install.FirstInstallTime}, last updated {install.LastUpdateTime}.");

        var action = off ? DeviceAction.Disable : DeviceAction.Restore;
        if (off && s.EnabledState is not (EnabledState.Default or EnabledState.Enabled)) return Stop("The app is not switched on, so there is nothing to switch off.");
        if (!off && s.EnabledState != EnabledState.DisabledUser) return Stop("The app is not switched off by the user, so there is nothing to switch back on.");
        // The box is allowed for this run only (not saved): the app's own Allow changes setting is untouched.
        ws.Permissions.Set(source.DeviceId, true);
        var target = off ? EnabledState.DisabledUser : ws.PlannedTarget(view, package, action);
        if (target is null) return Stop("Doctor Dudu could not plan this step.");
        var expires = DateTimeOffset.Now.AddMinutes(10);
        var evidence = "first-test-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        ws.Permissions.AuthoriseOneTest(new OneTestAuthorisation(source.DeviceId, view.Device.Firmware.BuildFingerprint, package, version, install.Fingerprint(),
            s.EnabledState, action, target.Value, expires, evidence));
        view = ws.Refresh(view);
        var (approval, refusal) = ws.RequestApproval(view, package, action);
        if (approval is null) return Stop("Not planned: " + refusal);

        var words = off ? $"SWITCH OFF {package}" : $"SWITCH ON {package}";
        Console.WriteLine();
        Console.WriteLine(off
            ? $"Plan: switch {app.DisplayName} OFF ({(int)s.EnabledState} -> 3), once. Nothing is deleted."
            : $"Plan: switch {app.DisplayName} back ON to {EnabledStateText.Describe(target.Value).ToLowerInvariant()} ({(int)target.Value}){(approval.ExactRestore ? ", the state recorded before it was switched off" : ", Android's default (no confirmed record of its earlier state)")}, once.");
        if (off)
            Console.WriteLine(s.IsSystem
                ? "Note: for some built-in apps the TV's own Settings has no Enable button; Doctor Dudu (or a command from the PC) can switch it back on."
                : "Note: for apps you installed the TV's own Settings shows only Uninstall; Doctor Dudu (or a command from the PC) can switch it back on.");
        Console.WriteLine($"This authorisation is for this one step only and ends at {expires:HH:mm}. If anything is unclear, the result is UNKNOWN and nothing is retried.");
        Console.WriteLine();
        Console.Write($"To go ahead, type exactly:  {words}\n> ");
        var typed = Console.ReadLine()?.Trim();
        if (typed != words)
        {
            ws.Revoke(approval);
            return Stop("Not confirmed. Nothing was changed.");
        }
        if (!ws.Confirm(approval)) return Stop("Something changed while you were deciding. Nothing was changed.");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await ws.ApplyChangeAsync(view, approval, CancellationToken.None);
        watch.Stop();
        var after = r.View.Apps.FirstOrDefault(a => a.PackageId == package)?.State;
        Console.WriteLine();
        Console.WriteLine($"Result: {r.Kind}. {r.Message}");
        if (after is not null) Console.WriteLine($"Read back: {EnabledStateText.Describe(after.EnabledState)} ({(int)after.EnabledState}), same install: {after.Install == install}.");
        var outFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "DoctorDudu-bench");
        Directory.CreateDirectory(outFolder);
        var file = Path.Combine(outFolder, evidence + ".json");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            evidence,
            step = off ? "switch off" : "switch back on",
            package,
            before = (int)s.EnabledState,
            target = (int)target.Value,
            exactRestore = approval.ExactRestore,
            result = r.Kind.ToString(),
            after = after is null ? (int?)null : (int)after.EnabledState,
            sameInstall = after is not null && after.Install == install,
            seconds = Math.Round(watch.Elapsed.TotalSeconds, 1),
            retried = false,
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Saved: {file}");
        Console.WriteLine(r.Kind == ChangeResultKind.Done
            ? (off ? "Now check on the TV: Home, a video in one app, the remote, the on-screen keyboard and casting." : "Now check on the TV that everything works as before.")
            : "Stop here and tell Claude. Do not try again.");
        return r.Kind == ChangeResultKind.Done ? 0 : 3;
    }

    private static int Stop(string why)
    {
        Console.WriteLine(why);
        return 2;
    }

    private static string? AdbFolder(string? named)
    {
        if (named is not null) return Directory.Exists(named) ? named : null;
        foreach (var f in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "platform-tools"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "platform-tools"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools"),
        })
            if (File.Exists(Path.Combine(f, "adb.exe"))) return f;
        return null;
    }
}
