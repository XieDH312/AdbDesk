using AdbDesk.Core;

internal static class LanDiscoveryIntegrationTests
{
    internal static async Task MergeAsync()
    {
        using var directory = new TempDirectory();
        var phone = new MdnsService("hotspot-phone", MdnsServices.ConnectType, "192.168.137.86:32931");
        var wifi = new MdnsService("wifi-phone", MdnsServices.ConnectType, "192.168.110.25:35000");
        var connected = new DeviceInfo(phone.Endpoint, "Xiaomi", "device")
            { Transport = DeviceTransport.Network, DeviceName = "Hotspot phone" };
        var service = new WirelessDiscoveryService(
            _ => Task.FromResult($"{wifi.Name} {wifi.Type} {wifi.Endpoint}"),
            _ => Task.FromResult<IReadOnlyList<DeviceInfo>>([connected]), Path.Combine(directory.Path, "names.json"),
            readLan: _ => Task.FromResult(new LanMdnsDiscoveryResult([phone, wifi], "")));
        var snapshot = await service.DiscoverAsync();
        Equal(2, snapshot.Services.Count, "LAN and ADB results merge without duplicate service endpoints");
        Equal(true, snapshot.Services.Single(e => e.Endpoint == phone.Endpoint).IsConnected,
            "hotspot endpoint still uses exact verified ADB transport evidence");
        Equal(false, snapshot.Services.Single(e => e.Endpoint == wifi.Endpoint).IsConnected,
            "mere discovery cannot authorize a device");
        Equal("Hotspot phone", snapshot.Services.Single(e => e.Endpoint == phone.Endpoint).DisplayName,
            "LAN entries participate in existing connected name resolution");
        var pairing = new MdnsService("pair-phone", MdnsServices.PairingType, "192.168.137.86:32000");
        var onlyLan = new WirelessDiscoveryService(_ => Task.FromResult(""),
            _ => Task.FromResult<IReadOnlyList<DeviceInfo>>([]), Path.Combine(directory.Path, "only-lan.json"),
            readLan: _ => Task.FromResult(new LanMdnsDiscoveryResult([phone, pairing], "")));
        var discovered = await onlyLan.DiscoverAsync();
        Equal(2, discovered.Services.Count, "empty ADB discovery no longer hides advertised hotspot services");
        Equal(false, discovered.Services.Any(e => e.IsConnected), "LAN-only results do not imply an ADB connection");
        Equal(true, discovered.Services.Single(e => e.Name == pairing.Name).IsPairing,
            "LAN pairing services preserve the existing pairing-only route");
    }

    internal static async Task FailuresAsync()
    {
        using var directory = new TempDirectory();
        var phone = new MdnsService("phone", MdnsServices.ConnectType, "192.168.137.86:32931");
        var adbFailure = new WirelessDiscoveryService(_ => Task.FromException<string>(new IOException("ADB unavailable")),
            _ => Task.FromResult<IReadOnlyList<DeviceInfo>>([]), Path.Combine(directory.Path, "adb-failure.json"),
            readLan: _ => Task.FromResult(new LanMdnsDiscoveryResult([phone], "partial adapter warning")));
        var lanResult = await adbFailure.DiscoverAsync();
        Equal(1, lanResult.Services.Count, "LAN results survive a failed ADB discovery source");
        True(lanResult.Warning.Contains("ADB unavailable") && lanResult.Warning.Contains("partial adapter warning"),
            "source and partial adapter failures remain visible together");
        var lanFailure = new WirelessDiscoveryService(_ => Task.FromResult($"{phone.Name} {phone.Type} {phone.Endpoint}"),
            _ => Task.FromResult<IReadOnlyList<DeviceInfo>>([]), Path.Combine(directory.Path, "lan-failure.json"),
            readLan: _ => Task.FromException<LanMdnsDiscoveryResult>(new IOException("LAN unavailable")));
        var adbResult = await lanFailure.DiscoverAsync();
        Equal(1, adbResult.Services.Count, "ADB results survive a failed LAN source");
        True(adbResult.Warning.Contains("LAN unavailable"), "LAN failure is reported without discarding ADB results");
    }

    internal static async Task CancellationAsync()
    {
        using var directory = new TempDirectory();
        var never = new TaskCompletionSource<LanMdnsDiscoveryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new WirelessDiscoveryService(_ => Task.FromResult("phone _adb._tcp 192.168.137.86:5555"),
            _ => Task.FromResult<IReadOnlyList<DeviceInfo>>([]), Path.Combine(directory.Path, "timeout.json"),
            timeout: TimeSpan.FromMilliseconds(30), readLan: _ => never.Task);
        var snapshot = await service.DiscoverAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Equal(1, snapshot.Services.Count, "slow LAN source cannot discard already received ADB services");
        True(snapshot.Warning.Length > 0, "LAN deadline is visible");
        never.SetException(new IOException("late LAN fault"));
        using var cancellation = new CancellationTokenSource();
        var waiting = new WirelessDiscoveryService(_ => Task.FromResult(""),
            _ => Task.FromResult<IReadOnlyList<DeviceInfo>>([]), Path.Combine(directory.Path, "cancel.json"),
            readLan: async token => { await Task.Delay(Timeout.Infinite, token); return new([], ""); });
        var pending = waiting.DiscoverAsync(cancellation.Token);
        cancellation.Cancel();
        try { await pending.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("Expected caller cancellation"); }
        catch (OperationCanceledException) { }
        Equal(false, File.Exists(Path.Combine(directory.Path, "cancel.json")), "canceled discovery cannot persist late names");
    }

    private static void True(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Equal<T>(T expected, T actual, string message)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{message}: expected {expected}, got {actual}"); }
}
