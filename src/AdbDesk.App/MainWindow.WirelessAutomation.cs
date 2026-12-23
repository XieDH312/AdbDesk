using System.IO;
using System.Windows.Threading;
using AdbDesk.Core;

namespace AdbDesk.App;

public partial class MainWindow
{
    private static string WirelessSettingsPath => Path.Combine(UpdatePreferences.DataDirectory, "wireless-preferences.json");
    private readonly WirelessSession _wirelessSession = new();
    private WirelessDiscoveryService? _wirelessDiscovery;
    private CancellationTokenSource? _watchLifetime;
    private Task _watchTask = Task.CompletedTask;
    private Task _automaticRefresh = Task.CompletedTask;
    private readonly DispatcherTimer _wirelessDelay = new(DispatcherPriority.Background);
    private int _wirelessRetries;
    private string _wirelessTransports = "";
    private string _watchStatus = "";
    private string _lastAutoResult = "";
    private bool _hotspotChanged;
    private CancellationTokenSource? _automaticConnection;
    private Task _stoppingMonitor = Task.CompletedTask;
    internal WirelessPreferences WirelessSettings { get; private set; } = WirelessPreferences.Default;
    internal bool IsPaused(string name) => _wirelessSession.Paused(name);
    internal string WirelessStatus => string.Join("\n", new[] { _watchStatus, _lastAutoResult }.Where(s => s.Length > 0));

    private bool ShouldWatch => _servicesReady && !_isClosing && !_adbRestarting && WirelessSettings.AutoDiscover &&
        (_wirelessDiscoveryWindow is not null || WirelessSettings.HasEnabledDevices);

    private void InitializeWirelessDiscovery(ToolPaths paths)
    {
        _wirelessDiscovery = new(paths, Path.Combine(UpdatePreferences.DataDirectory, "wireless-device-names.json"));
        WirelessSettings = WirelessPreferences.Load(WirelessSettingsPath);
        _wirelessDelay.Tick -= WirelessDelay_Tick;
        _wirelessDelay.Tick += WirelessDelay_Tick;
        UpdateWirelessMonitor();
    }

    internal void SaveWirelessSettings(WirelessPreferences value)
    {
        value.Save(WirelessSettingsPath);
        InterruptAutoConnect();
        foreach (var previous in WirelessSettings.Devices)
            if (!value.Devices.Any(d => d.Name == previous.Name)) _wirelessSession.Forget(previous.Name);
        foreach (var rule in value.Devices.Where(rule => rule.AutoMirror &&
                     !WirelessSettings.Devices.Any(previous => previous.Name == rule.Name && previous.AutoMirror)))
            _wirelessSession.SkipCurrentMirror(rule);
        WirelessSettings = value;
        UpdateWirelessMonitor();
        if (ShouldWatch) ScheduleWirelessRefresh();
    }

    internal async Task EnableWirelessRuleAsync(WirelessServiceEntry row, CancellationToken token)
    {
        if (_toolPaths is not { } paths || row.Device is null || !row.IsConnected) return;
        var serial = await Task.Run(() => WirelessDiscoveryService.ReadWirelessSerialAsync(paths, row.Device, token), token);
        token.ThrowIfCancellationRequested();
        var rule = WirelessRule.Create(row, serial, false) ??
            throw new InvalidOperationException("无法将设备序列号与当前 TLS 服务对应，未启用自动重连。");
        SaveWirelessSettings(WirelessSettings with { Devices = [.. WirelessSettings.Devices.Where(d => d.Name != rule.Name), rule] });
        _wirelessSession.Resume(rule.Name);
    }

    internal void ResumeWireless(string name)
    {
        _wirelessSession.Resume(name);
        ScheduleWirelessRefresh();
    }

    internal void ObserveWireless(WirelessDiscoverySnapshot snapshot) => _wirelessSession.Observe(snapshot, WirelessSettings);

    private void UpdateWirelessMonitor()
    {
        if (!ShouldWatch)
        {
            _stoppingMonitor = StopWirelessMonitorAsync();
            return;
        }
        if (_watchLifetime is not null) return;
        var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _watchLifetime = source;
        _watchStatus = "正在订阅 ADB 服务变化…";
        _watchTask = WatchWirelessAsync(source.Token);
        if (_wirelessDiscoveryWindow is null) ScheduleWirelessRefresh();
    }

    private async Task WatchWirelessAsync(CancellationToken token)
    {
        void Post(Action action)
        {
            if (token.IsCancellationRequested || Dispatcher.HasShutdownStarted) return;
            Dispatcher.InvokeAsync(() => { if (!token.IsCancellationRequested && ShouldWatch) action(); });
        }
        void Status(string text) => Post(() =>
        {
            _watchStatus = text;
            _wirelessDiscoveryWindow?.UpdateDiagnostics();
        });
        try
        {
            await new AdbMdnsWatcher().WatchAsync(() => Post(() => ScheduleWirelessRefresh()), Status, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Status("无法订阅服务变化，可手动刷新。" + ex.Message); }
    }

    private async Task StopWirelessMonitorAsync()
    {
        _wirelessDelay.Stop();
        _watchStatus = "未订阅 ADB 服务变化。";
        if (_watchLifetime is not { } source) { await _stoppingMonitor; return; }
        _watchLifetime = null;
        source.Cancel();
        try { await Task.WhenAll(_watchTask, _automaticRefresh, _stoppingMonitor); }
        finally { source.Dispose(); }
    }

    private void WirelessDevicesChanged(IReadOnlyList<DeviceInfo> devices)
    {
        if (!ShouldWatch) return;
        var transports = string.Join("\n", devices.Where(d => d.IsNetworkConnection)
            .Select(d => $"{d.Serial}/{d.TransportId}/{d.State}").Order(StringComparer.Ordinal));
        if (transports == _wirelessTransports) return;
        _wirelessTransports = transports;
        ScheduleWirelessRefresh();
    }

    internal void ScheduleWirelessRefresh(bool networkChanged = false, int retries = 2, int delayMs = 450)
    {
        if (!ShouldWatch || _watchLifetime is null) return;
        if (networkChanged) InterruptAutoConnect();
        _hotspotChanged |= networkChanged;
        _wirelessRetries = retries;
        _wirelessDelay.Stop();
        _wirelessDelay.Interval = TimeSpan.FromMilliseconds(delayMs);
        _wirelessDelay.Start();
    }

    private bool ManualWirelessOperation => _quickConnecting || _pairingWindow?.IsVisible == true ||
        _wirelessDiscoveryWindow?.IsBusy == true || Devices.Any(d => d.IsDisconnecting || d.IsWirelessBusy);

    private void WirelessDelay_Tick(object? sender, EventArgs e)
    {
        _wirelessDelay.Stop();
        if (!ShouldWatch || _watchLifetime is null) return;
        if (!_automaticRefresh.IsCompleted || ManualWirelessOperation)
        {
            ScheduleWirelessRefresh(retries: _wirelessRetries, delayMs: 1100);
            return;
        }
        _automaticRefresh = RefreshWirelessAutomaticallyAsync(_watchLifetime.Token);
    }

    private async Task RefreshWirelessAutomaticallyAsync(CancellationToken token)
    {
        var retry = false;
        try
        {
            if (_wirelessDiscovery is not { } service || _toolPaths is not { } paths) return;
            var window = _wirelessDiscoveryWindow;
            var revision = _deviceRevision;
            var transports = _wirelessTransports;
            var windowRevision = window?.SnapshotRevision ?? 0;
            var readHotspot = _hotspotChanged;
            _hotspotChanged = false;
            var snapshot = await Task.Run(() => service.DiscoverAsync(token), token);
            token.ThrowIfCancellationRequested();
            if (!ShouldWatch) return;
            if (revision != _deviceRevision || transports != _wirelessTransports || ManualWirelessOperation || _hotspotChanged ||
                window is not null && window.SnapshotRevision != windowRevision)
            {
                ScheduleWirelessRefresh(readHotspot, _wirelessRetries, 1100);
                return;
            }
            ObserveWireless(snapshot);
            if (window is not null && window == _wirelessDiscoveryWindow)
            {
                await window.ApplyAutomaticSnapshotAsync(snapshot, readHotspot || _wirelessRetries == 0, windowRevision, token);
                retry = window.NeedsRetry;
            }
            token.ThrowIfCancellationRequested();
            if (!ShouldWatch || !WirelessSettings.HasEnabledDevices || _hotspotChanged) return;
            if (revision != _deviceRevision || transports != _wirelessTransports || ManualWirelessOperation) { ScheduleWirelessRefresh(); return; }
            retry |= WirelessSettings.Devices.Any(rule => !IsPaused(rule.Name) &&
                !snapshot.Services.Any(s => s.Name == rule.Name && s.Type == WirelessServiceEntry.ConnectType && s.IsConnected));
            foreach (var row in snapshot.Services.Where(s => s.IsConnected && s.Type == WirelessServiceEntry.ConnectType))
            {
                var rule = WirelessSettings.Devices.FirstOrDefault(d => d.Name == row.Name);
                if (rule is null || !_wirelessSession.NeedsMirror(rule, row.Device!) || !WirelessPreferences.IsUnique(snapshot, row)) continue;
                string serial;
                try { serial = await Task.Run(() => WirelessDiscoveryService.ReadWirelessSerialAsync(paths, row.Device!, token), token); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ReportAutomation(row, "暂时无法读取设备序列号：" + ex.Message);
                    retry = true;
                    continue;
                }
                token.ThrowIfCancellationRequested();
                if (!ShouldWatch || ManualWirelessOperation || revision != _deviceRevision || _hotspotChanged ||
                    !WirelessSettings.HasEnabledDevices || !WirelessSettings.Devices.Contains(rule) || IsPaused(rule.Name)) return;
                var device = Devices.FirstOrDefault(d => d.Serial == row.Device!.Serial && d.Device.TransportId == row.Device.TransportId && d.IsReady);
                if (device is null) { retry = true; continue; }
                _wirelessSession.MirrorHandled(rule, row.Device!);
                if (!rule.MatchesSerial(serial)) ReportAutomation(row, "设备身份未通过核对，已跳过自动投屏。");
                else if (!device.IsMirroring && !device.IsConnectionBusy) StartMirror(device);
            }

            if (!ShouldWatch || ManualWirelessOperation || token.IsCancellationRequested || revision != _deviceRevision ||
                transports != _wirelessTransports || _hotspotChanged) return;
            var addresses = LocalNetwork.ReadAddresses();
            foreach (var row in WirelessSettings.Candidates(snapshot, addresses).OrderBy(_wirelessSession.LastAttempt))
            {
                if (!_wirelessSession.BeginAttempt(row)) continue;
                // Only one connect per fresh read. Check the authorized phone before recording any success.
                var rule = WirelessSettings.Devices.Single(d => d.Name == row.Name);
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
                _automaticConnection = operation;
                try
                {
                    var result = await Task.Run(() => ConnectVerifiedAsync(paths, rule, row.Endpoint, operation.Token), operation.Token);
                    if (operation.IsCancellationRequested || revision != _deviceRevision || !ShouldWatch ||
                        !WirelessSettings.HasEnabledDevices || !WirelessSettings.Devices.Contains(rule) || IsPaused(rule.Name)) return;
                    ReportAutomation(row, result.Connected ? "自动重连成功，已核对手机序列号。" : result.Message);
                    if (result.Connected)
                    {
                        _wirelessSession.Resume(rule.Name);
                        RememberConnection(result.Endpoint, result.Message);
                        await RefreshDevicesAsync();
                    }
                }
                catch (OperationCanceledException) when (operation.IsCancellationRequested) { return; }
                finally { _automaticConnection = null; }
                break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _lastAutoResult = "自动发现未完成：" + ex.Message;
            _wirelessDiscoveryWindow?.UpdateDiagnostics();
            App.Diagnostics?.RecordException("wireless-auto", ex);
        }
        finally
        {
            if (!token.IsCancellationRequested && retry && _wirelessRetries > 0 && !_wirelessDelay.IsEnabled)
                ScheduleWirelessRefresh(retries: _wirelessRetries - 1, delayMs: _wirelessRetries == 2 ? 2400 : 5500);
        }
    }

    private static async Task<PairingResult> ConnectVerifiedAsync(ToolPaths paths, WirelessRule rule, string endpoint, CancellationToken token)
    {
        var pairing = new PairingService(paths)
        {
            ConfirmEndpointAsync = (target, _) => Task.FromResult(
                LocalNetwork.Compare(target, LocalNetwork.ReadAddresses()) == SubnetMatch.SameSubnet)
        };
        var result = await pairing.ConnectAsync(endpoint, token).ConfigureAwait(false);
        return await rule.VerifyAsync(result, (device, ct) => WirelessDiscoveryService.ReadWirelessSerialAsync(paths, device, ct), token)
            .ConfigureAwait(false);
    }

    internal void InterruptAutoConnect() => _automaticConnection?.Cancel();

    private void ReportAutomation(WirelessServiceEntry row, string message)
    {
        _lastAutoResult = $"{DateTime.Now:HH:mm:ss}  {row.Endpoint}  {message}";
        AppendMirrorLog(row.Endpoint, message);
        _wirelessDiscoveryWindow?.UpdateDiagnostics();
    }
}
