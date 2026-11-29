using System.IO;
using System.Windows;
using System.Windows.Threading;
using DoctorDudu.Application;
using DoctorDudu.Knowledge;
using DoctorDudu.Presentation;
using DoctorDudu.Simulation;
using DoctorDudu.Transport.Live;
#if !READ_ONLY
using DoctorDudu.Device.Write;
#endif
using DoctorDudu.Evidence.Web;
using DoctorDudu.Transport.WebOS;

namespace DoctorDudu.Desktop;

public partial class App : System.Windows.Application
{
    private Workspace? _workspace;
    private Mutex? _single;

    private static string? DiagnosticsFolder(string[] args) => PathArg(args, "--diagnostics");

    private static string? PathArg(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length && Path.IsPathFullyQualified(args[i + 1]) ? args[i + 1] : null;
    }

    /// <summary>Started without "--adb": there is no own adb server to talk to, so nothing is sent anywhere.</summary>
    private sealed class NoAdb : IAdbServerCheck
    {
        public string? Problem(int port) => "Doctor Dudu was started without its own adb server. Start it with Run Doctor Dudu.cmd.";
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // One copy at a time: two copies would scan the same box and share one record.
        _single = new Mutex(true, @"Local\DoctorDudu.SingleInstance", out var first);
        if (!first)
        {
            MessageBox.Show("Doctor Dudu is already open.", "Doctor Dudu", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        DispatcherUnhandledException += OnUnhandled;

        if (SystemParameters.HighContrast)
        {
            // Overwrite theme brushes in place before any style is created, so StaticResource lookups pick them up.
            var theme = Resources.MergedDictionaries[0];
            var contrast = new ResourceDictionary { Source = new Uri("Themes/HighContrast.xaml", UriKind.Relative) };
            foreach (var key in contrast.Keys) theme[key] = contrast[key];
        }

        // Demo mode (--demo): the two simulated boxes, kept in their own record.
        // Live mode (default): real boxes through the adb server on this PC (guarded changes only); a separate record that never mixes with the demo.
        var demo = e.Args.Any(a => string.Equals(a, "--demo", StringComparison.OrdinalIgnoreCase));
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DoctorDudu");
        MainViewModel vm;
        if (demo)
        {
            var folder = Path.Combine(root, "demo");
            Directory.CreateDirectory(folder);
            var sources = DemoFleet.CreateSources(TimeProvider.System, out _);
            _workspace = new Workspace(sources, Path.Combine(folder, "medical-record-demo.db"), TimeProvider.System);
            vm = new MainViewModel(_workspace, new DemoDiscovery(sources));
        }
        else
        {
            var folder = Path.Combine(root, "live");
            Directory.CreateDirectory(folder);
            // Protected by Windows for this user (DPAPI), so the key file alone is useless on another account or PC (DD-066).
            var secret = InstallationSecret.LoadOrCreate(Path.Combine(folder, "installation-identity.key"),
                b => System.Security.Cryptography.ProtectedData.Protect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
                b => System.Security.Cryptography.ProtectedData.Unprotect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
            // Diagnostics go to this PC's local app data (not synced) by default, or to a folder the owner chooses with --diagnostics <folder> (DD-093).
            var diagnostics = DiagnosticsFolder(e.Args) ?? Path.Combine(folder, "diagnostics");
            // The read log is small. Raw dumps and scan copies are extra disk activity, so only with --full-diagnostics (DD-072).
            var full = e.Args.Any(a => string.Equals(a, "--full-diagnostics", StringComparison.OrdinalIgnoreCase));
            var log = new ReadLog(Path.Combine(diagnostics, "read-log.txt")) { SaveRawDumps = full };
            _workspace = new Workspace([], Path.Combine(folder, "medical-record.db"), TimeProvider.System, Catalogue.LoadEmbeddedKnowledge(),
#if READ_ONLY
                null,
#else
                new ChangeSender(log),
#endif
                (gate, settings) => new HttpEvidenceFetcher(gate, settings, TimeProvider.System), new ReverseDnsNamer());
            var settingsFile = Path.Combine(folder, "settings.json");
            // Performance record (G4b): one line per scan in the read log, with this app's memory at that moment.
            _workspace.ScanCompleted = st =>
            {
                var gc = GC.GetGCMemoryInfo();
                log.Note(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"SCAN {st.Alias}: {st.Elapsed.TotalSeconds:0.0} s, {st.Reads} reads, {st.StdoutChars / 1024} KB read; app working set {Environment.WorkingSet / 1048576} MB, managed heap {GC.GetTotalMemory(false) / 1048576} MB, GC committed {gc.TotalCommittedBytes / 1048576} MB"));
            };
            _workspace.FetchSettings.Enabled = Settings.LoadOnlineResearch(settingsFile);
            _workspace.NameLookup.Enabled = Settings.LoadNameLookup(settingsFile);
            // Every box is read-only until the owner allows changes on it, one box at a time (DD-065).
            _workspace.Permissions.Load(Settings.LoadWriteAllowed(settingsFile));
            _workspace.Permissions.Changed = ids => Settings.SaveWriteAllowed(settingsFile, ids);
            var lg = new WebOsConnector(new WebSocketChannelFactory(), new FilePairingStore(Path.Combine(folder, "lg-tv-pairings.json"),
                b => System.Security.Cryptography.ProtectedData.Protect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
                b => System.Security.Cryptography.ProtectedData.Unprotect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser)),
                full ? (name, json) => SaveDiagnostic(diagnostics, name, json) : null);
            // Doctor Dudu's own adb server (private port, USB and mDNS off), checked to be the adb the launcher named (DD-062).
            var adb = PathArg(e.Args, "--adb");
            IAdbServerCheck check = adb is not null && File.Exists(adb) && TrustAdb(adb, settingsFile) ? new WindowsAdbServerCheck(adb) : new NoAdb();
            _adbClient = AdbHostClient.Loopback(check);
            vm = new MainViewModel(_workspace, new LiveDiscovery(_adbClient, secret, new Settings.Enrolment(settingsFile), log), lg,
                Settings.LoadLgTvAddresses(settingsFile), Settings.LoadLgPrivacyDone(settingsFile))
            {
                // A local copy of the latest scan per box, for diagnostics and building app knowledge. Never in the repository.
                Scanned = full ? view => LastScan.Save(diagnostics, view) : null,
                // The default answer is No: a stray Enter never changes a box.
                ConfirmChange = c => MessageBox.Show(MainWindow, c.Message, c.Title, MessageBoxButton.YesNo,
                    c.IsCaution ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes,
            };
        }

        if (!demo)
        {
            vm.InvestigatePage.OnlineChanged = on => Settings.SaveOnlineResearch(Path.Combine(root, "live", "settings.json"), on);
            vm.SaveForPhone = PhoneFolders.Save;
#if READ_ONLY
            // Strict read-only build: no screen is opened on any box or TV (DD-092).
            vm.NavigationEnabled = false;
#endif
            vm.ReconnectAddresses = Settings.LoadAdbAddresses(Path.Combine(root, "live", "settings.json"));
            vm.AddressAdded = a => Settings.AddAdbAddress(Path.Combine(root, "live", "settings.json"), a);
            vm.LgTvsChanged = list => Settings.SaveLgTvAddresses(Path.Combine(root, "live", "settings.json"), list);
            vm.LgPrivacyChanged = (address, done) => Settings.SaveLgPrivacyDone(Path.Combine(root, "live", "settings.json"), address, done);
            vm.NetworkPage.NamesChanged = on => Settings.SaveNameLookup(Path.Combine(root, "live", "settings.json"), on);
        }
        var window = new MainWindow { DataContext = vm };
        MainWindow = window;
        // Benchmark modes (Run Benchmark.cmd only): numbers to a folder the owner chose, nothing else (DD-099).
        var benchOut = PathArg(e.Args, "--bench-out");
        if (benchOut is not null && e.Args.Contains("--bench-coldstart"))
            window.ContentRendered += (_, _) =>
            {
                Benchmark.RecordColdStart(benchOut);
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => Shutdown()));
            };
        window.Show();
        await vm.InitializeAsync();
        var runsIndex = Array.IndexOf(e.Args, "--bench-runs");
        if (benchOut is not null && _workspace is not null && runsIndex >= 0 && runsIndex + 1 < e.Args.Length
            && int.TryParse(e.Args[runsIndex + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var runs) && runs is > 0 and <= 100)
        {
            await new Benchmark(vm, _workspace, benchOut, runs).RunAsync();
            Shutdown();
        }
    }

    private AdbHostClient? _adbClient;

    /// <summary>
    /// Trust on first use for the adb program and its two DLLs (DD-080): their SHA-256 is remembered, and if they
    /// change (a platform-tools update, or something else) the owner is asked before Doctor Dudu talks to it. Default No.
    /// </summary>
    private bool TrustAdb(string adbPath, string settingsFile)
    {
        var folder = Path.GetDirectoryName(adbPath)!;
        using var sha = System.Security.Cryptography.SHA256.Create();
        var parts = new[] { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll" }.Select(n => Path.Combine(folder, n)).Where(File.Exists)
            .Select(f => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))));
        var now = string.Join(",", parts);
        var known = Settings.LoadAdbHash(settingsFile);
        if (known == now) return true;
        if (known is not null && MessageBox.Show(
                "The adb program in your platform-tools folder has changed since Doctor Dudu last used it (perhaps you updated platform-tools).\n\n" +
                "Use the new one? If you did not update it, choose No: Doctor Dudu will not talk to any box.",
                "Doctor Dudu", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return false;
        Settings.SaveAdbHash(settingsFile, now);
        return true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Doctor Dudu's own adb server lives only as long as Doctor Dudu (DD-080).
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            _adbClient?.KillServerAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or AdbServerNotTrustedException or System.Net.Sockets.SocketException)
        {
            // Already gone, or not ours: nothing to stop.
        }
        _workspace?.Dispose();
        _single?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(MainWindow, "Doctor Dudu hit an unexpected problem. Nothing further will be changed on your box until you rescan.\n\n" + e.Exception.Message,
            "Doctor Dudu", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    /// <summary>Diagnostics only (the owner's chosen folder, never the repository). Identifying fields are already removed.</summary>
    private static void SaveDiagnostic(string folder, string name, string text)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "raw-" + name + ".json"), text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
