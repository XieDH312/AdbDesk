using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AdbDesk.Core;

internal static class LanMdnsDiscoveryTests
{
    private static readonly LocalNetworkAddress Hotspot = new("Hotspot", "192.168.137.1", "255.255.255.0", "", "电脑热点", true);

    internal static async Task InterfaceSelectionAsync()
    {
        var candidates = new List<LocalNetworkAddress>
        {
            Hotspot,
            Hotspot with { Name = "Duplicate hotspot" },
            Hotspot with { Name = "VPN", Address = "10.0.0.1", IsLan = false },
            Hotspot with { Name = "WSL", Address = "172.20.0.1", IsLan = false }
        };
        foreach (var address in new[] { "127.0.0.1", "0.0.0.0", "0.1.2.3", "169.254.3.4", "224.0.0.251", "255.255.255.255", "192.168.137.255", "::1", "bad" })
            candidates.Add(Hotspot with { Address = address });
        candidates.Add(Hotspot with { Address = "192.168.99.1", Mask = "255.0.255.0" });
        candidates.Add(Hotspot with { Address = "192.168.98.1", Mask = "0.0.0.0" });
        candidates.AddRange(Enumerable.Range(2, 12).Select(index => Hotspot with { Name = $"LAN {index}", Address = $"192.168.{index}.1" }));

        var selected = LanMdnsDiscovery.SelectAddresses(candidates);
        Equal(8, selected.Count, "the fresh address list has an eight-interface ceiling");
        Equal(Hotspot, selected[0], "a computer hotspot without a gateway remains eligible");
        Equal(8, selected.Select(address => address.Address).Distinct().Count(), "duplicate local IPv4 addresses use only one socket");
        Equal(false, selected.Any(address => address.Name is "VPN" or "WSL"), "non-LAN adapters never receive a query");
        Equal(false, selected.Any(address => address.Address is "192.168.137.255" or "192.168.99.1" or "192.168.98.1"), "broadcast and unusable masks cannot enter a query");

        var queried = new ConcurrentBag<LocalNetworkAddress>();
        var result = await LanMdnsDiscovery.DiscoverAsync(candidates, (address, _, _) =>
        {
            queried.Add(address);
            return Task.CompletedTask;
        }, CancellationToken.None);
        Equal(8, queried.Count, "the injected transport receives only selected interfaces");
        Equal(true, queried.Contains(Hotspot), "gateway absence does not suppress the hotspot query");
        Equal(true, result.Warning.Length > 0, "limiting the interface list is visible");

        var noLan = await LanMdnsDiscovery.DiscoverAsync([Hotspot with { IsLan = false }], (_, _, _) =>
            throw new Exception("No socket should start without a LAN address"), CancellationToken.None);
        Equal(0, noLan.Services.Count, "a machine without an eligible LAN returns no services");
    }

    internal static async Task ResultsAsync()
    {
        var ethernet = Hotspot with { Name = "Ethernet", Address = "192.168.1.2" };
        var partial = await LanMdnsDiscovery.DiscoverAsync([ethernet, Hotspot], (address, receive, _) =>
        {
            if (address == ethernet) throw new SocketException((int)SocketError.AddressNotAvailable);
            receive(Response("Phone on hotspot", "192.168.137.86", 32931), "192.168.137.86");
            return Task.CompletedTask;
        }, CancellationToken.None);
        Equal(new MdnsService("Phone on hotspot", MdnsServices.ConnectType, "192.168.137.86:32931"), partial.Services.Single(),
            "one disappearing adapter cannot discard the successful hotspot response");
        Equal(true, partial.Warning.Length > 0, "a partial socket failure is visible");

        var afterPartialFailure = await LanMdnsDiscovery.DiscoverAsync([Hotspot], (_, receive, _) =>
        {
            receive(Response("Early response", "192.168.137.86", 32932), "192.168.137.86");
            throw new SocketException((int)SocketError.NetworkDown);
        }, CancellationToken.None);
        Equal("Early response", afterPartialFailure.Services.Single().Name, "responses received before a socket failure remain usable");

        var perInterface = await LanMdnsDiscovery.DiscoverAsync([Hotspot], (_, receive, _) =>
        {
            for (var index = 0; index < 70; index++)
                receive(Response($"Phone {index}", "192.168.137.86", 33000 + index), "192.168.137.86");
            return Task.CompletedTask;
        }, CancellationToken.None);
        Equal(64, perInterface.Services.Count, "one socket contributes at most sixty-four datagrams");
        Equal(true, perInterface.Warning.Length > 0, "the per-interface packet ceiling is visible");

        var interfaces = Enumerable.Range(1, 8).Select(index => Hotspot with { Address = $"192.168.137.{index}" }).ToArray();
        var total = await LanMdnsDiscovery.DiscoverAsync(interfaces, (address, receive, _) =>
        {
            for (var index = 0; index < 70; index++)
                receive(Response($"{address.Address} Phone {index}", "192.168.137.86", 34000 + index), "192.168.137.86");
            return Task.CompletedTask;
        }, CancellationToken.None);
        Equal(256, total.Services.Count, "the complete round contributes at most two hundred fifty-six datagrams");
        Equal(true, total.Warning.Length > 0, "the shared packet ceiling is visible");

        var oversize = Response("Oversized phone", "192.168.137.86", 35000);
        Array.Resize(ref oversize, 16 * 1024 + 1);
        var bounded = await LanMdnsDiscovery.DiscoverAsync([Hotspot], (_, receive, _) =>
        {
            receive(oversize, "192.168.137.86");
            receive(Response("Valid after oversized", "192.168.137.86", 35001), "192.168.137.86");
            return Task.CompletedTask;
        }, CancellationToken.None);
        Equal("Valid after oversized", bounded.Services.Single().Name, "an oversized datagram is dropped without losing a later valid response");
        Equal(true, bounded.Warning.Length > 0, "an oversized datagram is reported as limited discovery");

        var wrongSource = await LanMdnsDiscovery.DiscoverAsync([Hotspot], (_, receive, _) =>
        {
            receive(Response("Outside LAN", "192.168.137.86", 35002), "192.168.1.86");
            return Task.CompletedTask;
        }, CancellationToken.None);
        Equal(0, wrongSource.Services.Count, "a responder outside the queried subnet cannot create a service");
    }

    internal static async Task FollowUpsAsync()
    {
        const string phone = "192.168.137.42";
        byte[] Part(int type) => Response("Test phone on hotspot", phone, 41001, type);
        var queries = new List<byte[]>();
        LanMdnsDiscovery.ReceivePacket? lateReceive = null;
        var result = await LanMdnsDiscovery.DiscoverAsync([Hotspot], (_, receive, _) =>
        {
            lateReceive = receive;
            queries.AddRange(receive(Part(12), phone));
            // Simulate a phone that only answers questions for the exact records requested.
            if (queries.Count == 1 && queries[0][^3] == 33)
                queries.AddRange(receive(Part(33), phone));
            if (queries.Count == 2 && queries[1][^3] == 1)
                queries.AddRange(receive(Part(1), phone));
            return Task.CompletedTask;
        }, CancellationToken.None);
        Equal("", result.Warning, "split replies use the original round without a transport failure");
        Equal(2, queries.Count, "only the missing SRV and A questions are emitted");
        Equal("192.168.137.42:41001", result.Services.Single().Endpoint, "the split responses recover the hotspot endpoint");
        Equal(0, lateReceive!(Response("Late phone", phone, 40000, 12), phone).Count, "closed rounds cannot issue more questions");
    }

    internal static async Task CancellationAsync()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var raw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LanMdnsDiscovery.ReceivePacket? lateReceive = null;
        var discovery = LanMdnsDiscovery.DiscoverAsync([Hotspot], (_, receive, _) =>
        {
            lateReceive = receive;
            receive(Response("Within budget", "192.168.137.86", 36000), "192.168.137.86");
            started.TrySetResult();
            return raw.Task;
        }, CancellationToken.None, TimeSpan.FromMilliseconds(100));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var snapshot = await discovery.WaitAsync(TimeSpan.FromSeconds(1));
        Equal("Within budget", snapshot.Services.Single().Name, "the round deadline preserves responses from an uncooperative query");
        lateReceive!(Response("Too late", "192.168.137.86", 36001), "192.168.137.86");
        Equal(1, snapshot.Services.Count, "a late callback cannot change a published snapshot");
        raw.SetException(new SocketException((int)SocketError.NetworkDown));
        await Task.Yield();

        // Even a query that starts background callbacks and returns early cannot keep its collector alive.
        LanMdnsDiscovery.ReceivePacket? returnedReceive = null;
        var returned = await LanMdnsDiscovery.DiscoverAsync([Hotspot], (_, receive, _) =>
        {
            returnedReceive = receive;
            return Task.CompletedTask;
        }, CancellationToken.None);
        returnedReceive!(Response("Returned too late", "192.168.137.86", 36002), "192.168.137.86");
        Equal(0, returned.Services.Count, "returning a query closes its callback window");

        using var caller = new CancellationTokenSource();
        var cancellationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationRaw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LanMdnsDiscovery.ReceivePacket? canceledReceive = null;
        var canceled = LanMdnsDiscovery.DiscoverAsync([Hotspot], (_, receive, _) =>
        {
            canceledReceive = receive;
            cancellationStarted.TrySetResult();
            return cancellationRaw.Task;
        }, caller.Token);
        await cancellationStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        caller.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => canceled.WaitAsync(TimeSpan.FromSeconds(1)));
        canceledReceive!(Response("After caller cancel", "192.168.137.86", 36003), "192.168.137.86");
        cancellationRaw.SetResult();
        await Task.Yield();

        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => LanMdnsDiscovery.DiscoverAsync([Hotspot], (_, _, _) =>
            throw new Exception("A canceled caller must never start a socket"), alreadyCanceled.Token));
    }

    private static byte[] Response(string instance, string ip, int port, int? onlyType = null)
    {
        using var packet = new MemoryStream();
        Write16(packet, 0);
        Write16(packet, 0x8400);
        Write16(packet, 0);
        Write16(packet, onlyType is null ? 3 : 1);
        Write16(packet, 0);
        Write16(packet, 0);
        string[] type = ["_adb-tls-connect", "_tcp", "local"];
        string[] service = [instance, .. type];
        string[] host = ["Android", "local"];
        if (onlyType is null or 12) Record(packet, type, 12, Name(service));
        using var srv = new MemoryStream();
        Write16(srv, 0);
        Write16(srv, 0);
        Write16(srv, port);
        srv.Write(Name(host));
        if (onlyType is null or 33) Record(packet, service, 33, srv.ToArray());
        if (onlyType is null or 1) Record(packet, host, 1, IPAddress.Parse(ip).GetAddressBytes());
        return packet.ToArray();
    }

    private static void Record(Stream packet, string[] owner, int type, byte[] data)
    {
        packet.Write(Name(owner));
        Write16(packet, type);
        Write16(packet, 1);
        Write16(packet, 0);
        Write16(packet, 120);
        Write16(packet, data.Length);
        packet.Write(data);
    }

    private static byte[] Name(string[] labels)
    {
        using var result = new MemoryStream();
        foreach (var label in labels)
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            result.WriteByte(checked((byte)bytes.Length));
            result.Write(bytes);
        }
        result.WriteByte(0);
        return result.ToArray();
    }

    private static void Write16(Stream target, int value)
    {
        target.WriteByte((byte)(value >> 8));
        target.WriteByte((byte)value);
    }

    private static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{message}: {expected} != {actual}");
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }
}
