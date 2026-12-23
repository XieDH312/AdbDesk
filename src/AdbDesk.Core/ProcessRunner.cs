using System.Diagnostics;
using System.Text;

namespace AdbDesk.Core;

internal sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

internal static class ProcessRunner
{
    internal static readonly TimeSpan PipeDrainTimeout = TimeSpan.FromSeconds(2);

    public static async Task<ProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        Action<string>? standardOutput = null,
        Action<string>? standardError = null,
        CancellationToken cancellationToken = default,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        string? standardInput = null,
        bool killEntireProcessTree = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(Path.GetFullPath(executable)) ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException($"无法启动进程：{executable}");

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var stdoutTask = ReadLinesAsync(process.StandardOutput, stdout, standardOutput, linkedSource.Token);
        var stderrTask = ReadLinesAsync(process.StandardError, stderr, standardError, linkedSource.Token);
        var stdinTask = standardInput is null
            ? Task.CompletedTask
            : WriteInputAsync(process.StandardInput, standardInput, linkedSource.Token);
        var pipes = Task.WhenAll(stdoutTask, stderrTask, stdinTask);
        var exited = false;

        try
        {
            await process.WaitForExitAsync(linkedSource.Token).ConfigureAwait(false);
            exited = true;
            // A shared adb server can outlive the client and inherit its pipe handles.
            // Keep the original command deadline and also bound the final pipe drain.
            linkedSource.CancelAfter(PipeDrainTimeout);
            await pipes.WaitAsync(linkedSource.Token).ConfigureAwait(false);
            linkedSource.Token.ThrowIfCancellationRequested();
            return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
        }
        catch (Exception) when (linkedSource.IsCancellationRequested)
        {
            if (exited) CloseReaders(process, pipes);
            else
            {
                TryKill(process, killEntireProcessTree);
                await FinishAfterStopAsync(process, pipes).ConfigureAwait(false);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            if (exited && !timeoutSource.IsCancellationRequested)
                throw new TimeoutException($"进程退出后未能及时读完输出：{Path.GetFileName(executable)}");
            throw new TimeoutException($"进程在 {timeout.TotalSeconds:0.#} 秒内未完成：{Path.GetFileName(executable)}");
        }
        catch
        {
            TryKill(process, killEntireProcessTree);
            linkedSource.Cancel();
            await FinishAfterStopAsync(process, pipes).ConfigureAwait(false);
            throw;
        }
    }

    internal static void TryKill(Process process, bool entireProcessTree = true)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        catch (AggregateException) when (entireProcessTree)
        {
            // Some descendants may be inaccessible. Still try to stop the owned process.
            TryKill(process, entireProcessTree: false);
        }
    }

    internal static async Task WaitForShutdownAsync(Task shutdown)
    {
        try { await shutdown.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // Cleanup continues in the background with ownership of its resources.
            ObserveLateFailure(shutdown);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException
            or System.ComponentModel.Win32Exception or AggregateException)
        {
            Trace.TraceWarning("Process shutdown failed: {0}", ex.GetType().Name);
        }
    }

    private static async Task ReadLinesAsync(StreamReader reader, StringBuilder destination, Action<string>? callback,
        CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            destination.AppendLine(line);
            if (callback is null) continue;
            try { callback(line); }
            catch { }
        }
    }

    private static async Task WriteInputAsync(StreamWriter writer, string input, CancellationToken cancellationToken)
    {
        try
        {
            await writer.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writer.Close();
        }
    }

    private static async Task FinishAfterStopAsync(Process process, Task pipes)
    {
        try
        {
            var completed = Task.WhenAll(process.WaitForExitAsync(), pipes);
            ObserveLateFailure(completed);
            await completed.WaitAsync(PipeDrainTimeout).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException or IOException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            CloseReaders(process, pipes);
        }
    }

    internal static void CloseReaders(Process process, Task pipes)
    {
        ObserveLateFailure(pipes);
        process.StandardOutput.Close();
        process.StandardError.Close();
    }

    private static void ObserveLateFailure(Task pending) =>
        _ = pending.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
