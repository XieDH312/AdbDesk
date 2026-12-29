using System.Windows;
using AdbDesk.Core;

namespace AdbDesk.App;

public partial class LogCaptureWindow
{
    private readonly RunningAppsService _runningApps;
    private CancellationTokenSource? _foregroundLookup;

    private void Header_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // The window title already identifies this view. Keep both selectors usable at minimum width.
        HeaderTitle.Visibility = e.NewSize.Width < 970 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DismissForeground()
    {
        ForegroundPanel.Visibility = Visibility.Collapsed;
        ForegroundChoice.ItemsSource = null;
        if (_foregroundLookup is not { } lookup) return;
        _foregroundLookup = null;
        lookup.Cancel();
        if (!_closed) UpdateControls();
    }

    private async void Foreground_Click(object sender, RoutedEventArgs e)
    {
        if (!ForegroundButton.IsEnabled) return;
        if (CanCapture?.Invoke() == false)
        {
            StatusText.Text = "请等工具箱查询或 ADB 重启结束后再读取前台应用。";
            return;
        }
        DismissForeground();
        _listing?.Cancel();
        var serial = _serial;
        using var lookup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _foregroundLookup = lookup;
        UpdateControls();
        IReadOnlyList<RunningApp> apps;
        try
        {
            apps = await _runningApps.ForegroundAsync(serial, lookup.Token);
            lookup.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            if (_foregroundLookup == lookup) StatusText.Text = "读取前台应用超时，请检查连接后重试。";
            return;
        }
        catch (Exception ex)
        {
            if (_foregroundLookup == lookup) StatusText.Text = "读取前台应用失败，已保留当前选择。" + ex.Message;
            return;
        }
        finally
        {
            if (_foregroundLookup == lookup)
            {
                _foregroundLookup = null;
                UpdateControls();
            }
        }
        if (_closed || _closeRequested || !_deviceReady || _serial != serial) return;
        if (apps.Count == 0)
        {
            StatusText.Text = "未识别到前台应用。请解锁手机，打开目标应用后重试。";
            return;
        }
        if (apps.Count == 1 && (!IsCapturing || IsSelectedApp(apps[0])))
        {
            SelectForeground(apps[0]);
            return;
        }
        ForegroundChoice.ItemsSource = apps;
        ForegroundChoice.SelectedIndex = 0;
        ForegroundNotice.Visibility = IsCapturing ? Visibility.Visible : Visibility.Collapsed;
        ApplyForegroundButton.Content = IsCapturing ? "切换并采集" : "填入包名";
        ForegroundPanel.Visibility = Visibility.Visible;
    }

    private bool IsSelectedApp(RunningApp app) =>
        Package == app.PackageName && int.TryParse(UserInput.Text, out int user) && app.UserId == user;

    private void SelectForeground(RunningApp app)
    {
        if (IsCapturing)
        {
            StatusText.Text = $"正在采集当前前台应用 · {app.Identity}";
            return;
        }
        UserInput.Text = app.UserId.ToString();
        PackageInput.Text = app.PackageName;
        // Preserve an explicit raw/crash-only selection and compatible custom rules.
        if (ProfileInput.SelectedItem is HttpLogProfile { PackageFilter: true } profile &&
            !profile.PackageNames.Contains(app.PackageName)) ProfileInput.SelectedIndex = 0;
        UpdateRuleHint();
        if (ActiveProfile is null) RawTab.IsChecked = true;
        else if (ActiveProfile.PackageNames.Contains(app.PackageName)) HttpTab.IsChecked = true;
        StatusText.Text = $"已选择前台应用 · {app.Identity}，点击“开始采集”查看日志。";
    }

    private void CancelForeground_Click(object sender, RoutedEventArgs e) => DismissForeground();

    private async void ApplyForeground_Click(object sender, RoutedEventArgs e)
    {
        if (ForegroundChoice.SelectedItem is not RunningApp app) return;
        DismissForeground();
        var switching = IsCapturing && !IsSelectedApp(app);
        if (switching)
        {
            var serial = _serial;
            await StopCaptureAsync();
            if (_closed || _closeRequested || !_deviceReady || serial != _serial || IsCapturing || _importing) return;
        }
        SelectForeground(app);
        if (switching) await StartCaptureAsync();
    }
}
