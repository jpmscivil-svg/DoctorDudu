using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DoctorDudu.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
    }

    // Windows 10 20H1+ honours immersive dark mode; Windows 11 also takes a caption colour.
    // Failures are ignored: the title bar simply stays light on older Windows.
    private void ApplyDarkTitleBar()
    {
        if (SystemParameters.HighContrast) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        int on = 1;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref on, sizeof(int));
        int caption = 0x00150F0A; // COLORREF 0x00BBGGRR for the sidebar colour #0A0F15
        _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));
        int text = 0x00F3EDE8;    // #E8EDF3
        _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(int));
    }

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
