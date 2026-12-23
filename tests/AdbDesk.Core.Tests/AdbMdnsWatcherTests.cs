using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AdbDesk.Core;

internal static class AdbMdnsWatcherTests
{
    public static async Task RunAsync()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var previous = Environment.GetEnvironmentVariable("ADB_SERVER_SOCKET");
        try
        {
            Environment.SetEnvironmentVariable("ADB_SERVER_SOCKET", $"tcp:{server.LocalEndpoint}");
            await VerifyAsync(server, supported: true);
            await VerifyAsync(server, supported: false);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ADB_SERVER_SOCKET", previous);
        }
    }

    private static async Task VerifyAsync(TcpListener server, bool supported)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var status = new ConcurrentQueue<string>();
        var changes = 0;
        var watch = new AdbMdnsWatcher().WatchAsync(() => Interlocked.Increment(ref changes), status.Enqueue, stop.Token);
        using var client = await server.AcceptTcpClientAsync(stop.Token);
        try
        {
            var stream = client.GetStream();
            var request = new byte[28];
            await stream.ReadExactlyAsync(request, stop.Token);
            if (!request.AsSpan().SequenceEqual("0018host:track-mdns-services"u8))
                throw new Exception("Watcher must subscribe to the ADB service without starting another server.");

            if (supported)
            {
                await stream.WriteAsync("OKAY0000"u8.ToArray(), stop.Token);
                await TestWait.UntilAsync(() => Volatile.Read(ref changes) == 1, TimeSpan.FromSeconds(2));
                // Split one frame and batch a port change and duplicate updates.
                await stream.WriteAsync("0006sec"u8.ToArray(), stop.Token);
                await stream.WriteAsync("ret0001A0001B0001B"u8.ToArray(), stop.Token);
                await TestWait.UntilAsync(() => Volatile.Read(ref changes) == 2, TimeSpan.FromSeconds(2));
                await stream.WriteAsync("0001B"u8.ToArray(), stop.Token);
                await Task.Delay(650, stop.Token);
                if (Volatile.Read(ref changes) != 2)
                    throw new Exception("Unchanged snapshots must not trigger a refresh.");
                await stream.WriteAsync("0000"u8.ToArray(), stop.Token);
                await TestWait.UntilAsync(() => Volatile.Read(ref changes) == 3, TimeSpan.FromSeconds(2));
                // Leave a partial snapshot pending while closing the subscription.
                await stream.WriteAsync("0005X"u8.ToArray(), stop.Token);
                await Task.Delay(650, stop.Token);
                if (Volatile.Read(ref changes) != 3 || status.IsEmpty)
                    throw new Exception("Expected one notification per burst, including the final empty snapshot.");
            }
            else
            {
                await stream.WriteAsync("FAIL0006secret"u8.ToArray(), stop.Token);
                await TestWait.UntilAsync(() => !status.IsEmpty, TimeSpan.FromSeconds(2));
                if (Volatile.Read(ref changes) != 0 || !status.Any(message => message.Contains("手动刷新")))
                    throw new Exception("An unsupported ADB server should only report the manual refresh fallback.");
            }
            if (status.Any(message => message.Contains("secret")))
                throw new Exception("Do not forward ADB payloads or error details to the UI.");
        }
        finally
        {
            stop.Cancel();
            await watch.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }
}
