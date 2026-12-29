using System.Text;
using AdbDesk.Core;

internal static class LogCaptureDiskTests
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("adbdesk-log-sink-");
        try
        {
            await DrainAsync(root.FullName);
            await UnwritableAsync(root.FullName);
            await SlowDiskAsync(root.FullName);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task DrainAsync(string parent)
    {
        const string session = "测试会话\n";
        string? ready = null;
        var sink = new LogCaptureDiskSink(parent, session, folder =>
        {
            if (File.Exists(Path.Combine(folder, "session.txt")) &&
                File.Exists(Path.Combine(folder, "logcat-000001.txt")) &&
                File.Exists(Path.Combine(folder, "adb-diagnostics", "logcat-000001.txt"))) ready = folder;
        }, _ => { });
        sink.TryWrite("日志\ud83d");
        sink.TryWrite("first", diagnostic: true);
        sink.TryWrite("\ude00\r\n");
        sink.TryWrite(" second", diagnostic: true);
        await Task.WhenAll(sink.CompleteAsync(), sink.CompleteAsync()).WaitAsync(TimeSpan.FromSeconds(10));
        sink.TryWrite("after stop");
        var folder = sink.Folder ?? throw new Exception("Capture did not produce a directory.");
        Check(ready == folder && sink.Warning is null, "Reported ready before the files existed");
        Check(File.ReadAllText(Path.Combine(folder, "session.txt")) == session, "Lost session header");
        const string expected = "日志😀\r\n";
        Check(File.ReadAllText(Path.Combine(folder, "logcat-000001.txt")) == expected, "Incomplete Unicode stream after stop");
        Check(File.ReadAllText(Path.Combine(folder, "adb-diagnostics", "logcat-000001.txt")) == "first second",
            "Diagnostic stream lost ordering");
        Check(sink.FileCount == 1 && sink.BytesWritten == Encoding.UTF8.GetByteCount(expected), "Incorrect saved log statistics");
    }

    private static async Task UnwritableAsync(string parent)
    {
        var file = Path.Combine(parent, "not-a-directory");
        await File.WriteAllTextAsync(file, "keep");
        int warnings = 0, ready = 0;
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new LogCaptureDiskSink(file, "session", _ => Interlocked.Increment(ref ready), message =>
        {
            Interlocked.Increment(ref warnings);
            failed.TrySetResult(message);
        });
        sink.TryWrite("before failure");
        var warning = await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        sink.TryWrite("after failure");
        await sink.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(sink.Folder is null && ready == 0 && sink.FileCount == 0 && sink.BytesWritten == 0, "Unwritable path reported saved files");
        Check(warnings == 1 && !string.IsNullOrEmpty(warning) && warning == sink.Warning, "Missing or duplicate disk failure");
        Check(File.ReadAllText(file) == "keep", "Non-directory destination was changed");
    }

    private static async Task SlowDiskAsync(string parent)
    {
        // Stall the actual worker before the first dequeue. No sleeps or disk throughput assumptions.
        using var release = new ManualResetEventSlim(false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int warnings = 0;
        var sink = new LogCaptureDiskSink(parent, "session", _ =>
        {
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30));
        }, _ => { Interlocked.Increment(ref warnings); failed.TrySetResult(); });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var chunk = new string('x', 4096);
            sink.TryWrite("start");
            for (var i = 0; i < 1024; i++) sink.TryWrite(chunk);
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            sink.TryWrite("after gap");
            Check(!sink.CompleteAsync().IsCompleted, "Stop did not wait for pending writes");
        }
        finally
        {
            release.Set();
            await sink.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        var raw = File.ReadAllText(Path.Combine(sink.Folder!, "logcat-000001.txt"));
        Check(warnings == 1 && sink.Warning is not null, "Slow-disk warning was lost or repeated");
        Check(raw.StartsWith("start", StringComparison.Ordinal) && raw.Length > 5 && raw.Length < 4096 * 1024 &&
              (raw.Length - 5) % 4096 == 0 && !raw.AsSpan(5).ContainsAnyExcept('x'), "Overflow must preserve only a contiguous prefix");
    }

    private static void Check(bool success, string message) { if (!success) throw new Exception(message); }
}
