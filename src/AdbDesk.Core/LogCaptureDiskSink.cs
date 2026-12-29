using System.Text;

namespace AdbDesk.Core;

/// <summary>Optional log persistence. Only the dedicated worker ever touches the filesystem.</summary>
internal sealed class LogCaptureDiskSink
{
    private const int MaxCharacters = 2 * 1024 * 1024; // 4 MiB of UTF-16, plus queue overhead.
    private const int MaxChunks = 4096;
    private readonly object _gate = new();
    private readonly Queue<(string Text, bool Diagnostic)> _pending = new();
    private readonly Action<string> _onFailure;
    private readonly Task _worker;
    private Task _notification = Task.CompletedTask;
    private int _characters;
    private bool _closed;
    private volatile string? _folder, _warning;

    internal string? Folder => _folder;
    internal string? Warning => _warning;
    internal long BytesWritten { get; private set; }
    internal int FileCount { get; private set; }

    internal LogCaptureDiskSink(string parentFolder, string sessionText, Action<string> onReady, Action<string> onFailure)
    {
        _onFailure = onFailure;
        _worker = Task.Factory.StartNew(() => Run(parentFolder, sessionText, onReady),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal void TryWrite(string text, bool diagnostic = false)
    {
        if (text.Length == 0) return;
        lock (_gate)
        {
            if (_closed) return;
            if (_pending.Count >= MaxChunks || text.Length > MaxCharacters - _characters)
            {
                // Seal both streams at the first gap. The worker can still drain the accepted prefix.
                FailLocked("磁盘写入跟不上日志速度，已停止保存。文件仅包含前段日志，实时查看不受影响。");
                return;
            }
            _pending.Enqueue((text, diagnostic));
            _characters += text.Length;
            Monitor.Pulse(_gate);
        }
    }

    private bool Take(out (string Text, bool Diagnostic) chunk)
    {
        lock (_gate)
        {
            while (!_closed && _pending.Count == 0) Monitor.Wait(_gate);
            if (!_pending.TryDequeue(out chunk)) return false;
            _characters -= chunk.Text.Length;
            return true;
        }
    }

    internal async Task CompleteAsync()
    {
        lock (_gate)
        {
            _closed = true;
            Monitor.Pulse(_gate);
        }
        await _worker.ConfigureAwait(false);
        await _notification.ConfigureAwait(false);
    }

    private void Run(string parentFolder, string sessionText, Action<string> onReady)
    {
        LogCaptureFileWriter? output = null;
        try
        {
            var folder = Path.Combine(Path.GetFullPath(parentFolder), $"capture-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "session.txt"), sessionText, new UTF8Encoding(false));
            using var logs = output = new LogCaptureFileWriter(folder);
            using var errors = new LogCaptureFileWriter(Path.Combine(folder, "adb-diagnostics"));
            _folder = folder;
            Notify(onReady, folder);
            while (Take(out var chunk))
                (chunk.Diagnostic ? errors : logs).Write(chunk.Text);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _pending.Clear();
                _characters = 0;
                FailLocked($"日志文件保存失败，已停止保存。实时查看不受影响。原因：{ex.Message}");
            }
        }
        finally
        {
            // Dispose flushes any unmatched UTF-16 surrogate before collecting the final counters.
            if (_folder is not null && output is not null)
            {
                BytesWritten = output.BytesWritten;
                FileCount = output.FileCount;
            }
        }
    }

    private void FailLocked(string message)
    {
        if (_warning is not null) return;
        _closed = true;
        _warning = message;
        Monitor.Pulse(_gate);
        // Overflow can happen on a pipe reader while the worker is blocked in Windows I/O.
        _notification = Task.Run(() => Notify(_onFailure, message));
    }

    private static void Notify(Action<string> callback, string value)
    {
        try { callback(value); }
        catch (Exception) { /* A closed window must not interrupt capture or prevent the final flush. */ }
    }
}
