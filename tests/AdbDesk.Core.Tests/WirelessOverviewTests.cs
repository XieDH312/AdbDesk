using AdbDesk.Core;

internal static class WirelessOverviewTests
{
    private const string Name = "adb-test0012-SAMPLE";
    private const string Endpoint = "192.168.137.42:41001";
    private static readonly DeviceInfo Phone = new(Endpoint, "Xiaomi", "device") { Transport = DeviceTransport.Network, TransportId = 5 };
    private static readonly WirelessServiceEntry Tls = new(Name, WirelessServiceEntry.ConnectType, Endpoint, null, "小米", false);
    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    internal static async Task OverviewAsync()
    {
        using var directory = new TempDirectory();
        var output = "";
        var service = new WirelessDiscoveryService(_ => Task.FromResult(output),
            _ => Task.FromResult<IReadOnlyList<DeviceInfo>>([Phone, new("usb", "Pixel", "device") { Transport = DeviceTransport.Usb }]),
            Path.Combine(directory.Path, "names.json"));
        var hotspot = new HotspotSnapshot(true, [new("Xiaomi", "192.168.137.42"), new("other", "192.168.137.61")], "");
        var snapshot = await service.DiscoverAsync();
        var rows = WirelessOverview.Build(snapshot, hotspot);
        Check(snapshot.DeviceListConfirmed && snapshot.Services.Count == 0 && rows.Count == 2, "No invented service or duplicate IP");
        Check(rows[0].Device == Phone && rows[0].IsConnected && rows[0].Type == WirelessOverview.Direct, "Direct connection missing");
        Check(rows[1].Type == WirelessOverview.Hotspot && !rows[1].IsConnected && rows[1].Endpoint == "192.168.137.61", "Client without port");
        var client = WirelessOverview.ManualClient(rows[1], hotspot)!;
        Check(WirelessOverview.WithPort(client, " 32931 ") == "192.168.137.61:32931", "Manual port");
        foreach (var bad in new[] { "", "0", "65536", "1:2", "-3", "12.5", "33001 shell" })
            Check(WirelessOverview.WithPort(client, bad) is null, "Accepted " + bad);
        output = $"{Name} _adb-tls-connect._tcp {Endpoint}\nother _adb-tls-pairing._tcp 192.168.137.61:32100";
        snapshot = await service.DiscoverAsync();
        rows = WirelessOverview.Build(snapshot, hotspot);
        Check(rows.Count == 3 && rows.Count(row => row.IsConnected) == 1 && rows.Any(row => row.IsPairing) &&
            rows.Any(row => row.Type == WirelessOverview.Hotspot), "Pairing must never supply the connection port");
        var advertisedOnly = new WirelessDiscoverySnapshot([Tls], "") { DeviceListConfirmed = true };
        Check(WirelessOverview.Build(advertisedOnly, hotspot).Count == 2 &&
            WirelessOverview.ManualClient(Tls, hotspot)?.Address == "192.168.137.42",
            "A stale unconnected service can't hide the manual hotspot fallback");
        var failed = new WirelessDiscoveryService(_ => Task.FromResult(output),
            _ => throw new IOException("Unavailable"), Path.Combine(directory.Path, "names.json"));
        Check(!(await failed.DiscoverAsync()).DeviceListConfirmed, "Missing ADB state cannot justify reconnect");
    }

    internal static Task AutomationAsync()
    {
        var connected = Tls with { Device = Phone };
        var rule = WirelessRule.Create(connected, "test0012", true)!;
        Check(rule is not null && rule.MatchesSerial("test0012") && !rule.MatchesSerial("test0012-2"), "Serial mismatch");
        Check(WirelessRule.Create(Tls, "test0012", false) is null && WirelessRule.Create(connected, "test00", false) is null &&
            WirelessRule.Create(connected with { Type = WirelessServiceEntry.LegacyType }, "test0012", true) is null, "Unverified opt-in");
        LocalNetworkAddress[] lan = [new("Hotspot", "192.168.137.1", "255.255.255.0", "", "电脑热点", true)];
        WirelessDiscoverySnapshot Snapshot(params WirelessServiceEntry[] rows) => new(rows, "") { DeviceListConfirmed = true };
        var settings = new WirelessPreferences(true, true, [rule!]);
        bool Can(params WirelessServiceEntry[] rows) => settings.Candidates(Snapshot(rows), lan).Any();
        Check(Can(Tls with { Endpoint = "192.168.137.60:32931" }), "Changing IP and port is allowed");
        Check(!Can() && !Can(connected) && !Can(Tls with { Device = Phone with { State = "unauthorized" } }), "No redundant or unauthorized connect");
        var offline = Phone with { State = "offline", Serial = Name + "." + Tls.Type };
        Check(settings.Candidates(Snapshot(Tls with { Device = offline }) with { WirelessDevices = [offline] }, lan).Any(),
            "Old offline ADB alias shouldn't hide the new port");
        Check(!Can(Tls with { Name = Name + "2" }) && !Can(Tls with { Type = WirelessServiceEntry.PairingType }) &&
            !Can(Tls with { Type = WirelessServiceEntry.LegacyType }) && !Can(Tls with { IsEndpointUnconfirmed = true }), "Wrong identity or type");
        Check(!Can(Tls, Tls with { Endpoint = "192.168.137.42:41002" }) && !Can(Tls, Tls with { Name = "other" }), "Ambiguous identity");
        Check(!Can(Tls with { Endpoint = "192.168.110.3:1234" }) && !Can(Tls with { Endpoint = "192.168.137.1:1234" }) &&
            !settings.Candidates(Snapshot(Tls), []).Any(), "Unconfirmed LAN or local address");
        Check(!settings.Candidates(new([Tls], ""), lan).Any() &&
            !(settings with { AutoReconnect = false }).Candidates(Snapshot(Tls), lan).Any(), "Missing state or opt out");
        return Task.CompletedTask;
    }

    internal static async Task VerifyAsync()
    {
        var rule = WirelessRule.Create(Tls with { Device = Phone }, "test0012", false)!;
        var connected = new PairingResult(false, true, Endpoint, "online");
        Task<PairingResult> Run(string serial, CancellationToken token = default) => rule.VerifyAsync(connected,
            (device, _) => Task.FromResult(device.Serial == Endpoint ? serial : ""), token);
        Check((await Run("test0012")).Connected && !(await Run("unknown")).Connected && !(await Run("other")).Connected,
            "A positive ADB result still requires exact serial verification, even with projection disabled");
        var failed = connected with { Connected = false };
        Check(await rule.VerifyAsync(failed, (_, _) => throw new Exception("unexpected serial query"), default) == failed, "Lost ADB failure");
        try { await Run("test0012", new CancellationToken(true)); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { }
    }

    internal static Task SessionAsync()
    {
        var session = new WirelessSession();
        var connected = Tls with { Device = Phone };
        var rule = WirelessRule.Create(connected, "test0012", true)!;
        var settings = new WirelessPreferences(true, true, [rule]);
        var current = new WirelessDiscoverySnapshot([connected], "") { DeviceListConfirmed = true, WirelessDevices = [Phone] };
        session.Observe(current, settings);
        Check(session.NeedsMirror(rule, Phone), "Auto mirror was never offered");
        session.SkipCurrentMirror(rule);
        Check(!session.NeedsMirror(rule, Phone), "Enabling mirror must only apply to the next connection");
        session.MirrorHandled(rule, Phone);
        Check(!session.NeedsMirror(rule, Phone), "Refresh must not restart a stopped mirror");
        Check(session.NeedsMirror(rule, Phone with { TransportId = 6 }), "New transport ignored");
        session.Pause(Phone, settings);
        Check(session.Paused(Name) && !session.NeedsMirror(rule, Phone with { TransportId = 6 }), "Manual disconnect overridden");
        session.Resume(Name);
        Check(!session.Paused(Name), "Explicit resume ignored");
        Check(session.BeginAttempt(Tls, 100) && !session.BeginAttempt(Tls, 1200), "Retry loop");
        Check(session.BeginAttempt(Tls, 6100) && !session.BeginAttempt(Tls, 12500), "A failed adb client generated endless device events");
        Check(session.BeginAttempt(Tls with { Endpoint = "192.168.137.42:44000" }), "Cooldown must allow a new port");
        return Task.CompletedTask;
    }

    internal static Task PreferencesAsync()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "preferences.json");
        var rule = WirelessRule.Create(Tls with { Device = Phone }, "test0012", true)!;
        var settings = new WirelessPreferences(false, true, [rule]);
        settings.Save(path);
        var copy = WirelessPreferences.Load(path);
        Check(!copy.AutoDiscover && copy.Devices.Single() == rule && copy.AutoReconnect, "Opt-in lost");
        Check(!File.ReadAllText(path).Contains(Endpoint), "Stale endpoint persisted");
        foreach (var content in new[] { "{", "null", "{}", "{\"Devices\":[null]}", "{\"Devices\":[{\"Name\":\"*\"}]}" })
        {
            File.WriteAllText(path, content);
            Check(WirelessPreferences.Load(path).Devices.Length == 0, "Invalid trust list");
        }
        return Task.CompletedTask;
    }
}
