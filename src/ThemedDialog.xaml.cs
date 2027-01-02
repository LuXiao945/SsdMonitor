using System.Windows;
using System.Windows.Media;

namespace SsdMonitor;

public partial class ThemedDialog : Window
{
    public enum DialogTone { Info, Warning, Error, Question }

    internal ThemedDialog(string message, string title, DialogTone tone, bool confirm,
        string confirmText = "确定", string cancelText = "取消")
    {
        InitializeComponent();
        WindowChromeHelper.ApplyDarkTitleBar(this);
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmBtn.Content = confirmText;
        CancelBtn.Content = cancelText;
        CancelBtn.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;

        switch (tone)
        {
            case DialogTone.Warning:
                SetTone("#3CFFA84C", "#78FFC878", "#FFD184", "M9 2 L17 16 H1 Z M9 7 V11 M9 13.5 V13.51");
                break;
            case DialogTone.Error:
                SetTone("#3CF06878", "#78FFA0AA", "#FF9EA8", "M9 1 A8 8 0 1 1 8.99 1 M6 6 L12 12 M12 6 L6 12");
                break;
            case DialogTone.Question:
                SetTone("#3858B8FF", "#7898D8FF", "#8FD2FF", "M9 1 A8 8 0 1 1 8.99 1 M6.8 6.8 A2.3 2.3 0 1 1 9 9.7 V11 M9 13.5 V13.51");
                break;
            default:
                SetTone("#3868EAE0", "#749AF4EC", "#88F2EA", "M9 1 A8 8 0 1 1 8.99 1 M9 8 V13 M9 5 V5.01");
                break;
        }
    }

    private void SetTone(string bg, string border, string fg, string path)
    {
        IconBadge.Background = (Brush)new BrushConverter().ConvertFromString(bg);
        IconBadge.BorderBrush = (Brush)new BrushConverter().ConvertFromString(border);
        IconGlyph.Stroke = (Brush)new BrushConverter().ConvertFromString(fg);
        IconGlyph.Data = Geometry.Parse(path);
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    internal static void ShowInfo(string message, string title = "SSD 硬盘监测", Window owner = null)
        => ShowModal(message, title, DialogTone.Info, false, owner);

    internal static void ShowWarning(string message, string title = "SSD 硬盘监测", Window owner = null)
        => ShowModal(message, title, DialogTone.Warning, false, owner);

    internal static void ShowError(string message, string title = "SSD 硬盘监测", Window owner = null)
        => ShowModal(message, title, DialogTone.Error, false, owner);

    internal static bool Confirm(string message, string title = "确认", Window owner = null,
        string confirmText = "确定", string cancelText = "取消")
        => ShowModal(message, title, DialogTone.Question, true, owner, confirmText, cancelText);

    private static bool ShowModal(string message, string title, DialogTone tone, bool confirm,
        Window owner, string confirmText = "确定", string cancelText = "取消")
    {
        var dialog = new ThemedDialog(message, title, tone, confirm, confirmText, cancelText);
        if (owner is { IsVisible: true })
            dialog.Owner = owner;
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true;
    }
}
