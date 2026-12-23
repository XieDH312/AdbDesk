using AdbDesk.Core;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Threading;

namespace AdbDesk.App;

// Never log exception messages, command lines or device data. The diagnostic
// directory is local only. Failure to write diagnostics must not stop the app.
internal sealed class LocalDiagnostics : IDisposable
{
    internal static string DirectoryPath => Path.Combine(UpdatePreferences.DataDirectory, "Diagnostics");
    private const long MaximumBytes = 1024 * 1024;
    private const int StallThresholdMs = 2000;
    private readonly string _path;
    private readonly Dispatcher _dispatcher;
    private readonly System.Threading.Timer _timer;
    private readonly Queue<string> _pending = new();
    private readonly object _fileLock = new();
    private readonly string _version = UpdatePreferences.CurrentVersion;
    private long _postedAt, _previousTick;
    private int _busy;
    private bool _stalled;
    private volatile bool _disposed;

    public LocalDiagnostics(string directory, Dispatcher dispatcher)
    {
        _path = Path.Combine(directory, "stability.log");
        _dispatcher = dispatcher;
        _previousTick = Environment.TickCount64;
        Enqueue("start");
        _timer = new System.Threading.Timer(Tick, null, 0, 500);
    }

    internal void RecordRefresh(long milliseconds, int? count) =>
        Enqueue($"device-list ms={milliseconds} count={count?.ToString() ?? "failed"}");

    internal void RecordDetailTimeout(DeviceProbeStep step, long milliseconds) =>
        Enqueue($"device-details timeout step={step} ms={milliseconds}");

    public void RecordException(string stage, Exception error) => Enqueue(Describe(stage, error));

    internal void RecordFatal(Exception error)
    {
        // A process terminating with an unhandled exception may never run another timer tick.
        Write(Line(Describe("unhandled", error)));
    }

    private static string Describe(string stage, Exception error)
    {
        var text = new StringBuilder(stage);
        try
        {
            for (var depth = 0; depth < 4 && error != null; depth++, error = error.InnerException!)
            {
                text.Append(' ').Append(error.GetType().FullName);
                foreach (var frame in new StackTrace(error, false).GetFrames().Take(24))
                {
                    if (frame.GetMethod() is { } method)
                        text.Append(" <- ").Append(method.DeclaringType?.FullName).Append('.').Append(method.Name);
                }
            }
        }
        catch (Exception) { /* Stack metadata might be unavailable during shutdown. */ }
        return text.Length <= 8192 ? text.ToString() : text.ToString(0, 8192);
    }

    private string Line(string message) => $"{DateTimeOffset.Now:O} v{_version} {message}{Environment.NewLine}";

    private void Enqueue(string message)
    {
        lock (_pending)
        {
            if (_disposed) return;
            if (_pending.Count >= 100) _pending.Dequeue();
            _pending.Enqueue(Line(message));
        }
    }

    private void Tick(object? state)
    {
        if (_disposed || Interlocked.Exchange(ref _busy, 1) != 0) return;
        try
        {
            if (_dispatcher.HasShutdownStarted || _disposed) return;
            var now = Environment.TickCount64;
            var pending = Interlocked.Read(ref _postedAt);
            // Large gaps in both timers can be caused by Windows sleep.
            if (now - _previousTick > 5000 && pending != 0)
            {
                Interlocked.CompareExchange(ref _postedAt, now, pending);
                _stalled = false;
            }
            else if (pending == 0)
            {
                _stalled = false;
                Interlocked.Exchange(ref _postedAt, now);
                _dispatcher.InvokeAsync(Heartbeat, DispatcherPriority.Input);
            }
            else if (!_stalled && now - pending >= StallThresholdMs)
            {
                _stalled = true;
                Enqueue($"ui-stall at-least-ms={now - pending}");
            }
            _previousTick = now;
            Flush();
        }
        catch (Exception) { /* Diagnostics are best effort, including during dispatcher shutdown. */ }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private void Heartbeat()
    {
        var elapsed = Environment.TickCount64 - Interlocked.Exchange(ref _postedAt, 0);
        if (elapsed >= StallThresholdMs) Enqueue($"ui-stall recovered-ms={elapsed}");
    }

    private void Flush()
    {
        string batch;
        lock (_pending)
        {
            if (_pending.Count == 0) return;
            batch = string.Concat(_pending);
            _pending.Clear();
        }
        Write(batch);
    }

    private void Write(string text)
    {
        try
        {
            lock (_fileLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var file = new FileInfo(_path);
                if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(text) > MaximumBytes)
                    File.Move(_path, Path.ChangeExtension(_path, "previous.log"), true);
                File.AppendAllText(_path, text);
            }
        }
        catch (Exception) { /* Read-only profile, locked log or unavailable disk. */ }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        Flush();
    }
}
