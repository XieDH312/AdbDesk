using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows.Media;
using AdbDesk.Core;
using Microsoft.Win32;

namespace AdbDesk.App;

public partial class LogCaptureWindow : Window
{
    private readonly LogCaptureService _service;
    private string _serial;
    private readonly object _sync = new();
    private readonly Queue<RawRow> _lines = new();
    private bool _follow = true;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _operation;
    private Task _captureCompletion = Task.CompletedTask;
    private bool _closed, _closeRequested, _closeAllowed, _deviceReady = true, _dirty;
    private int _characters;
    private long _totalLines;
    private RawRow[] _visibleLines = [];
    private string? _captureFolder;
    public bool IsCapturing => _operation is not null;
    public bool IsClosed => _closed;
    public string Serial => _serial;
    public Func<bool>? CanCapture { get; set; }
    public event EventHandler? CaptureStateChanged;

    public LogCaptureWindow(ToolPaths paths, string serial, string deviceName, RunningApp? app = null, string? settingsFolder = null)
    {
        _serial = serial; _service = new LogCaptureService(paths);
        _runningApps = new RunningAppsService(paths);
        _settingsPath = Path.Combine(settingsFolder ?? UpdatePreferences.DataDirectory, "log-view.json");
        InitializeComponent();
        InitializeSettings(deviceName, app);
        MaxHeight = SystemParameters.WorkArea.Height; MaxWidth = SystemParameters.WorkArea.Width;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
        _timer.Tick += (_, _) => { if (WindowState != WindowState.Minimized) RenderPreview(); };
        _timer.Start();
        UpdateControls();
    }

    public string PrefillAppScope(string packageName, int userId, string? deviceSerial = null)
    {
        if (_closed || _closeRequested) return "日志窗口正在关闭，请等待关闭完成后重试。";
        if (_importing) return "日志窗口正在导入 JSON，请稍后再试。";
        if (IsCapturing) return "日志窗口正在采集，当前采集范围与筛选保持不变；请手动停止后再打开所选应用日志。";
        if (deviceSerial is not null && deviceSerial != _serial)
        {
            if (!DeviceInput.Items.OfType<DeviceOption>().Any(d => d.Serial == deviceSerial)) return "所选设备不可用。";
            DeviceInput.SelectedValue = deviceSerial;
        }
        if (!_deviceReady) return $"设备 {_serial} 已离线，请重新连接后再打开应用日志。";
        DismissForeground();
        UserInput.Text = userId.ToString();
        CrashInput.IsChecked = false;
        ProfileInput.SelectedIndex = 0;
        PackageInput.Text = packageName;
        UpdateRuleHint();
        if (_profiles.Values.Any(p => p.PackageNames.Contains(packageName))) HttpTab.IsChecked = true;
        else RawTab.IsChecked = true;
        StatusText.Text = $"已选择设备 {_serial} 的 {packageName}（Android 用户 {userId}）；点击“开始采集”后开始抓取。";
        return StatusText.Text;
    }

    public void SetDeviceReady(bool ready)
    {
        if (_closed || _deviceReady == ready) return;
        _deviceReady = ready;
        if (!ready)
        {
            DismissForeground();
            _listing?.Cancel();
            _operation?.Cancel();
            StatusText.Text = IsCapturing ? "设备已离线，正在结束采集，保留已保存日志和当前预览。" : "设备已离线，仍可查看已有日志或导入 JSON。";
        }
        else StatusText.Text = "设备已重新连接，可重新开始采集。";
        UpdateControls();
    }
    public void CancelCapture()
    {
        DismissForeground();
        _operation?.Cancel();
        if (!_closed && IsCapturing) { StatusText.Text = "正在停止并处理剩余日志，请稍候…"; UpdateControls(); }
    }
    public void StopAndClose() { CancelCapture(); if (!_closed) Close(); }
    public Task StopCaptureAsync() { CancelCapture(); return _captureCompletion; }
    public async Task StopAndCloseAsync()
    {
        StopAndClose();
        await StopCaptureAsync();
        if (!_closed) { _closeAllowed = true; Close(); }
    }
    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closeAllowed || !IsCapturing)
        {
            _closed = true;
            DismissForeground();
            _timer.Stop();
            _listing?.Cancel();
            _findOperation?.Cancel();
            _formatVersion++;
            SaveSettings();
            return;
        }
        e.Cancel = true;
        if (_closeRequested) return;
        _closeRequested = true;
        IsEnabled = false;
        await StopCaptureAsync();
        _closeAllowed = true;
        if (!_closed) Close();
    }
    private void Stop_Click(object sender, RoutedEventArgs e) => CancelCapture();
    private async void Start_Click(object sender, RoutedEventArgs e) => await StartCaptureAsync();
    private async Task StartCaptureAsync()
    {
        if (_closed || _closeRequested || !_deviceReady || IsCapturing || _importing || _foregroundLookup is not null) return;
        if (CanCapture?.Invoke() == false) { StatusText.Text = "请先结束工具箱查询或 ADB 服务重启，再开始采集。"; return; }
        LogCaptureOptions options;
        try
        {
            var scoped = Package is not null;
            if (scoped && !int.TryParse(UserInput.Text.Trim(), out _)) throw new ArgumentException("Android 用户编号必须是非负整数。");
            var save = SaveLogsInput.IsChecked == true;
            options = new(_serial, save ? FolderInput.Text.Trim() : null, CrashInput.IsChecked == true,
                Package, scoped ? int.Parse(UserInput.Text.Trim()) : 0, ActiveProfile, SaveToDisk: save);
            options.Validate();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; return; }
        DismissForeground();
        _listing?.Cancel();
        if (options.HttpProfile is null) RawTab.IsChecked = true;
        SettingsPanel.Visibility = Visibility.Collapsed;
        SettingsButton.Content = "设置  ▾";
        using var operation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _captureCompletion = completion.Task;
        _operation = operation; CaptureStateChanged?.Invoke(this, EventArgs.Empty); UpdateControls();
        StatusText.Text = "正在检查日志能力…";
        string? saveWarning = null;
        bool started = false;
        void UpdateSession(Action update) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_closed && ReferenceEquals(_operation, operation)) update();
        }));
        try
        {
            var result = await _service.CaptureAsync(options, ReceiveLine, session =>
            {
                ResetBuffer();
                UpdateSession(() =>
                {
                    started = true;
                    ResetViews();
                    RenderPreview();
                    SetStorage(null, null, options.SaveToDisk);
                    if (!operation.IsCancellationRequested)
                        StatusText.Text = $"正在采集 · {session.Scope} · {options.HttpProfile?.DisplayName ?? "原始日志"}";
                });
            }, operation.Token, ReceiveExchange, warning => { lock (_sync) { _httpWarning = warning; _httpDirty = true; } },
            onFolderReady: folder => UpdateSession(() => SetStorage(folder, saveWarning, true)),
            onSaveFailed: warning => UpdateSession(() =>
            {
                saveWarning = warning;
                SetStorage(_captureFolder, warning);
                StatusText.Text = warning;
            }));
            if (!_closed)
            {
                SetStorage(result.Session.Folder, result.SaveWarning);
                var state = _deviceReady ? (result.Stopped ? "已停止" : "采集已结束") : "设备已离线，采集已停止";
                var summary = result.SaveWarning ?? (result.Session.Folder is null
                    ? "本次仅在内存中预览，可手动导出。"
                    : $"已保存 {result.FileCount} 卷 / {result.BytesWritten:N0} 字节。 {result.Session.Folder}");
                StatusText.Text = $"{state} · {summary}";
            }
        }
        catch (OperationCanceledException) { if (!_closed) StatusText.Text = "已取消启动采集，保留已有日志。"; }
        catch (Exception ex)
        {
            if (!_closed)
            {
                StatusText.Text = "采集失败，已停止：" + ex.Message;
                if (started && options.SaveToDisk)
                    SetStorage(_captureFolder, saveWarning ?? "采集异常结束，日志可能不完整。");
            }
        }
        finally
        {
            DismissForeground();
            _operation = null;
            try
            {
                CaptureStateChanged?.Invoke(this, EventArgs.Empty);
                if (!_closed)
                {
                    lock (_sync) _httpDirty = true;
                    RenderPreview();
                    UpdateControls();
                }
            }
            finally { completion.TrySetResult(); }
        }
    }
    private void SetStorage(string? folder, string? warning, bool saving = false)
    {
        _captureFolder = folder;
        FolderButton.IsEnabled = folder is not null;
        FolderButton.ToolTip = folder;
        var pending = !IsCapturing && SaveLogsInput.IsChecked == true;
        StorageText.Text = warning is not null ? "保存失败" :
            saving ? (folder is null ? "准备保存" : "正在保存") :
            folder is not null ? "已保存" : pending ? "下次将保存" : "仅内存";
        StorageText.Foreground = warning is not null ? Brushes.Firebrick : folder is null ? Brushes.DarkSlateBlue : Brushes.SeaGreen;
        StorageText.ToolTip = warning ?? folder ?? (saving ? "正在创建保存目录" :
            pending ? "开始采集时自动创建目录" : "日志仅在内存中预览，关闭窗口后释放。");
    }

    private void ReceiveLine(LogCaptureLine line)
    {
        lock (_sync)
        {
            _lines.Enqueue(new(++_totalLines, line)); _characters += line.Text.Length; _dirty = true;
            while (_lines.Count > 10_000 || _characters > 4 * 1024 * 1024) _characters -= _lines.Dequeue().Line.Text.Length;
        }
    }
    private void ResetBuffer()
    {
        lock (_sync)
        {
            _lines.Clear(); _characters = 0; _totalLines = 0; _dirty = true;
            _history.Clear(); _httpSize = 0; _httpWarning = ""; _httpDirty = true;
            _importedJson = false; _ignoreHttpThrough = 0;
        }
    }

    private void ResetViews()
    {
        // Release both tabs, including the hidden tab, before announcing a new session.
        LogText.ItemsSource = _visibleLines = [];
        RequestList.ItemsSource = null;
        ShowRequest(null);
        lock (_sync) _dirty = _httpDirty = true;
    }

    private void RenderPreview()
    {
        if (_closed || !_ready) return;
        if (HttpTab.IsChecked == true) { RenderRequests(); return; }
        RawRow[] lines;
        long total;
        lock (_sync)
        {
            if (!_dirty) return;
            total = _totalLines;
            lines = _lines.ToArray();
            _dirty = false;
        }
        var level = "VDIWEF"[Math.Clamp(LevelInput.SelectedIndex, 0, 5)];
        var tag = TagInput.Text.Trim();
        var keyword = KeywordInput.Text.Trim();
        var next = lines.Where(row => row.Line.Matches(level, tag, keyword)).ToArray();
        var last = _visibleLines.LastOrDefault()?.Number;
        if (last != next.LastOrDefault()?.Number || !_visibleLines.SequenceEqual(next))
        {
            var scroll = FindScroll(LogText);
            var top = (int)(scroll?.VerticalOffset ?? 0);
            var anchor = top < _visibleLines.Length ? _visibleLines[top].Number : 0;
            _visibleLines = next;
            // ListBox retains matching record values in one reset. Re-adding selected rows
            // individually makes a single update after Ctrl+A take several seconds.
            LogText.ItemsSource = next;
            if (_follow && next.Length > 0) LogText.ScrollIntoView(next[^1]);
            else if (anchor > 0) scroll?.ScrollToVerticalOffset(Math.Max(0, Array.FindIndex(next, x => x.Number >= anchor)));
        }
        RawEmpty.Text = lines.Length == 0 ? "等待采集日志" : "没有符合筛选条件的日志";
        RawEmpty.Visibility = next.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewInfo.Text = $"累计 {total:N0} 行 · 预览 {lines.Length:N0} 行 · 匹配 {next.Length:N0} 行";
    }

    private static ScrollViewer? FindScroll(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer viewer) return viewer;
            if (FindScroll(child) is { } nested) return nested;
        }
        return null;
    }

    private sealed record RawRow(long Number, LogCaptureLine Line)
    {
        public string Brush => Line.Level switch
        {
            'E' or 'F' or 'A' => "#FF9096", 'W' => "#FFD17C", 'D' => "#8DBEFE", 'I' => "#87EAC5", _ => "#D5DFEF"
        };
        public override string ToString() => Line.Text;
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) { lock (_sync) _dirty = true; }
    private void View_Changed(object sender, RoutedEventArgs e) { if (_ready) ChangeView(); }
    private void ChangeView()
    {
        var http = HttpTab.IsChecked == true;
        ClearPreviewButton.Content = http ? "清空请求" : "清空日志";
        UpdateScrollButton();
        HttpFilters.Visibility = HttpPanel.Visibility = http ? Visibility.Visible : Visibility.Collapsed;
        RawFilters.Visibility = RawPanel.Visibility = http ? Visibility.Collapsed : Visibility.Visible;
        lock (_sync) _dirty = _httpDirty = true;
        RenderPreview();
    }

    private void UpdateScrollButton() => PauseScrollButton.Content = _follow ? "暂停滚动" : "继续滚动";

    private void PauseScroll_Click(object sender, RoutedEventArgs e)
    {
        _follow = !_follow;
        UpdateScrollButton();
        if (!_follow) return;
        RenderPreview();
        if (HttpTab.IsChecked == true) FindScroll(RequestList)?.ScrollToTop();
        else if (_visibleLines.Length > 0) LogText.ScrollIntoView(_visibleLines[^1]);
    }

    private void ClearPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_importing) return;
        var http = HttpTab.IsChecked == true;
        lock (_sync)
        {
            if (http)
            {
                _history.Clear(); _httpSize = 0; _httpWarning = ""; _httpDirty = true;
                _importedJson = false;
                // Late response fragments may still complete requests started before Clear.
                _ignoreHttpThrough = _totalLines;
            }
            else
            {
                // Keep absolute line numbers for links from the request tab.
                _lines.Clear(); _characters = 0; _dirty = true;
            }
        }
        RenderPreview();
        StatusText.Text = http ? "已清空请求预览，原始日志保留。" : "已清空日志预览，接口请求保留。";
    }

    private void CopyRaw_Click(object sender, RoutedEventArgs e)
    {
        var selected = LogText.SelectedItems.OfType<RawRow>().OrderBy(row => row.Number).ToArray();
        CopyText(string.Join(Environment.NewLine, (selected.Length > 0 ? selected : _visibleLines).Select(r => r.Line.Text)));
    }

    private void Raw_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { CopyRaw_Click(sender, e); e.Handled = true; }
    }

    private void UpdateControls()
    {
        var available = !_closed && !_closeRequested && _deviceReady && !_importing && _foregroundLookup is null;
        ForegroundButton.IsEnabled = available && _operation?.IsCancellationRequested != true;
        ForegroundButton.Content = _foregroundLookup is null ? "当前前台" : "读取中…";
        StartButton.IsEnabled = available && !IsCapturing;
        StopButton.IsEnabled = !_closed && IsCapturing && _operation?.IsCancellationRequested != true;
        ClearPreviewButton.IsEnabled = !_importing;
        DeviceInput.IsEnabled = !IsCapturing && !_importing;
        SaveLogsInput.IsEnabled = CaptureSettings.IsEnabled = PackageInput.IsEnabled =
            PasteButton.IsEnabled = ImportButton.IsEnabled = DeviceInput.IsEnabled && _foregroundLookup is null;
    }
    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择日志保存父目录（每次采集创建独立子目录）" };
        if (Directory.Exists(FolderInput.Text)) dialog.InitialDirectory = FolderInput.Text;
        if (dialog.ShowDialog(this) == true) FolderInput.Text = dialog.FolderName;
    }
    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try { if (_captureFolder is not null) Process.Start(new ProcessStartInfo(_captureFolder) { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "打开目录失败：" + ex.Message; }
    }
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        RenderPreview();
        var dialog = new SaveFileDialog { Title = "导出当前筛选后的日志预览", Filter = "文本文件 (*.txt)|*.txt", FileName = $"log-preview-{DateTime.Now:yyyyMMdd-HHmmss}.txt" };
        if (dialog.ShowDialog(this) != true) return;
        var text = string.Join(Environment.NewLine, _visibleLines.Select(r => r.Line.Text));
        try { await File.WriteAllTextAsync(dialog.FileName, text, new UTF8Encoding(false)); if (!_closed) StatusText.Text = "当前预览已导出：" + dialog.FileName; }
        catch (Exception ex) { if (!_closed) StatusText.Text = "导出失败：" + ex.Message; }
    }
}
