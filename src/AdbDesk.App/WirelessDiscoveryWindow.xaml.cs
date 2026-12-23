using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using AdbDesk.Core;

namespace AdbDesk.App;

public partial class WirelessDiscoveryWindow : Window
{
    private readonly WirelessDiscoveryService _discovery;
    private readonly PairingService _pairing;
    private readonly AdbService _adb;
    private readonly Func<string, Task> _connected;
    private readonly Action<string> _openPairing;
    private CancellationTokenSource? _operation;
    private bool _closed;
    private bool _hasSnapshot;
    private bool _refreshPending;
    private bool _statusIsWarning;
    private WirelessDiscoverySnapshot? _latest;
    private HotspotSnapshot _hotspot = new(false, [], "");
    private readonly Dictionary<HotspotClient, string> _ports = [];
    private int _snapshotRevision;
    private long _hotspotReadAt;
    private bool _refreshAfterInput;
    private MainWindow? Host => Owner as MainWindow;
    private WirelessPreferences Settings => Host?.WirelessSettings ?? WirelessPreferences.Default;
    internal bool NeedsRetry => _latest?.Services.Count == 0 || _latest?.Services.Any(s => s.IsEndpointUnconfirmed) == true ||
        ServicesList.Items.OfType<ServiceRow>().Any(r => r.IsHotspot);

    public WirelessDiscoveryWindow(WirelessDiscoveryService discovery, PairingService pairing, AdbService adb,
        Func<string, Task> connected, Action<string> openPairing)
    {
        _discovery = discovery;
        _pairing = pairing;
        _adb = adb;
        _connected = connected;
        _openPairing = openPairing;
        InitializeComponent();
    }

    public bool IsBusy => _operation is not null;

    public Func<DeviceInfo, CancellationToken, Task<DisconnectResult>>? DisconnectAsync { get; set; }

    public Task RefreshAfterPairingAsync()
    {
        if (_closed) return Task.CompletedTask;
        if (IsBusy)
        {
            _refreshPending = true;
            return Task.CompletedTask;
        }
        return RefreshAsync();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        FitToWorkArea();
        UpdateSwitches();
        await RefreshAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private Task RefreshAsync() => RunOperationAsync(async token =>
    {
        ShowStatus("正在搜索无线 ADB 服务（含电脑热点）…", false);
        var snapshot = await RefreshSnapshotAsync(token);
        if (snapshot is null)
        {
            ShowStatus("本次刷新未完成，请查看下方发现提示。", true);
            return;
        }
        var cleanup = snapshot.RemovedStaleEndpoints > 0
            ? $"已移除 {snapshot.RemovedStaleEndpoints} 个同服务的失效地址。" : "";
        ShowStatus(ServicesList.Items.Count == 0
            ? "暂未发现设备。请确认手机已开启无线调试，也可使用手动配对 / 连接。"
            : $"列表已更新。{cleanup}热点设备缺少端口时，填写手机无线调试主页的连接端口即可。", false);
    });

    private async Task<WirelessDiscoverySnapshot?> RefreshSnapshotAsync(CancellationToken token)
    {
        _refreshPending = false;
        try
        {
            _snapshotRevision++;
            var discovery = Task.Run(() => _discovery.DiscoverAsync(token), token);
            var clients = WindowsHotspot.ReadAsync(token);
            await Task.WhenAll(discovery, clients);
            token.ThrowIfCancellationRequested();
            if (_closed) return null;
            var snapshot = await discovery;
            _hotspotReadAt = Environment.TickCount64;
            RenderSnapshot(snapshot, await clients);
            return snapshot;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            token.ThrowIfCancellationRequested();
            ShowDiscoveryWarning($"发现失败：{exception.Message}" + (_hasSnapshot
                ? "\n当前保留上次列表；操作前会重新确认服务。"
                : "\n请检查 ADB、手机无线调试及局域网连接，也可使用手动配对 / 连接。"));
            return null;
        }
    }

    internal int SnapshotRevision => _snapshotRevision;

    internal async Task ApplyAutomaticSnapshotAsync(WirelessDiscoverySnapshot snapshot, bool readHotspot, int revision, CancellationToken token)
    {
        bool CanApply() => !_closed && !IsBusy && revision == _snapshotRevision && !token.IsCancellationRequested;
        if (!CanApply()) return;
        var hotspot = _hotspot;
        if (readHotspot || Environment.TickCount64 - _hotspotReadAt >= 15000)
        {
            hotspot = await WindowsHotspot.ReadAsync(token);
            if (!CanApply()) return;
        }
        // Preserve input focus while the user is typing. Enter always revalidates the live hotspot lease.
        if (Keyboard.FocusedElement is TextBox { Name: "ConnectionPort" } input && input.IsDescendantOf(ServicesList))
        {
            _refreshAfterInput = true;
            return;
        }
        if (!ReferenceEquals(hotspot, _hotspot)) _hotspotReadAt = Environment.TickCount64;
        RenderSnapshot(snapshot, hotspot);
        if (!_statusIsWarning && StatusText.Text.StartsWith("暂未发现设备") && ServicesList.Items.Count > 0)
            ShowStatus("已发现设备，列表已自动更新。", false);
    }

    private void RenderSnapshot(WirelessDiscoverySnapshot snapshot, HotspotSnapshot hotspot)
    {
        _refreshAfterInput = false;
        _latest = snapshot;
        _hotspot = hotspot;
        _hasSnapshot = true;
        Host?.ObserveWireless(snapshot);
        var rows = WirelessOverview.Build(snapshot, hotspot).Select(entry =>
        {
            var saved = entry.Type == WirelessServiceEntry.ConnectType ? Settings.Devices.FirstOrDefault(d => d.Name == entry.Name) : null;
            var client = WirelessOverview.ManualClient(entry, hotspot);
            return new ServiceRow(entry)
            {
                Client = client,
                Port = client is not null ? _ports.GetValueOrDefault(client, "") : "",
                Remembered = saved is not null,
                ShowRemember = saved is not null || entry.IsConnected && WirelessPreferences.IsUnique(snapshot, entry),
                Mirror = saved?.AutoMirror == true,
                Paused = saved is not null && Host?.IsPaused(entry.Name) == true
            };
        }).ToArray();
        ServicesList.ItemsSource = rows;
        ServiceCountText.Text = $"已连接 {rows.Count(r => r.Entry.IsConnected)}  ·  服务 {snapshot.Services.Count}  ·  热点 {hotspot.Clients.Count}";
        EmptyState.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowDiscoveryWarning(snapshot.Warning);
        UpdateSwitches();
        UpdateDiagnostics();
    }

    internal void UpdateDiagnostics()
    {
        if (_closed) return;
        var hotspot = _hotspot.Warning.Length > 0 ? _hotspot.Warning :
            _hotspot.IsOn ? $"已开启，{_hotspot.Clients.Count} 台客户端" : "未开启";
        var counts = _latest is { } s
            ? $"ADB 发现 {s.AdbServiceCount} 项，局域网发现 {s.LanServiceCount} 项，已移除 {s.RemovedStaleEndpoints} 个失效地址。\n" +
              (s.DeviceListConfirmed ? $"ADB 无线传输 {s.WirelessDevices.Count} 条，在线 {s.WirelessDevices.Count(d => d.IsReady)} 条。" : "未确认 ADB 传输状态。")
            : "等待首次发现。";
        DiagnosticText.Text = $"{counts}\n电脑热点 {hotspot.TrimEnd('。')}。热点不提供调试端口。未连接时无法确认配对状态。\n" +
            $"未发现服务时请检查无线调试、VPN 和局域网组播。\n{Host?.WirelessStatus}".TrimEnd();
    }

    private void UpdateSwitches()
    {
        AutoDiscover.IsChecked = Settings.AutoDiscover;
        AutoReconnect.IsChecked = Settings.AutoReconnect;
        AutoDiscover.IsEnabled = !IsBusy;
        AutoReconnect.IsEnabled = !IsBusy && Settings.AutoDiscover;
        RememberedButton.Content = $"已记住 {Settings.Devices.Length} 台 ▾";
        RememberedButton.IsEnabled = !IsBusy && Settings.Devices.Length > 0;
    }

    private void ChangeSettings(WirelessPreferences settings, string message)
    {
        if (_closed || IsBusy || Host is not { } host) return;
        try
        {
            host.SaveWirelessSettings(settings);
            ShowStatus(message, false);
        }
        catch (Exception ex) { ShowStatus("保存重连设置失败：" + ex.Message, true); }
        UpdateSwitches();
        if (_latest is not null) RenderSnapshot(_latest, _hotspot);
    }

    private void Switch_Click(object sender, RoutedEventArgs e)
    {
        var value = Settings with { AutoDiscover = AutoDiscover.IsChecked == true, AutoReconnect = AutoReconnect.IsChecked == true };
        ChangeSettings(value, !value.AutoDiscover ? "已暂停自动发现与重连，仍可手动刷新。" :
            value.AutoReconnect ? "仅对勾选了“自动重连”的设备生效。关闭此窗口后仍可重连。" : "自动重连已暂停，保留设备选择。");
    }

    private void Forget(string name) =>
        ChangeSettings(Settings with { Devices = Settings.Devices.Where(d => d.Name != name).ToArray() }, "已取消此设备的自动重连和投屏。");

    private async void Remember_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: ServiceRow row } || Host is not { } host) return;
        if (row.Remembered) { Forget(row.Entry.Name); return; }
        await RunOperationAsync(async token =>
        {
            ShowStatus("正在核对当前无线连接和手机序列号…", false);
            var current = await RevalidateAsync(row.Entry, token);
            if (current is null || !current.IsConnected || current.Device?.Serial != row.Entry.Device?.Serial ||
                current.Device?.TransportId != row.Entry.Device?.TransportId || _latest is null ||
                !WirelessPreferences.IsUnique(_latest, current))
            {
                ShowStatus("设备已变化或存在多个地址，请确认已连接的无线调试服务后重试。", true);
                return;
            }
            await host.EnableWirelessRuleAsync(current, token);
            ShowStatus(Settings.AutoDiscover && Settings.AutoReconnect
                ? "已记住此设备。手动断开后，本次运行将暂停对它的重连。"
                : "已记住此设备。打开上方的自动发现和自动重连开关后生效。", false);
        });
        if (!_closed && _latest is not null) RenderSnapshot(_latest, _hotspot);
    }

    private void Mirror_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: ServiceRow row } || !row.Remembered) return;
        var devices = Settings.Devices.Select(rule => rule.Name == row.Entry.Name
            ? rule with { AutoMirror = !row.Mirror } : rule).ToArray();
        ChangeSettings(Settings with { Devices = devices }, row.Mirror ? "已关闭自动投屏。" : "已开启重连后投屏。");
    }

    private void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ServiceRow row }) Resume(row.Entry.Name);
    }

    private void Resume(string name)
    {
        Host?.ResumeWireless(name);
        if (_latest is not null) RenderSnapshot(_latest, _hotspot);
        ShowStatus("已取消此设备的暂停状态。自动重连需要开启上方两个开关。", false);
    }

    private void Remembered_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = RememberedButton };
        foreach (var rule in Settings.Devices)
        {
            var item = new MenuItem { Header = rule.DisplayName + "  ·  " + rule.Name };
            if (Host?.IsPaused(rule.Name) == true)
            {
                var resume = new MenuItem { Header = "恢复重连" };
                resume.Click += (_, _) => Resume(rule.Name);
                item.Items.Add(resume);
            }
            var forget = new MenuItem { Header = "取消自动重连和投屏" };
            forget.Click += (_, _) => Forget(rule.Name);
            item.Items.Add(forget);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async Task<WirelessServiceEntry?> RevalidateAsync(WirelessServiceEntry selected, CancellationToken token)
    {
        var snapshot = await RefreshSnapshotAsync(token);
        if (snapshot is null)
        {
            ShowStatus("无法确认当前服务，未发送操作请求。请刷新后重试。", true);
            return null;
        }

        if (selected.Type == WirelessOverview.Direct)
        {
            var device = snapshot.WirelessDevices.FirstOrDefault(d => d.Serial == selected.Endpoint);
            return selected with { Device = device };
        }
        var sameService = snapshot.Services.Where(candidate =>
            string.Equals(candidate.Name, selected.Name, StringComparison.Ordinal) &&
            string.Equals(candidate.Type, selected.Type, StringComparison.Ordinal)).ToArray();
        var exact = sameService.Where(candidate =>
            string.Equals(candidate.Endpoint, selected.Endpoint, StringComparison.Ordinal)).ToArray();
        // A service can announce a new port. Only a unique, fresh identity may replace the selected endpoint.
        var current = exact.Length == 1 ? exact[0] : exact.Length == 0 && sameService.Length == 1 ? sameService[0] : null;
        if (current is null)
            ShowStatus(sameService.Length == 0
                ? "该服务已消失，未发送操作请求。列表已刷新，请重新选择。"
                : "该服务存在多个地址，无法确认目标，未发送操作请求。列表已刷新，请重新选择。", true);
        return current;
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ServiceRow row } || row.Entry.IsPairing) return;
        Host?.InterruptAutoConnect();
        if (row.Client is { } client && (row.IsHotspot || !string.IsNullOrWhiteSpace(_ports.GetValueOrDefault(client))))
        {
            await ConnectHotspotAsync(client);
            return;
        }
        await RunOperationAsync(async token =>
        {
            ShowStatus("正在重新确认连接服务…", false);
            var current = await RevalidateAsync(row.Entry, token);
            if (current is null) return;
            if (current.IsPairing)
            {
                ShowStatus("这是配对服务，请使用“配对”按钮。配对端口不能用于连接。", true);
                return;
            }
            if (current.IsConnected)
            {
                ShowStatus($"{current.DisplayName} 已连接，无需重复连接。", false);
                return;
            }

            await ConnectEndpointAsync(current.Endpoint, token);
        });
    }

    private void Port_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_closed && _refreshAfterInput && !IsBusy) Host?.ScheduleWirelessRefresh(networkChanged: true);
        _refreshAfterInput = false;
    }

    private void Port_Changed(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: ServiceRow { Client: { } client } } box)
            _ports[client] = box.Text;
    }

    private async void Port_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox { DataContext: ServiceRow { Client: { } client } }) return;
        e.Handled = true;
        Host?.InterruptAutoConnect();
        await ConnectHotspotAsync(client);
    }

    private Task ConnectHotspotAsync(HotspotClient client)
    {
        var endpoint = WirelessOverview.WithPort(client, _ports.GetValueOrDefault(client, ""));
        if (endpoint is null)
        {
            ShowStatus("请填写手机无线调试主页的连接端口（1–65535），不要填写配对码或配对端口。", true);
            return Task.CompletedTask;
        }
        return RunOperationAsync(async token =>
        {
            ShowStatus("正在确认热点设备…", false);
            var hotspot = await WindowsHotspot.ReadAsync(token);
            token.ThrowIfCancellationRequested();
            if (!hotspot.Clients.Contains(client))
            {
                ShowStatus("热点设备已变化或暂时无法核对，请刷新列表，或使用手动连接。", true);
                return;
            }
            if (_latest?.Services.Any(s => s.IsPairing && s.Endpoint == endpoint) == true)
            {
                ShowStatus("这是配对端口，请填写手机无线调试主页的连接端口。", true);
                return;
            }
            await ConnectEndpointAsync(endpoint, token);
        });
    }

    private async Task ConnectEndpointAsync(string endpoint, CancellationToken token)
    {
        ShowStatus($"正在连接并确认设备在线：{endpoint}…", false);
        try
        {
            var result = await _pairing.ConnectAsync(endpoint, token);
            token.ThrowIfCancellationRequested();
            if (_closed) return;
            ShowStatus(result.Message, !result.Connected);
            if (result.Connected)
            {
                var host = endpoint.Split(':')[0];
                foreach (var key in _ports.Keys.Where(key => key.Address == host).ToArray()) _ports.Remove(key);
                try { await _connected(string.IsNullOrWhiteSpace(result.Endpoint) ? endpoint : result.Endpoint); }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception) { ShowStatus($"设备已连接，但更新主窗口或连接记录失败：{exception.Message}", true); }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) { ShowStatus($"连接失败：{exception.Message}", true); }
        await RefreshAfterActionAsync(token);
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ServiceRow row } || row.Entry.IsPairing || row.Entry.Device is null) return;
        await RunOperationAsync(async token =>
        {
            ShowStatus("正在重新确认要断开的无线连接…", false);
            var current = await RevalidateAsync(row.Entry, token);
            if (current is null) return;
            var selectedDevice = row.Entry.Device;
            var exactDevice = current.Device;
            if (current.IsPairing || exactDevice is null || !exactDevice.IsNetworkConnection ||
                !string.Equals(exactDevice.Serial, selectedDevice.Serial, StringComparison.Ordinal) ||
                (selectedDevice.TransportId.HasValue && selectedDevice.TransportId != exactDevice.TransportId))
            {
                ShowStatus("此服务匹配的无线连接已变化或已断开，未发送断开请求。列表已刷新，请重新选择。", true);
                return;
            }

            ShowStatus($"正在断开当前无线连接：{exactDevice.Serial}…", false);
            try
            {
                var result = DisconnectAsync is { } disconnect
                    ? await disconnect(exactDevice, token)
                    : await _adb.DisconnectWirelessAsync(exactDevice, token);
                token.ThrowIfCancellationRequested();
                ShowStatus(result.Message, !result.Disconnected);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception) { ShowStatus($"断开失败：{exception.Message}", true); }
            await RefreshAfterActionAsync(token);
        });
    }

    private async Task RefreshAfterActionAsync(CancellationToken token)
    {
        // Restore the completed result if Cancel temporarily replaces it while the follow-up refresh unwinds.
        var outcome = StatusText.Text;
        var warning = _statusIsWarning;
        try { await RefreshSnapshotAsync(token); }
        catch (OperationCanceledException)
        {
            ShowDiscoveryWarning("操作后的发现刷新已取消；当前列表可能不是最新状态，请手动刷新确认。");
        }
        finally { ShowStatus(outcome, warning); }
    }

    private async void Pair_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ServiceRow row } || !row.Entry.IsPairing) return;
        string? endpoint = null;
        await RunOperationAsync(async token =>
        {
            ShowStatus("正在重新确认配对服务…", false);
            var current = await RevalidateAsync(row.Entry, token);
            if (current is null) return;
            if (!current.IsPairing)
            {
                ShowStatus("服务类型已变化，请重新选择配对服务。", true);
                return;
            }
            token.ThrowIfCancellationRequested();
            endpoint = current.Endpoint;
            ShowStatus($"请在配对窗口输入手机显示的配对码：{endpoint}。", false);
        });
        // The parent may show a modal pairing window; release our busy state before dispatching it.
        if (!_closed && !IsBusy && endpoint is not null) OpenPairing(endpoint);
    }

    private void ManualPairing_Click(object sender, RoutedEventArgs e)
    {
        if (!_closed && !IsBusy) OpenPairing(string.Empty);
    }

    private void OpenPairing(string endpoint)
    {
        try { _openPairing(endpoint); }
        catch (Exception exception) { ShowStatus($"无法打开配对窗口：{exception.Message}", true); }
    }

    private void CopyEndpoint_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || IsBusy || sender is not FrameworkElement { DataContext: ServiceRow row }) return;
        try
        {
            Clipboard.SetText(row.Entry.Endpoint);
            ShowStatus($"已复制{(row.Entry.IsPairing ? "配对" : "连接")}地址：{row.Entry.Endpoint}", false);
        }
        catch (Exception exception) { ShowStatus($"复制地址失败：{exception.Message}", true); }
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> action)
    {
        if (_closed || IsBusy) return;
        using var source = new CancellationTokenSource();
        _operation = source;
        SetBusy(true);
        try { await action(source.Token); }
        catch (OperationCanceledException)
        {
            ShowStatus("已取消等待。已提交给 ADB 的操作仍可能完成，请刷新确认设备状态。", true);
        }
        catch (Exception exception) { ShowStatus($"操作失败：{exception.Message}", true); }
        finally
        {
            if (ReferenceEquals(_operation, source))
            {
                _operation = null;
                if (!_closed)
                {
                    SetBusy(false);
                    if (_refreshPending)
                    {
                        _refreshPending = false;
                        await RefreshAsync();
                    }
                }
            }
        }
    }

    private void SetBusy(bool busy)
    {
        if (_closed) return;
        RefreshButton.IsEnabled = !busy;
        ManualPairingButton.IsEnabled = !busy;
        ServicesList.IsEnabled = !busy;
        UpdateSwitches();
        CancelButton.IsEnabled = busy;
    }

    private void ShowStatus(string message, bool warning)
    {
        if (_closed) return;
        _statusIsWarning = warning;
        StatusText.Text = message;
        StatusText.Foreground = warning ? new SolidColorBrush(Color.FromRgb(180, 83, 9)) : (Brush)FindResource("AccentBrush");
    }

    private void ShowDiscoveryWarning(string message)
    {
        if (_closed) return;
        DiscoveryWarningText.Text = message;
        DiscoveryWarning.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _operation is null) return;
        CancelButton.IsEnabled = false;
        _refreshPending = false;
        ShowStatus("正在取消等待…已提交给 ADB 的操作仍可能完成。", true);
        _operation.Cancel();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        _operation?.Cancel();
        // Each operation owns its source until its asynchronous work has unwound.
    }

    private void FitToWorkArea()
    {
        var work = SystemParameters.WorkArea;
        var monitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(monitor, ref info))
        {
            var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var origin = transform.Transform(new Point(info.Work.Left, info.Work.Top));
            var end = transform.Transform(new Point(info.Work.Right, info.Work.Bottom));
            work = new Rect(origin, end);
        }
        var availableWidth = Math.Max(1, work.Width - 16);
        var availableHeight = Math.Max(1, work.Height - 16);
        MinWidth = Math.Min(MinWidth, availableWidth);
        MinHeight = Math.Min(MinHeight, availableHeight);
        Width = Math.Min(Width, availableWidth);
        Height = Math.Min(Height, availableHeight);
        Left = WirelessWindowPlacement.Clamp(Left, work.Left, work.Right, Width);
        Top = WirelessWindowPlacement.Clamp(Top, work.Top, work.Bottom, Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private sealed class ServiceRow(WirelessServiceEntry entry)
    {
        public WirelessServiceEntry Entry { get; } = entry;
        public HotspotClient? Client { get; init; }
        public bool IsHotspot => Entry.Type == WirelessOverview.Hotspot;
        public bool ShowPort => Client is not null;
        public string PortTitle => IsHotspot ? "连接端口" : "改端口（可选）";
        public string Port { get; init; } = "";
        public bool ShowRemember { get; init; }
        public bool Remembered { get; init; }
        public bool Mirror { get; init; }
        public bool Paused { get; init; }
        public string DisplayName => string.IsNullOrWhiteSpace(Entry.DisplayName) ? "无线 Android 设备" : Entry.DisplayName;
        public string ServiceTypeText => Entry.Type switch
        {
            WirelessServiceEntry.ConnectType => "无线调试 · TLS",
            WirelessServiceEntry.LegacyType => "传统 TCP 调试",
            WirelessServiceEntry.PairingType => "无线配对",
            _ => Entry.Type
        };
        public string ServiceDescription => Entry.Type switch
        {
            WirelessOverview.Hotspot => "已接入电脑热点，暂未发现调试服务。请填写「无线调试」主页的端口。",
            WirelessOverview.Direct => "来自 ADB 连接列表 · 发现对应的无线调试服务后可设置自动重连",
            _ => $"{ServiceTypeText}  ·  {Entry.Name}" + (Paused ? "  ·  本次已暂停自动重连" : "")
        };
        public bool ShowConnect => !Entry.IsPairing && !Entry.IsConnected && Entry.Type != WirelessOverview.Direct;
        public bool ShowDisconnect => !Entry.IsPairing && Entry.Device?.IsNetworkConnection == true;
        public string StateText => IsHotspot ? "热点 · 待填端口" : Entry.IsPairing ? "等待配对" : Entry.Device?.State switch
        {
            "device" => "已连接",
            "unauthorized" => "等待授权",
            "offline" when Entry.IsEndpointUnconfirmed => "设备离线 · 地址待确认",
            "offline" => "设备离线",
            null when Entry.IsEndpointUnconfirmed => "地址待确认",
            null => "已发现 · 未连接",
            _ => $"状态：{Entry.Device.State}"
        };
        public Brush StateForeground => Entry.IsPairing ? Brushes.Purple : Entry.IsConnected ? Brushes.ForestGreen :
            Entry.Device is null ? new SolidColorBrush(Color.FromRgb(71, 85, 105)) : new SolidColorBrush(Color.FromRgb(180, 83, 9));
        public Brush StateBackground => new SolidColorBrush(Entry.IsPairing ? Color.FromRgb(250, 245, 255) :
            Entry.IsConnected ? Color.FromRgb(236, 253, 245) : Entry.Device is null ? Color.FromRgb(241, 245, 249) : Color.FromRgb(255, 247, 237));
    }
}
