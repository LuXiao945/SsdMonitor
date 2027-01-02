using System.Diagnostics;
using System.IO;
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
    private bool _checking, _manualRequested, _installing;
    private CancellationTokenSource _downloadStop;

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
        if (_reallyExit || _installing || (!manual && !App.Settings.AutoCheckUpdates)) return;
        if (manual)
        {
            _manualRequested = true;
            CheckUpdates.Content = "检查中…";
            CheckUpdates.IsEnabled = _checkMenu.Enabled = false;
        }
        // 自动检查仍在进行时，手动点击复用本次请求，并显示检查结果。
        if (_checking) return;
        _checking = true;
        OpenRelease.IsEnabled = false;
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
                HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                    => "GitHub 请求过多，请稍后重试或手动查看发行页。",
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden }
                    => "GitHub 拒绝了检查请求，可手动查看发行页。",
                HttpRequestException => "无法连接 GitHub，请检查网络后重试。",
                FormatException => ex.Message,
                _ => "无法识别 GitHub 返回的版本信息。"
            };
            if (_manualRequested)
            {
                ShowUpdateStatus("检查更新失败", message);
                ManualDownload.Visibility = Visibility.Visible;
            }
            else AppLog.Post("自动检查更新失败 · " + message);
        }
        finally
        {
            _checking = _manualRequested = false;
            if (!_reallyExit)
            {
                OpenRelease.IsEnabled = true;
                CheckUpdates.Content = "检查更新";
                CheckUpdates.IsEnabled = _checkMenu.Enabled = true;
            }
        }
    }

    internal void ShowAvailableUpdate(PublishedVersion release, bool previewSingleFile = false)
    {
        _available = release;
        ManualDownload.Visibility = Visibility.Collapsed;
        UpdateTitle.Text = $"发现新版本 v{release.Display}";
        UpdateDetail.Text = $"当前版本 v{GitHubUpdates.Format(GitHubUpdates.Current)}  ·  GitHub 正式版";
        bool canInstall = release.Asset != null && (previewSingleFile || IsSingleFile());
        OpenRelease.Content = canInstall ? "一键更新" : "前往下载";
        OpenRelease.ToolTip = canInstall ? "下载并校验新版，完成后自动退出、替换程序并重启。保留配置和监测数据。" : "打开 GitHub 发行页手动下载";
        if (canInstall) UpdateDetail.Text = $"当前 v{GitHubUpdates.Format(GitHubUpdates.Current)}  ·  {release.Asset.Size / 1048576d:0.0} MB  ·  更新后自动重启";
        DismissUpdate.Content = "稍后提醒";
        IgnoreUpdate.Visibility = OpenRelease.Visibility = UpdateNotice.Visibility = Visibility.Visible;
    }

    private void ShowUpdateStatus(string title, string detail)
    {
        _available = null;
        UpdateTitle.Text = title;
        UpdateDetail.Text = detail;
        DismissUpdate.Content = "关闭";
        IgnoreUpdate.Visibility = OpenRelease.Visibility = ManualDownload.Visibility = Visibility.Collapsed;
        UpdateNotice.Visibility = Visibility.Visible;
    }

    private void HideUpdateNotice()
    {
        _available = null;
        UpdateNotice.Visibility = Visibility.Collapsed;
    }

    private void DismissUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_installing) _downloadStop?.Cancel();
        else HideUpdateNotice();
    }

    internal void ReportUpdateResult(string message)
    {
        ShowUpdateStatus($"当前版本 v{GitHubUpdates.Format(GitHubUpdates.Current)}", message);
        AppLog.Post(message);
    }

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

    // 非单文件的开发构建不能只替换 apphost。
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "单文件模式下 Location 为空，正是这里需要判断的条件。")]
    private static bool IsSingleFile() => string.IsNullOrEmpty(typeof(App).Assembly.Location);

    private async void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_available == null || _checking || _installing) return;
        if (_available.Asset != null && IsSingleFile())
        {
            await InstallAsync(_available);
            return;
        }
        ManualDownload_Click(sender, e);
    }

    private void ManualDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_installing) return;
        string url = _available?.Page ?? GitHubUpdates.LatestPage;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception)
        {
            UpdateDetail.Text = $"无法启动浏览器，请访问 {url}";
        }
    }

    internal void ShowDownloadProgress(PublishedVersion release, int percent)
    {
        UpdateTitle.Text = percent == 100 ? "正在校验发行包…" : $"正在下载 v{release.Display}  ·  {percent}%";
        UpdateDetail.Text = "校验通过后自动重启，保留配置和监测数据。";
        UpdateProgress.Value = percent;
        UpdateProgress.Visibility = Visibility.Visible;
        IgnoreUpdate.Visibility = OpenRelease.Visibility = ManualDownload.Visibility = Visibility.Collapsed;
        DismissUpdate.Content = "取消更新";
    }

    private async Task InstallAsync(PublishedVersion release)
    {
        if (release.Number <= GitHubUpdates.Current) return;
        _installing = true;
        BtnSettings.IsEnabled = DisksPanel.IsEnabled = CheckUpdates.IsEnabled = _checkMenu.Enabled = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_updateStop.Token);
        _downloadStop = stop;
        string id = Guid.NewGuid().ToString("N");
        bool handedOff = false, prepared = false;
        try
        {
            ShowDownloadProgress(release, 0);
            var progress = new Progress<int>(n =>
            {
                if (_downloadStop == stop && DismissUpdate.IsEnabled) ShowDownloadProgress(release, n);
            });
            string stage = UpdateInstall.CreateStage(id);
            prepared = true;
            string digest = await Task.Run(() => UpdateDownload.FetchAsync(release, stage, progress, stop.Token));
            stop.Token.ThrowIfCancellationRequested();
            UpdateTitle.Text = "校验通过，正在等待监测数据写入完成…";
            UpdateProgress.Value = 100;
            DismissUpdate.IsEnabled = false;
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            drain.CancelAfter(TimeSpan.FromSeconds(60));
            await Task.WhenAll(_recorder.PauseForUpdateAsync(drain.Token), _exports.WaitAsync(drain.Token));
            UpdateTitle.Text = "正在准备重启…";
            await Task.Run(() => UpdateInstall.HandOff(id, digest, stop.Token));
            handedOff = true;
            _reallyExit = true;
            Close();
        }
        catch (Exception ex)
        {
            if (handedOff) return;
            ShowAvailableUpdate(release);
            if (stop.IsCancellationRequested) UpdateTitle.Text = "已取消更新，监测继续运行";
            else
            {
                UpdateTitle.Text = "更新未完成，原版本继续运行";
                ManualDownload.Visibility = Visibility.Visible;
                OpenRelease.Content = "重试";
                UpdateDetail.Text = ex switch
                {
                    OperationCanceledException => "下载或等待写入超时，请稍后重试。",
                    HttpRequestException => "无法从 GitHub 下载发行包，请检查网络后重试。",
                    UnauthorizedAccessException => "没有程序目录的写入权限，请手动升级。",
                    InvalidDataException => ex.Message,
                    _ => "请检查磁盘空间及目录权限后重试。"
                };
                AppLog.Post($"更新失败 · {ex.Message}");
            }
        }
        finally
        {
            _downloadStop = null;
            if (!handedOff)
            {
                if (prepared) UpdateInstall.Cleanup(id);
                _recorder.ResumeAfterUpdateFailure();
                _installing = false;
                UpdateProgress.Visibility = Visibility.Collapsed;
                BtnSettings.IsEnabled = DisksPanel.IsEnabled = CheckUpdates.IsEnabled =
                    _checkMenu.Enabled = DismissUpdate.IsEnabled = true;
            }
        }
    }
}
