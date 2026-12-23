using System.Net;
using System.Net.Sockets;

namespace AdbDesk.Core;

internal sealed record LanMdnsDiscoveryResult(IReadOnlyList<MdnsService> Services, string Warning);

/// <summary>One bounded, fresh mDNS round over the current physical LAN and computer-hotspot addresses.</summary>
internal static class LanMdnsDiscovery
{
    private const int MaximumInterfaces = 8;
    private const int MaximumPacketsPerInterface = 64;
    private const int MaximumPackets = 256;
    private const int MaximumPacketBytes = 16 * 1024;
    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(800);
    private static readonly IPEndPoint MulticastEndpoint = new(IPAddress.Parse("224.0.0.251"), 5353);

    // A partial answer can produce follow-up questions for this interface's existing mDNS socket.
    internal delegate IReadOnlyList<byte[]> ReceivePacket(byte[] packet, string responder);

    internal static async Task<LanMdnsDiscoveryResult> DiscoverAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IReadOnlyList<LocalNetworkAddress> addresses;
        try
        {
            // Do not use the UI's preferred address: a newly created hotspot may have no gateway.
            addresses = LocalNetwork.ReadAddresses();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return new([], "局域网 mDNS 网卡读取失败，已保留其他来源的发现结果。");
        }
        return await DiscoverAsync(addresses, QueryInterfaceAsync, token).ConfigureAwait(false);
    }

    internal static IReadOnlyList<LocalNetworkAddress> SelectAddresses(IReadOnlyList<LocalNetworkAddress> addresses) =>
        EligibleAddresses(addresses).Take(MaximumInterfaces).ToArray();

    internal static async Task<LanMdnsDiscoveryResult> DiscoverAsync(
        IReadOnlyList<LocalNetworkAddress> addresses,
        Func<LocalNetworkAddress, ReceivePacket, CancellationToken, Task> query,
        CancellationToken token,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentNullException.ThrowIfNull(query);
        token.ThrowIfCancellationRequested();
        var duration = timeout ?? DiscoveryTimeout;
        if (duration <= TimeSpan.Zero || duration > DiscoveryTimeout) throw new ArgumentOutOfRangeException(nameof(timeout));
        var candidates = EligibleAddresses(addresses).Take(MaximumInterfaces + 1).ToArray();
        var selected = candidates.Take(MaximumInterfaces).ToArray();
        if (selected.Length == 0) return new([], "未找到可用于局域网 mDNS 发现的网卡。");

        var sync = new object();
        var collector = new MdnsPacketCollector();
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        if (candidates.Length > MaximumInterfaces) warnings.Add("局域网 mDNS 已达到 8 个网卡地址上限，已保留部分发现结果。");
        var packetCount = 0;
        var closed = false;
        var allPacketsReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(duration);
        var budgetToken = budget.Token;

        IReadOnlyList<byte[]> Receive(InterfaceRound state, byte[] packet, string responder)
        {
            lock (sync)
            {
                // The callback never touches a CTS or a semaphore. Late raw queries may outlive their bounded wrappers.
                if (closed || !state.Active || budgetToken.IsCancellationRequested ||
                    state.PacketCount >= MaximumPacketsPerInterface || packetCount >= MaximumPackets) return [];
                state.PacketCount++;
                packetCount++;
                IReadOnlyList<byte[]> followUps = [];
                if (packet is { Length: > MaximumPacketBytes })
                    warnings.Add("局域网 mDNS 忽略了超过 16 KiB 的数据包，已保留部分发现结果。");
                else if (packet is { Length: > 0 })
                    followUps = collector.AddPacket(packet, state.Network, responder, DateTimeOffset.UtcNow);

                if (state.PacketCount == MaximumPacketsPerInterface)
                {
                    warnings.Add("局域网 mDNS 已达到单网卡 64 个数据包上限，已保留部分发现结果。");
                    state.PacketsReceived.TrySetResult();
                }
                if (packetCount == MaximumPackets)
                {
                    warnings.Add("局域网 mDNS 已达到本轮 256 个数据包上限，已保留部分发现结果。");
                    allPacketsReceived.TrySetResult();
                }
                return state.PacketCount < MaximumPacketsPerInterface && packetCount < MaximumPackets ? followUps : [];
            }
        }

        async Task RunInterfaceAsync(LocalNetworkAddress network)
        {
            var state = new InterfaceRound(network);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(budgetToken);
            var interfaceToken = lifetime.Token;
            try
            {
                // Dispatching the supplied delegate also bounds a transport which blocks before returning its Task.
                var raw = Task.Run(() =>
                {
                    interfaceToken.ThrowIfCancellationRequested();
                    return query(network, (packet, responder) => Receive(state, packet, responder), interfaceToken);
                }, CancellationToken.None);
                ObserveFault(raw);
                var completed = await Task.WhenAny(raw, state.PacketsReceived.Task, allPacketsReceived.Task)
                    .WaitAsync(budgetToken).ConfigureAwait(false);
                if (completed == raw) await raw.ConfigureAwait(false);
            }
            catch (Exception) when (!token.IsCancellationRequested && budgetToken.IsCancellationRequested)
            {
                // Reaching this round's collection deadline is normal; retain everything already received.
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                lock (sync) warnings.Add("部分网卡的局域网 mDNS 查询失败，已保留其他网卡的发现结果。");
            }
            finally
            {
                lock (sync) state.Active = false;
                // Only this bounded wrapper cancels and disposes its source. Raw callbacks only see the frozen state above.
                try { lifetime.Cancel(); }
                catch (AggregateException) { /* A supplied transport's cancellation callback cannot discard discovered records. */ }
            }
        }

        try
        {
            await Task.WhenAll(selected.Select(RunInterfaceAsync)).ConfigureAwait(false);
        }
        finally
        {
            lock (sync) closed = true;
        }
        token.ThrowIfCancellationRequested();
        lock (sync)
        {
            var services = Array.AsReadOnly(collector.Build(DateTimeOffset.UtcNow).ToArray());
            if (collector.IsLimited) warnings.Add("局域网 mDNS 记录达到解析上限，已保留部分发现结果。");
            token.ThrowIfCancellationRequested();
            return new(services, string.Join(" ", warnings.Order(StringComparer.Ordinal)));
        }
    }

    private static IEnumerable<LocalNetworkAddress> EligibleAddresses(IReadOnlyList<LocalNetworkAddress> addresses)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var address in addresses)
        {
            if (!address.IsLan || !IPAddress.TryParse(address.Address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                !IPAddress.TryParse(address.Mask, out var mask) || mask.AddressFamily != AddressFamily.InterNetwork) continue;
            var bytes = ip.GetAddressBytes();
            if (bytes[0] is 0 or 127 or >= 224 || (bytes[0] == 169 && bytes[1] == 254)) continue;
            var maskValue = ToUInt32(mask.GetAddressBytes());
            var hostMask = ~maskValue;
            if (maskValue == 0 || (hostMask & (hostMask + 1)) != 0) continue;
            // /31 point-to-point links have two host addresses, and /32 is a single host.
            if (hostMask > 1 && (ToUInt32(bytes) & hostMask) == hostMask) continue;
            var normalized = ip.ToString();
            if (seen.Add(normalized)) yield return address with { Address = normalized, Mask = mask.ToString() };
        }
    }

    private static uint ToUInt32(byte[] address) =>
        ((uint)address[0] << 24) | ((uint)address[1] << 16) | ((uint)address[2] << 8) | address[3];

    private static async Task QueryInterfaceAsync(LocalNetworkAddress network, ReceivePacket receive, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var localAddress = IPAddress.Parse(network.Address);
        using var client = new UdpClient(new IPEndPoint(localAddress, 0));
        client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, localAddress.GetAddressBytes());
        client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var socketToken = lifetime.Token;
        // Socket disposal is tied to cancellation, even when the enclosing bounded wrapper has stopped awaiting this query.
        using var registration = socketToken.Register(static state => ((UdpClient)state!).Dispose(), client);
        var packets = new[] { MdnsServices.PairingType, MdnsServices.ConnectType, MdnsServices.LegacyType }
            .Select(type => MdnsPacketCollector.CreateQuery(type, (ushort)Random.Shared.Next(ushort.MaxValue + 1))).ToArray();
        Task? receiving = null;
        Task? retrying = null;
        try
        {
            await SendRoundAsync(client, packets, socketToken).ConfigureAwait(false);
            receiving = ReceivePacketsAsync(client, receive, socketToken);
            retrying = RetryAsync(client, packets, socketToken);
            ObserveFault(receiving);
            ObserveFault(retrying);
            var completed = await Task.WhenAny(receiving, retrying).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
            if (completed == retrying) await receiving.ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
        }
    }

    private static async Task SendRoundAsync(UdpClient client, IReadOnlyList<byte[]> packets, CancellationToken token)
    {
        foreach (var packet in packets)
            await client.SendAsync(packet.AsMemory(), MulticastEndpoint, token).ConfigureAwait(false);
    }

    private static async Task RetryAsync(UdpClient client, byte[][] packets, CancellationToken token)
    {
        await Task.Delay(RetryDelay, token).ConfigureAwait(false);
        await SendRoundAsync(client, packets, token).ConfigureAwait(false);
    }

    private static async Task ReceivePacketsAsync(UdpClient client, ReceivePacket receive, CancellationToken token)
    {
        for (var index = 0; index < MaximumPacketsPerInterface; index++)
        {
            var response = await client.ReceiveAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // Ignored source ports still consume the datagram budget, but their payload never reaches the DNS collector.
            var followUps = receive(response.RemoteEndPoint.Port == 5353 ? response.Buffer : [], response.RemoteEndPoint.Address.ToString());
            if (followUps.Count > 0)
                await SendRoundAsync(client, followUps, token).ConfigureAwait(false);
        }
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private sealed class InterfaceRound(LocalNetworkAddress network)
    {
        internal LocalNetworkAddress Network { get; } = network;
        internal bool Active { get; set; } = true;
        internal int PacketCount { get; set; }
        internal TaskCompletionSource PacketsReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
