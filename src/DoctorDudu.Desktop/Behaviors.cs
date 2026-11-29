using System.Windows;
using System.Windows.Controls;

namespace DoctorDudu.Desktop;

/// <summary>Keeps a list's selected item in view, including when the selection is set from code.</summary>
public static class ListBehavior
{
    public static readonly DependencyProperty ScrollSelectedIntoViewProperty = DependencyProperty.RegisterAttached(
        "ScrollSelectedIntoView", typeof(bool), typeof(ListBehavior), new PropertyMetadata(false, OnChanged));

    public static bool GetScrollSelectedIntoView(DependencyObject o) => (bool)o.GetValue(ScrollSelectedIntoViewProperty);
    public static void SetScrollSelectedIntoView(DependencyObject o, bool value) => o.SetValue(ScrollSelectedIntoViewProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list) return;
        list.SelectionChanged -= Scroll;
        list.Loaded -= ScrollOnLoad;
        if (e.NewValue is not true) return;
        list.SelectionChanged += Scroll;
        list.Loaded += ScrollOnLoad; // a page opened with an app already selected (e.g. from Health)
    }

    private static void ScrollOnLoad(object sender, RoutedEventArgs e) => Scroll(sender, null);

    private static void Scroll(object sender, SelectionChangedEventArgs? e)
    {
        if (sender is ListBox { SelectedItem: { } item } list)
            list.Dispatcher.BeginInvoke(() => list.ScrollIntoView(item), System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
