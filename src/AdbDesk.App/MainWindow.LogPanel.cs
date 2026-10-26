using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace AdbDesk.App;

public partial class MainWindow
{
    private DeviceLogLayoutPreferences _logPanelPreferences = new();
    private bool _logPanelReady, _applyingLogLayout, _resizingLogPanel;
    private double _logResizeStartHeight;
    private double _lastAppliedLogHeight = 150;
    private DependencyPropertyDescriptor? _logHeightDescriptor;
    private static string LogPanelPreferencesPath => Path.Combine(UpdatePreferences.DataDirectory, "layout-preferences.json");

    private void InitializeLogPanelLayout()
    {
        _logPanelPreferences = DeviceLogLayoutPreferences.Load(LogPanelPreferencesPath);
        _logPanelReady = true;
        UpdateLogPanelPresentation();
        DeviceManagementGrid.Loaded += (_, _) => ApplyLogPanelLayout();
        DeviceManagementGrid.SizeChanged += (_, _) => ApplyLogPanelLayout();
        DeviceManagementGrid.IsVisibleChanged += (_, _) => ApplyLogPanelLayout();
        MirrorControlsPanel.SizeChanged += (_, _) => ApplyLogPanelLayout();
        RuntimeLogHeader.SizeChanged += (_, _) => ApplyLogPanelLayout();
        RuntimeLogSplitter.DragStarted += RuntimeLogSplitter_DragStarted;
        RuntimeLogSplitter.DragCompleted += RuntimeLogSplitter_DragCompleted;
        RuntimeLogSplitter.PreviewKeyDown += RuntimeLogSplitter_PreviewKeyDown;
        ToggleRuntimeLogButton.Click += ToggleRuntimeLogButton_Click;
        MirrorLogList.IsVisibleChanged += (_, _) =>
        {
            if (!_isClosing && MirrorLogList.IsVisible && MirrorLogs.Count > 0)
                MirrorLogList.ScrollIntoView(MirrorLogs[^1]);
        };
        // Accessibility tools resize GridSplitter without keyboard or Thumb drag events.
        _logHeightDescriptor = DependencyPropertyDescriptor.FromProperty(
            System.Windows.Controls.RowDefinition.HeightProperty, typeof(System.Windows.Controls.RowDefinition));
        _logHeightDescriptor?.AddValueChanged(RuntimeLogRow, RuntimeLogRow_HeightChanged);
        Closed += (_, _) => _logHeightDescriptor?.RemoveValueChanged(RuntimeLogRow, RuntimeLogRow_HeightChanged);
    }

    private void UpdateLogPanelPresentation()
    {
        var collapsed = _logPanelPreferences.IsCollapsed;
        MirrorLogList.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        RuntimeLogSplitter.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ToggleRuntimeLogButton.Content = collapsed ? "展开 ▴" : "收起 ▾";
        ToggleRuntimeLogButton.ToolTip = collapsed
            ? "展开运行日志，恢复上次调整的高度"
            : "收起日志内容，为设备列表留出更多空间；日志继续记录";
        AutomationProperties.SetName(ToggleRuntimeLogButton, collapsed ? "展开运行日志" : "收起运行日志");
        if (collapsed)
        {
            RuntimeLogRow.MinHeight = 0;
            RuntimeLogRow.MaxHeight = double.PositiveInfinity;
            RuntimeLogRow.Height = GridLength.Auto;
            DevicesContentRow.MinHeight = 0;
        }
    }

    private DeviceLogLayoutBounds GetLogPanelBounds()
    {
        var available = DeviceManagementGrid.ActualHeight - DeviceControlsRow.ActualHeight - RuntimeLogSplitterRow.ActualHeight;
        var header = RuntimeLogHeader.ActualHeight + RuntimeLogHeader.Margin.Top + RuntimeLogHeader.Margin.Bottom
            + RuntimeLogCard.BorderThickness.Top + RuntimeLogCard.BorderThickness.Bottom;
        return DeviceLogLayout.Calculate(available, header, _logPanelPreferences.ExpandedHeight);
    }

    private void ApplyLogPanelLayout()
    {
        // Hidden tabs and the first measure have no usable height. Neither may overwrite the saved preference.
        if (!_logPanelReady || _applyingLogLayout || _resizingLogPanel || _isClosing ||
            !DeviceManagementGrid.IsLoaded || !DeviceManagementGrid.IsVisible || DeviceManagementGrid.ActualHeight <= 0)
            return;
        _applyingLogLayout = true;
        try
        {
            if (_logPanelPreferences.IsCollapsed)
            {
                UpdateLogPanelPresentation();
                return;
            }
            var bounds = GetLogPanelBounds();
            RuntimeLogRow.MinHeight = 0;
            RuntimeLogRow.MaxHeight = bounds.MaximumLogHeight;
            RuntimeLogRow.MinHeight = bounds.MinimumLogHeight;
            DevicesContentRow.MinHeight = bounds.MinimumDeviceHeight;
            RuntimeLogRow.Height = new GridLength(bounds.LogHeight);
            _lastAppliedLogHeight = bounds.LogHeight;
            RuntimeLogSplitter.IsEnabled = bounds.MaximumLogHeight - bounds.MinimumLogHeight > 0.5;
        }
        finally { _applyingLogLayout = false; }
    }

    private void RuntimeLogSplitter_DragStarted(object sender, DragStartedEventArgs e)
    {
        _resizingLogPanel = true;
        _logResizeStartHeight = RuntimeLogRow.ActualHeight;
    }

    private void RuntimeLogSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _resizingLogPanel = false;
        var requestedHeight = RuntimeLogRow.Height.IsAbsolute ? RuntimeLogRow.Height.Value : RuntimeLogRow.ActualHeight;
        if (e.Canceled || _isClosing || Math.Abs(requestedHeight - _logResizeStartHeight) < 0.5)
        {
            ApplyLogPanelLayout();
            return;
        }
        SetPreferredLogHeight(requestedHeight, _logResizeStartHeight);
    }

    private void RuntimeLogSplitter_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down) || _logPanelPreferences.IsCollapsed || _isClosing) return;
        e.Handled = true;
        if (_resizingLogPanel) return;
        // Increasing the lower row moves the divider upwards, matching the mouse gesture.
        SetPreferredLogHeight(RuntimeLogRow.ActualHeight + (e.Key == Key.Up ? 20 : -20), RuntimeLogRow.ActualHeight);
    }

    private void RuntimeLogRow_HeightChanged(object? sender, EventArgs e)
    {
        if (!_logPanelReady || _applyingLogLayout || _resizingLogPanel || _isClosing ||
            _logPanelPreferences.IsCollapsed || !DeviceManagementGrid.IsLoaded || !DeviceManagementGrid.IsVisible ||
            !RuntimeLogRow.Height.IsAbsolute) return;
        SetPreferredLogHeight(RuntimeLogRow.Height.Value, _lastAppliedLogHeight);
    }

    private void SetPreferredLogHeight(double requestedHeight, double previousHeight)
    {
        if (_isClosing || _logPanelPreferences.IsCollapsed) return;
        var bounds = GetLogPanelBounds();
        var height = Math.Clamp(requestedHeight, bounds.MinimumLogHeight, bounds.MaximumLogHeight);
        if (Math.Abs(height - previousHeight) < 0.5)
        {
            ApplyLogPanelLayout();
            return;
        }
        _logPanelPreferences = (_logPanelPreferences with { ExpandedHeight = Math.Round(height, 1) }).Normalize();
        ApplyLogPanelLayout();
        SaveLogPanelPreferences();
    }

    private void ToggleRuntimeLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing) return;
        _logPanelPreferences = _logPanelPreferences with { IsCollapsed = !_logPanelPreferences.IsCollapsed };
        UpdateLogPanelPresentation();
        ApplyLogPanelLayout();
        SaveLogPanelPreferences();
    }

    private void SaveLogPanelPreferences()
    {
        try { _logPanelPreferences.Save(LogPanelPreferencesPath); }
        catch (Exception ex) { SetStatus("日志区域设置未能保存：" + ex.Message, StatusKind.Warning); }
    }
}
