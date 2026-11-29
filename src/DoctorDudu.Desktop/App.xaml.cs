using System.IO;
using System.Windows;
using System.Windows.Threading;
using DoctorDudu.Application;
using DoctorDudu.Presentation;
using DoctorDudu.Simulation;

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

        // G1: simulated devices only. The demo record is kept apart from any future real-device data.
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DoctorDudu", "demo");
        Directory.CreateDirectory(folder);
        var sources = DemoFleet.CreateSources(TimeProvider.System, out _);
        _workspace = new Workspace(sources, Path.Combine(folder, "medical-record-demo.db"), TimeProvider.System);

        var vm = new MainViewModel(_workspace);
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
