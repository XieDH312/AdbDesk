using System.Diagnostics;
using System.Text;

namespace AdbDesk.Core;

public sealed record LogCaptureSession(string? Folder, string Scope, string Command);
public sealed record LogCaptureResult(LogCaptureSession Session, long BytesWritten, int FileCount, bool Stopped,
    string? SaveWarning = null);

public sealed class LogCaptureService(ToolPaths paths)
{
    public async Task<string[]> PackageNamesAsync(string serial, int userId, CancellationToken token)
    {
        if (userId is < 0 or > 21474) throw new ArgumentException("Android 用户编号无效。");
        var output = await QueryAsync(ConsoleCommand.Parse($"shell pm list packages --user {userId}", serial), token).ConfigureAwait(false);
        return output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("package:", StringComparison.Ordinal))
            .Select(line => line[8..].Trim()).Where(name => name.Length > 0).Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    public async Task<LogCaptureResult> CaptureAsync(LogCaptureOptions options, Action<LogCaptureLine> onLine,
        Action<LogCaptureSession> onStarted, CancellationToken token,
        Action<HttpLogExchange>? onExchange = null, Action<string>? onParseWarning = null,
        Action<string>? onFolderReady = null, Action<string>? onSaveFailed = null)
    {
        // A slow log directory may block even opening/closing a file. Keep all
        // writer ownership in the worker, including after the UI's drain deadline.
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => stopping.TrySetResult());
        using var abort = new CancellationTokenSource();
        var abortToken = abort.Token;
        var capture = Task.Run(() => CaptureCoreAsync(options, onLine, onStarted, stopping, token, abortToken,
            onExchange, onParseWarning, onFolderReady, onSaveFailed), token);
        if (await Task.WhenAny(capture, stopping.Task).ConfigureAwait(false) == capture)
            return await capture.ConfigureAwait(false);
        try { return await capture.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException) when (!capture.IsCompleted)
        {
            abort.Cancel();
            _ = capture.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw new IOException(options.SaveToDisk
                ? "停止后 5 秒内未能完成日志处理，文件尾部可能不完整。"
                : "停止后 5 秒内未能完成日志处理，预览尾部可能不完整。");
        }
    }

    private async Task<LogCaptureResult> CaptureCoreAsync(LogCaptureOptions options, Action<LogCaptureLine> onLine,
        Action<LogCaptureSession> onStarted, TaskCompletionSource stopping, CancellationToken token, CancellationToken abort,
        Action<HttpLogExchange>? onExchange, Action<string>? onParseWarning,
        Action<string>? onFolderReady, Action<string>? onSaveFailed)
    {
        options.Validate();
        token.ThrowIfCancellationRequested();
        int? uid = null;
        if (options.PackageName is { } package)
        {
            var help = await QueryAsync(ConsoleCommand.Parse("logcat --help", options.Serial), token).ConfigureAwait(false);
            if (!help.Contains("--uid", StringComparison.Ordinal))
                throw new NotSupportedException("设备 logcat 不支持 --uid 应用筛选；请切换为全部设备日志。没有开始采集。");
            var output = await QueryAsync(ConsoleCommand.Parse($"shell pm list packages -U --user {options.UserId} {package}", options.Serial), token).ConfigureAwait(false);
            uid = LogCaptureOptions.ParseUid(output, package, options.UserId);
        }
        token.ThrowIfCancellationRequested();
        var command = LogCaptureOptions.BuildCommand(options.Serial, options.CrashOnly, uid, options.HttpProfile is not null);
        var scope = uid is { } value ? $"{options.PackageName} · 用户 {options.UserId} · UID {value}" : "全部设备日志";
        var session = new LogCaptureSession(null, scope, command.Preview);
        var decoder = new LogCaptureLineDecoder();
        var errorTail = new StringBuilder();
        var start = new ProcessStartInfo(paths.Adb)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(paths.Adb))!
        };
        foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        void Preview(LogCaptureLine line)
        {
            if (!abort.IsCancellationRequested) onLine(line);
        }
        var http = options.HttpProfile is { } profile
            ? new HttpLogStream(profile, options.Serial, Preview,
                entry => { if (!abort.IsCancellationRequested) onExchange?.Invoke(entry); },
                warning => { if (!abort.IsCancellationRequested) onParseWarning?.Invoke(warning); })
            : null;
        token.ThrowIfCancellationRequested();
        if (!process.Start()) throw new IOException("无法启动日志采集进程。");
        using var registration = token.Register(() => KillClient(process));
        LogCaptureDiskSink? disk = null;
        Task pipes = Task.CompletedTask;
        try
        {
            process.StandardInput.Close();
            onStarted(session);
            if (options.SaveToDisk)
            {
                var metadata = $"开始时间：{DateTimeOffset.Now:O}\n设备：{options.Serial}\n范围：{scope}\n命令：{command.Preview}\n" +
                    $"接口规则：{options.HttpProfile?.Id ?? "无"}\n日志包含设备缓冲区已有记录及后续新记录，未清空设备日志。预览筛选不改变保存内容。\n" +
                    "UID 筛选可能包含共享 UID 的其他包，不包含独立 UID 的隔离进程或系统进程代报的信息。\n";
                disk = new LogCaptureDiskSink(options.ParentFolder!, metadata,
                    path => { if (!abort.IsCancellationRequested) onFolderReady?.Invoke(path); },
                    warning => { if (!abort.IsCancellationRequested) onSaveFailed?.Invoke(warning); });
            }
            // Neither preview nor stderr waits for disk IO. On Stop, drain both pipes
            // after killing this one logcat client, then close the recording queue.
            var stdout = PumpAsync(process.StandardOutput, text =>
            {
                disk?.TryWrite(text);
                if (http is null) decoder.Append(text, Preview);
                else http.Append(text);
            });
            var stderr = PumpAsync(process.StandardError, text =>
            {
                disk?.TryWrite(text, diagnostic: true);
                errorTail.Append(text);
                if (errorTail.Length > 3000) errorTail.Remove(0, errorTail.Length - 3000);
            });
            pipes = Task.WhenAll(stdout, stderr);
            try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { KillClient(process); }
            stopping.TrySetResult();
            await Task.WhenAll(process.WaitForExitAsync(abort), pipes).WaitAsync(abort).ConfigureAwait(false);
            if (http is null) decoder.Complete(Preview);
            else http.Complete();
            if (!token.IsCancellationRequested && process.ExitCode != 0)
                throw new IOException($"logcat 退出码 {process.ExitCode}：{errorTail.ToString().Trim()}");
        }
        finally
        {
            KillClient(process);
            stopping.TrySetResult();
            if (!pipes.IsCompleted)
            {
                process.StandardOutput.Close(); process.StandardError.Close();
                try { await pipes.ConfigureAwait(false); } catch (Exception) { }
            }
            if (disk is not null) await disk.CompleteAsync().ConfigureAwait(false);
        }
        return new(session with { Folder = disk?.Folder }, disk?.BytesWritten ?? 0, disk?.FileCount ?? 0,
            token.IsCancellationRequested, disk?.Warning);

        async Task PumpAsync(StreamReader reader, Action<string> consume)
        {
            try
            {
                var buffer = new char[4096];
                while (await reader.ReadAsync(buffer.AsMemory(), abort).ConfigureAwait(false) is var count && count > 0)
                {
                    abort.ThrowIfCancellationRequested();
                    consume(new string(buffer, 0, count));
                }
            }
            catch { KillClient(process); throw; }
        }
    }

    private async Task<string> QueryAsync(ConsoleCommand command, CancellationToken token)
    {
        var text = new StringBuilder();
        var overflow = false;
        var sync = new object();
        var code = await new ConsoleCommandRunner(paths).RunAsync(command, (chunk, _) =>
        {
            lock (sync)
            {
                if (text.Length + chunk.Length > 1024 * 1024) { overflow = true; return; }
                text.Append(chunk);
            }
        }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        if (overflow) throw new InvalidDataException("UID 查询输出过大，未开始采集。");
        if (code != 0) throw new IOException($"日志能力或 UID 查询失败（退出码 {code}）：{text.ToString()[..Math.Min(text.Length, 1500)]}");
        return text.ToString();
    }

    private static void KillClient(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
