using System.IO;
using System.Windows;
using System.Windows.Threading;
using DoctorDudu.Application;
using DoctorDudu.Presentation;
using DoctorDudu.Simulation;
using DoctorDudu.Transport.Live;

namespace DoctorDudu.Desktop;

public partial class App : System.Windows.Application
{
    private Workspace? _workspace;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;

        if (SystemParameters.HighContrast)
        {
            // Overwrite theme brushes in place before any style is created, so StaticResource lookups pick them up.
            var theme = Resources.MergedDictionaries[0];
            var contrast = new ResourceDictionary { Source = new Uri("Themes/HighContrast.xaml", UriKind.Relative) };
            foreach (var key in contrast.Keys) theme[key] = contrast[key];
        }

        // Demo mode (--demo): the two simulated boxes, kept in their own record.
        // Live mode (default): read-only boxes through the adb server on this PC; a separate record that never mixes with the demo.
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
            var secret = InstallationSecret.LoadOrCreate(Path.Combine(folder, "installation-identity.key"));
            var log = new ReadLog(Path.Combine(folder, "diagnostics", "read-log.txt"));
            _workspace = new Workspace([], Path.Combine(folder, "medical-record.db"), TimeProvider.System);
            vm = new MainViewModel(_workspace, new LiveDiscovery(AdbHostClient.Loopback(), secret, log))
            {
                // A local copy of the latest scan per box, for diagnostics and building app knowledge. Never in the repository.
                Scanned = view => LastScan.Save(Path.Combine(folder, "diagnostics"), view),
            };
        }

        var window = new MainWindow { DataContext = vm };
        MainWindow = window;
        window.Show();
        await vm.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _workspace?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(MainWindow, "Doctor Dudu hit an unexpected problem and will keep running read-only.\n\n" + e.Exception.Message,
            "Doctor Dudu", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
