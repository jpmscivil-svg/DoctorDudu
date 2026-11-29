using System.IO;
using System.Windows;
using System.Windows.Threading;
using DoctorDudu.Application;
using DoctorDudu.Knowledge;
using DoctorDudu.Presentation;
using DoctorDudu.Simulation;
using DoctorDudu.AdbHost;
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

    /// <summary>Doctor Dudu's own adb could not be started (or was refused): nothing is sent anywhere, and the owner is told why.</summary>
    private sealed class NoAdb(string why) : IAdbServerCheck
    {
        public string? Problem(int port) => why;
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
            ILgTvConnector lg = new WebOsConnector(new WebSocketChannelFactory(), new FilePairingStore(Path.Combine(folder, "lg-tv-pairings.json"),
                b => System.Security.Cryptography.ProtectedData.Protect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
                b => System.Security.Cryptography.ProtectedData.Unprotect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser)),
                full ? (name, json) => SaveDiagnostic(diagnostics, name, json) : null);
#if READ_ONLY
            // Strict read-only build: launching anything on a TV is refused at the composition boundary, not only hidden (DD-110).
            lg = new ReadOnlyLgConnector(lg);
#endif
            // Doctor Dudu starts and owns its adb server (DD-101): files verified and pinned before anything runs,
            // a child process in a job object on the private port, every connection bound to it (DD-102).
            _adbClient = AdbHostClient.Loopback(StartOwnAdb(e.Args, settingsFile));
            // G4c gate L6 (Run Boot Check.cmd only): a read-only check of the one box the owner named, then close.
            var probeAt = Array.IndexOf(e.Args, "--probe-boot");
            if (probeAt >= 0 && probeAt + 1 < e.Args.Length && PathArg(e.Args, "--bench-out") is { } probeOut)
            {
                var saved = await BootProbe.RunAsync(_adbClient, secret, new Settings.Enrolment(settingsFile), e.Args[probeAt + 1], probeOut, Path.Combine(folder, "boot-check"));
                MessageBox.Show("Boot check finished. Nothing on the box was changed.\n\n" +
                    (BootProbe.LastProblem is { } why ? "It could not read the box: " + why + "\n\n" : "") +
                    "The result (capabilities and timings only) is in:\n" + saved, "Doctor Dudu", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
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

    private OwnedAdbServer? _adbServer;

    /// <summary>Where Google's platform-tools may be: the folder named with --adb, Documents\platform-tools, or the Android SDK. Never PATH.</summary>
    private static string? AdbFolder(string[] args)
    {
        if (PathArg(args, "--adb") is { } named) return File.Exists(named) ? Path.GetDirectoryName(named) : Directory.Exists(named) ? named : null;
        foreach (var f in new[]
        {
            // Windows' "Documents" can be moved (e.g. into OneDrive); the profile's own Documents folder is checked too.
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "platform-tools"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "platform-tools"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools"),
        })
            if (File.Exists(Path.Combine(f, "adb.exe"))) return f;
        return null;
    }

    /// <summary>
    /// Verify, pin, start (DD-101). Nothing runs before the three files are held, hashed and found signed by Google;
    /// the owner pins the exact set the first time and is asked again whenever it changes (default No).
    /// </summary>
    private IAdbServerCheck StartOwnAdb(string[] args, string settingsFile)
    {
        var folder = AdbFolder(args);
        if (folder is null) return new NoAdb("adb was not found. Install Google's Android platform-tools into Documents\\platform-tools, then restart Doctor Dudu.");
        var (toolset, problem) = AdbToolset.Open(folder);
        if (toolset is null) return new NoAdb(problem!);
        var known = Settings.LoadAdbHash(settingsFile);
        // The same three files the owner already approved, recorded in the older format: carried over, not asked again.
        if (known is not null && known == string.Join(",", toolset.Pin.Split(';').Select(p => p[(p.IndexOf('=') + 1)..])))
        {
            Settings.SaveAdbHash(settingsFile, toolset.Pin);
            known = toolset.Pin;
        }
        if (known != toolset.Pin)
        {
            var text = (known is null
                    ? "Doctor Dudu will use Google's adb from this folder to read your boxes:\n\n"
                    : "The adb files in this folder have changed since Doctor Dudu last used them (perhaps you updated platform-tools):\n\n") +
                $"{folder}\nVersion {toolset.Version ?? "unknown"}, signed by {toolset.Publisher}\n\n" +
                "Use it? If you did not install or update it yourself, choose No: Doctor Dudu will not run it or read any box.";
            if (MessageBox.Show(text, "Doctor Dudu", MessageBoxButton.YesNo, known is null ? MessageBoxImage.Question : MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                toolset.Dispose();
                return new NoAdb("You chose not to use this adb, so Doctor Dudu does not read any box.");
            }
            Settings.SaveAdbHash(settingsFile, toolset.Pin);
        }
        var (server, why) = OwnedAdbServer.Start(toolset, AdbHostClient.OwnServerPort, TimeSpan.FromSeconds(10));
        if (server is null)
        {
            toolset.Dispose();
            return new NoAdb(why!);
        }
        _adbServer = server;
        return new WindowsAdbServerCheck(server.AdbPath, () => _adbServer?.Owner);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Doctor Dudu's own adb server lives only as long as Doctor Dudu (DD-080/101): asked to stop, then its job is closed
        // (which ends it in any case, as it would if Doctor Dudu crashed).
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (_adbServer is not null) _adbClient?.KillServerAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or AdbServerNotTrustedException or System.Net.Sockets.SocketException)
        {
            // Already gone: nothing to stop.
        }
        _adbServer?.Dispose();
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
