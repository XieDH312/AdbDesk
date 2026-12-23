using System.Diagnostics;
using System.Net.Sockets;

namespace AdbDesk.Core;

public sealed class AdbMdnsWatcher
{
    private const int MaxFramesPerBatch = 64;

    public async Task WatchAsync(Action changed, Action<string> status, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentNullException.ThrowIfNull(status);
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var retrySeconds = 2;
        string? lastStatus = null;
        void Report(string text)
        {
            if (text == lastStatus || token.IsCancellationRequested) return;
            lastStatus = text;
            status(text);
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await SubscribeAsync(changed, Report, token).ConfigureAwait(false);
                }
                catch (NotSupportedException)
                {
                    Report("当前 ADB 不支持实时发现，可手动刷新。");
                    retrySeconds = 60;
                }
                catch (Exception ex) when (ex is SocketException or IOException or InvalidDataException or OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    Report("无线 ADB 监听中断，稍后自动重试，也可手动刷新。");
                    if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(30)) retrySeconds = 2;
                }
                await Task.Delay(TimeSpan.FromSeconds(retrySeconds), token).ConfigureAwait(false);
                retrySeconds = Math.Min(60, retrySeconds * 2);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task SubscribeAsync(Action changed, Action<string> status, CancellationToken token)
    {
        // Same smart socket request as "adb mdns track-services --proto-text".
        // Closing our socket cannot start, restart or kill the shared ADB server.
        var endpoint = AdbTransportProbe.ResolveEndpoint(Environment.GetEnvironmentVariable("ADB_SERVER_SOCKET"),
            Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_ADDRESS"), Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT"));
        using var client = new TcpClient();
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(endpoint.Host, endpoint.Port, handshake.Token).ConfigureAwait(false);
        await using var stream = client.GetStream();
        await stream.WriteAsync("0018host:track-mdns-services"u8.ToArray(), handshake.Token).ConfigureAwait(false);
        var response = new byte[4];
        await stream.ReadExactlyAsync(response, handshake.Token).ConfigureAwait(false);
        if (response.AsSpan().SequenceEqual("FAIL"u8)) throw new NotSupportedException();
        if (!response.AsSpan().SequenceEqual("OKAY"u8)) throw new InvalidDataException();
        var snapshot = await AdbTransportProbe.ReadFrameAsync(stream, handshake.Token).ConfigureAwait(false);
        handshake.CancelAfter(Timeout.InfiniteTimeSpan);
        status("正在监听无线 ADB 服务变化。");

        // Frames are complete snapshots. Only signal a fresh discovery; never connect
        // using these opaque bytes. An empty frame means the last service disappeared.
        byte[]? previous = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (previous is null || !snapshot.AsSpan().SequenceEqual(previous))
            {
                previous = snapshot;
                changed();
                await Task.Delay(500, token).ConfigureAwait(false);
            }

            snapshot = await AdbTransportProbe.ReadFrameAsync(stream, token).ConfigureAwait(false);
            // Drop superseded snapshots in a burst without starving notifications.
            for (var count = 1; count < MaxFramesPerBatch && stream.DataAvailable; count++)
                snapshot = await AdbTransportProbe.ReadFrameAsync(stream, token).ConfigureAwait(false);
        }
    }
}
