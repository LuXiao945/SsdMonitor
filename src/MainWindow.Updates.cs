using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;

namespace SsdMonitor;

public partial class MainWindow
{
    private System.Windows.Forms.ToolStripItem _checkMenu;
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(24) };
    private readonly CancellationTokenSource _updateStop = new();
    private PublishedVersion _available;
    private bool _checking, _manualRequested;

    private void StartUpdateChecks()
    {
        _updateTimer.Tick += UpdateTimer_Tick;
        _updateTimer.Start();
        _ = CheckForUpdateAsync(false);
    }

    private void StopUpdateChecks()
    {
        _updateTimer.Stop();
        _updateTimer.Tick -= UpdateTimer_Tick;
        _updateStop.Cancel();
        _updateStop.Dispose();
    }

    private void UpdateTimer_Tick(object sender, EventArgs e) => _ = CheckForUpdateAsync(false);
    private void CheckUpdates_Click(object sender, RoutedEventArgs e) => _ = CheckForUpdateAsync(true);

    private async Task CheckForUpdateAsync(bool manual)
    {
        if (_reallyExit || (!manual && !App.Settings.AutoCheckUpdates)) return;
        if (manual)
        {
            _manualRequested = true;
            CheckUpdates.Content = "检查中…";
            CheckUpdates.IsEnabled = _checkMenu.Enabled = false;
        }
        // 自动检查仍在进行时，手动点击复用本次请求，并显示检查结果。
        if (_checking) return;
        _checking = true;
        try
        {
            var release = await GitHubUpdates.LatestAsync(_updateStop.Token);
            if (_reallyExit || (!_manualRequested && !App.Settings.AutoCheckUpdates)) return;
            var current = GitHubUpdates.Current;
            if (GitHubUpdates.ShouldNotify(release, current, App.Settings.IgnoredUpdateVersion, _manualRequested))
            {
                bool alreadyShown = _available?.Number == release.Number;
                ShowAvailableUpdate(release);
                if (!alreadyShown && (!IsVisible || WindowState == WindowState.Minimized))
                    _diskTray?.NotifyUpdate(release.Display);
            }
            else if (_manualRequested)
            {
                var installed = $"当前版本 v{GitHubUpdates.Format(current)}";
                if (release == null) ShowUpdateStatus("未找到公开正式版", $"{installed}  ·  GitHub 暂无可用的正式版信息。");
                else ShowUpdateStatus("没有可用更新", $"{installed}  ·  GitHub 正式版 v{release.Display}");
            }
            else if (_available != null && release?.Number != _available.Number)
                HideUpdateNotice();
        }
        catch (Exception ex)
        {
            if (_reallyExit) return;
            string message = ex switch
            {
                OperationCanceledException => "连接 GitHub 超时，请稍后重试。",
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests }
                    => "GitHub 暂时限制了访问，请稍后重试。",
                HttpRequestException => "无法连接 GitHub，请检查网络后重试。",
                FormatException => ex.Message,
                _ => "无法识别 GitHub 返回的版本信息。"
            };
            if (_manualRequested) ShowUpdateStatus("检查更新失败", message);
            else AppLog.Post("自动检查更新失败 · " + message);
        }
        finally
        {
            _checking = _manualRequested = false;
            if (!_reallyExit)
            {
                CheckUpdates.Content = "检查更新";
                CheckUpdates.IsEnabled = _checkMenu.Enabled = true;
            }
        }
    }

    internal void ShowAvailableUpdate(PublishedVersion release)
    {
        _available = release;
        UpdateTitle.Text = $"发现新版本 v{release.Display}";
        UpdateDetail.Text = $"当前版本 v{GitHubUpdates.Format(GitHubUpdates.Current)}  ·  GitHub 正式版";
        DismissUpdate.Content = "稍后提醒";
        IgnoreUpdate.Visibility = OpenRelease.Visibility = UpdateNotice.Visibility = Visibility.Visible;
    }

    private void ShowUpdateStatus(string title, string detail)
    {
        _available = null;
        UpdateTitle.Text = title;
        UpdateDetail.Text = detail;
        DismissUpdate.Content = "关闭";
        IgnoreUpdate.Visibility = OpenRelease.Visibility = Visibility.Collapsed;
        UpdateNotice.Visibility = Visibility.Visible;
    }

    private void HideUpdateNotice()
    {
        _available = null;
        UpdateNotice.Visibility = Visibility.Collapsed;
    }

    private void DismissUpdate_Click(object sender, RoutedEventArgs e) => HideUpdateNotice();

    private void IgnoreUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_available == null) return;
        App.Settings.IgnoredUpdateVersion = _available.Display;
        if (SettingsService.Save(App.Settings))
        {
            AppLog.Post($"已忽略 v{_available.Display}，后续新版本仍会提醒。");
            HideUpdateNotice();
        }
        else ShowUpdateStatus("本次运行已忽略此版本", "无法保存配置，重启后可能再次提醒。");
    }

    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_available == null) return;
        try { Process.Start(new ProcessStartInfo(_available.Page) { UseShellExecute = true }); }
        catch (Exception)
        {
            UpdateDetail.Text = $"无法启动浏览器，请访问 {_available.Page}";
        }
    }
}
