using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Threading;
using AdbDesk.Core;

namespace AdbDesk.App;

public partial class MainWindow
{
    private const int MirrorLogLimit = 300;
    private readonly Queue<string> _pendingMirrorLogs = new();
    private readonly HashSet<string> _changedMirrors = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _mirrorFlush = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly MirrorLogBuffer _mirrorLogs = [];
    private bool _flushScheduled;
    public ObservableCollection<string> MirrorLogs => _mirrorLogs;

    private void MirrorService_Changed(MirrorEvent update)
    {
        lock (_pendingMirrorLogs)
        {
            // Preserve state transitions even if a flood of output evicts the log text.
            _changedMirrors.Add(update.Serial);
            if (!string.IsNullOrWhiteSpace(update.Message))
            {
                if (_pendingMirrorLogs.Count >= MirrorLogLimit) _pendingMirrorLogs.Dequeue();
                _pendingMirrorLogs.Enqueue($"{DateTime.Now:HH:mm:ss}  [{update.Serial}]  {update.Message.Trim()}");
            }
            if (_flushScheduled) return;
            _flushScheduled = true;
        }
        Dispatcher.InvokeAsync(_mirrorFlush.Start, DispatcherPriority.Background);
    }

    private void FlushMirrorEvents(object? sender, EventArgs e)
    {
        _mirrorFlush.Stop();
        string[] serials;
        string[] logs;
        lock (_pendingMirrorLogs)
        {
            serials = _changedMirrors.ToArray();
            logs = _pendingMirrorLogs.ToArray();
            _changedMirrors.Clear();
            _pendingMirrorLogs.Clear();
            _flushScheduled = false;
        }
        if (_closeComplete) return;
        var changed = false;
        foreach (var serial in serials)
        {
            // A late exit event must never close the toolbar of a newer session.
            var row = Devices.FirstOrDefault(d => d.Serial == serial);
            var running = _mirrorService?.IsRunning(serial) == true;
            if (row is not null && row.IsMirroring != running)
            {
                row.IsMirroring = running;
                changed = true;
            }
            if (running && row is not null) EnsureMirrorToolbar(row);
            else CloseMirrorToolbar(serial);
        }
        if (changed) UpdateDeviceSummary();
        if (logs.Length == 0) return;
        _mirrorLogs.Append(logs);
        if (MirrorLogList.IsVisible) MirrorLogList.ScrollIntoView(MirrorLogs[^1]);
    }

    private void AppendMirrorLog(string serial, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _mirrorLogs.Append([$"{DateTime.Now:HH:mm:ss}  [{serial}]  {message.Trim()}"]);
        if (MirrorLogList.IsVisible) MirrorLogList.ScrollIntoView(MirrorLogs[^1]);
    }

    private void ClearLogButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        lock (_pendingMirrorLogs) _pendingMirrorLogs.Clear();
        MirrorLogs.Clear();
    }

    private sealed class MirrorLogBuffer : ObservableCollection<string>
    {
        public void Append(string[] batch)
        {
            if (batch.Length == 1)
            {
                if (Count >= MirrorLogLimit) RemoveAt(0);
                Add(batch[0]);
                return;
            }

            // Emit a single WPF reset for a burst instead of hundreds of add/remove events.
            CheckReentrancy();
            if (batch.Length >= MirrorLogLimit) Items.Clear();
            while (Items.Count + batch.Length > MirrorLogLimit) Items.RemoveAt(0);
            foreach (var item in batch) Items.Add(item);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
