using System.Diagnostics;
using AdbDesk.Core;

namespace AdbDesk.App;

public partial class MainWindow
{
    // List requests are serialized on the dispatcher. A timer tick never creates
    // a backlog, but an explicit refresh while listing schedules one more pass.
    private bool _refreshing, _refreshRequested;
    private int _listFailures;
    private readonly Dictionary<DeviceRow, CancellationTokenSource> _detailJobs = [];
    private int _activeDetailCount;
    private readonly HashSet<DeviceRow> _manualIpRequests = [];

    private async void DeviceTimer_Tick(object? sender, EventArgs e)
    {
        if (!_refreshing) await RefreshDevicesAsync();
    }

    private async Task RefreshDevicesAsync()
    {
        if (_isClosing || _adbRestarting || _adbService is null) return;
        if (_refreshing)
        {
            _refreshRequested = true;
            return;
        }
        _refreshing = true;
        try
        {
            do
            {
                _refreshRequested = false;
                if (_isClosing || _adbRestarting || _adbService is not { } adb) return;
                await RefreshListAsync(adb, _deviceRevision);
            } while (_refreshRequested);
        }
        finally { _refreshing = false; }
    }

    private bool IsCurrentList(AdbService adb, int revision) =>
        !_isClosing && !_adbRestarting && revision == _deviceRevision && ReferenceEquals(adb, _adbService);

    private async Task RefreshListAsync(AdbService adb, int revision)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            var list = await adb.GetDeviceListAsync(_lifetime.Token);
            if (!IsCurrentList(adb, revision)) return;
            App.Diagnostics?.RecordRefresh(timer.ElapsedMilliseconds, list.Count);
            WirelessDevicesChanged(list);
            _listFailures = 0;
            var serials = list.Select(device => device.Serial).ToHashSet(StringComparer.Ordinal);
            for (var i = Devices.Count - 1; i >= 0; i--)
            {
                var row = Devices[i];
                if (serials.Contains(row.Serial)) continue;
                CancelDetails(row);
                if (_mirrorService?.IsRunning(row.Serial) == true || row.IsConnectionBusy)
                {
                    row.Update(row.Device with { State = "stale" });
                    row.IsSelected = false;
                }
                else
                {
                    CloseMirrorToolbar(row.Serial);
                    row.PropertyChanged -= DeviceRow_PropertyChanged;
                    Devices.RemoveAt(i);
                }
            }

            foreach (var device in list.OrderByDescending(d => d.IsReady).ThenBy(d => d.Model))
            {
                var row = Devices.FirstOrDefault(item => item.Serial == device.Serial);
                if (row is null)
                {
                    row = new DeviceRow(device);
                    row.PropertyChanged += DeviceRow_PropertyChanged;
                    Devices.Add(row);
                }
                else if (row.Device.TransportId != device.TransportId || row.State != device.State)
                {
                    CancelDetails(row);
                    row.Update(device);
                    row.IsSelected = false;
                }
                else if (device.Transport != DeviceTransport.Unknown && device.Transport != row.Device.Transport)
                {
                    CancelDetails(row);
                    row.Update(row.Device with { Transport = device.Transport });
                }
                row.IsMirroring = _mirrorService?.IsRunning(device.Serial) == true;
                if (!_detailJobs.ContainsKey(row) && !_manualIpRequests.Contains(row))
                    _ = FillDetailsAsync(adb, revision, row, device);
            }
            UpdateDeviceSummary();
            PublishDevices();
            SetStatus(Devices.Count == 0 ? "未发现设备，请连接 USB 并在手机上确认调试授权" : $"已发现 {Devices.Count} 台设备",
                Devices.Count == 0 ? StatusKind.Neutral : StatusKind.Ready);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsCurrentList(adb, revision)) return;
            App.Diagnostics?.RecordRefresh(timer.ElapsedMilliseconds, null);
            App.Diagnostics?.RecordException("device-list", ex);
            // A failed list operation is not reliable evidence of a disconnect.
            if (++_listFailures == 1)
            {
                SetStatus("设备查询暂时失败，已保留列表，稍后自动重试。", StatusKind.Warning);
                return;
            }
            foreach (var row in Devices)
            {
                CancelDetails(row);
                row.Update(row.Device with { State = "stale" });
                row.IsSelected = false;
            }
            UpdateDeviceSummary();
            PublishDevices();
            SetStatus($"刷新设备失败：{ex.Message}", StatusKind.Error);
        }
    }

    private void PublishDevices()
    {
        var snapshot = Devices.Select(row => row.Device).ToArray();
        AdbConsole.UpdateDevices(snapshot);
        AppToolbox.UpdateDevices(snapshot);
    }

    private async Task FillDetailsAsync(AdbService adb, int revision, DeviceRow row, DeviceInfo device)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _detailJobs.Add(row, source);
        _activeDetailCount++;
        var timer = Stopwatch.StartNew();
        var previousNetwork = row.Device.Network;
        try
        {
            var updated = await adb.GetDeviceDetailsAsync(device, source.Token);
            if (source.IsCancellationRequested || !IsCurrentList(adb, revision) ||
                row.Device.TransportId != device.TransportId || row.State != device.State || !Devices.Contains(row)) return;
            if (updated.TimedOutAt is { } stage)
            {
                App.Diagnostics?.RecordDetailTimeout(stage, timer.ElapsedMilliseconds);
                // Keep completed probes, including the name and version when only the IP timed out.
                var old = row.Device;
                updated = updated with
                {
                    Transport = updated.Transport != DeviceTransport.Unknown ? updated.Transport : old.Transport,
                    DeviceName = updated.DeviceName.Length > 0 ? updated.DeviceName : old.DeviceName,
                    Model = stage == DeviceProbeStep.Network ? updated.Model : old.Model,
                    AndroidVersion = stage == DeviceProbeStep.Network ? updated.AndroidVersion : old.AndroidVersion,
                    WirelessPort = stage == DeviceProbeStep.Network ? updated.WirelessPort : old.WirelessPort,
                    Network = DeviceNetworkInfo.Empty with { Error = updated.DetailsError }
                };
            }
            if (!ReferenceEquals(previousNetwork, row.Device.Network))
                updated = updated with { Network = row.Device.Network };
            if (updated == row.Device) return;
            var oldName = row.DisplayName;
            row.Update(updated);
            if (oldName != row.DisplayName) PublishDevices();
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex) { App.Diagnostics?.RecordException("device-details", ex); }
        finally
        {
            if (_detailJobs.TryGetValue(row, out var current) && ReferenceEquals(current, source))
                _detailJobs.Remove(row);
            _activeDetailCount--;
        }
    }

    private void CancelDetails(DeviceRow row)
    {
        if (_detailJobs.Remove(row, out var source)) source.Cancel();
    }

    private void CancelAllDetails()
    {
        foreach (var row in _detailJobs.Keys.ToArray()) CancelDetails(row);
    }
}
