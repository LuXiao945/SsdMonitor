using System.Windows;
using System.Windows.Controls;

namespace SsdMonitor;

public partial class WindowButtons : UserControl
{
    public WindowButtons() => InitializeComponent();

    public bool CloseOnly
    {
        get => SizeButtons.Visibility == Visibility.Collapsed;
        set => SizeButtons.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) =>
        SystemCommands.MinimizeWindow(Window.GetWindow(this));

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
        else SystemCommands.MaximizeWindow(window);
    }

    private void Close_Click(object sender, RoutedEventArgs e) =>
        SystemCommands.CloseWindow(Window.GetWindow(this));
}
