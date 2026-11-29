using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using DoctorDudu.Presentation;

namespace DoctorDudu.Desktop;

/// <summary>Maps a Tone to a theme brush. Parameter "bg" gives the soft background variant, otherwise the foreground.</summary>
public sealed class ToneBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var tone = value is Tone t ? t : Tone.Neutral;
        var suffix = parameter as string == "bg" ? "Soft" : "";
        var key = tone switch
        {
            Tone.Good => "Good",
            Tone.Caution => "Caution",
            Tone.Warning => "Warning",
            Tone.Info => "Info",
            _ => "Neutral",
        } + suffix + "Brush";
        return System.Windows.Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var visible = value switch
        {
            bool b => b,
            string s => s.Length > 0,
            null => false,
            _ => true,
        };
        if (Invert) visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
