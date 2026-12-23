namespace AdbDesk.Core;

/// <summary>UI rows only. A direct transport or a hotspot lease is never an mDNS advertisement.</summary>
public static class WirelessOverview
{
    public const string Direct = "adb-transport";
    public const string Hotspot = "hotspot-client";

    public static IReadOnlyList<WirelessServiceEntry> Build(WirelessDiscoverySnapshot snapshot, HotspotSnapshot hotspot)
    {
        var rows = snapshot.Services.ToList();
        var transports = rows.Select(entry => entry.Device?.Serial).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var device in snapshot.WirelessDevices)
        {
            if (!transports.Add(device.Serial)) continue;
            var name = WirelessDeviceNameStore.NormalizeDisplayName(device.DeviceName);
            if (name.Length == 0) name = WirelessDeviceNameStore.NormalizeDisplayName(device.Model);
            rows.Add(new(device.Serial, Direct, device.Serial, device, name, false));
        }

        // IP is only a presentation hint. A single stale mDNS announcement
        // must not hide the hotspot client's manual port fallback.
        var hosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (!row.IsPairing && (row.IsConnected || row.Type != Direct) &&
                MdnsServices.TryNormalizeEndpoint(row.Endpoint, out var address))
                hosts.Add(MdnsServices.GetHost(address));
        foreach (var client in hotspot.Clients)
        {
            if (!hosts.Add(client.Address)) continue;
            rows.Add(new(client.Address, Hotspot, client.Address, null,
                string.IsNullOrWhiteSpace(client.Name) ? "热点设备" : client.Name, false));
        }
        return rows.OrderBy(row => row.IsConnected ? 0 : row.IsPairing ? 3 : row.Type == Hotspot ? 2 : 1).ToArray();
    }

    public static HotspotClient? ManualClient(WirelessServiceEntry row, HotspotSnapshot hotspot)
    {
        if (row.IsConnected || row.IsPairing || row.Type == Direct) return null;
        var host = row.Type == Hotspot ? row.Endpoint : MdnsServices.TryNormalizeEndpoint(row.Endpoint, out var address)
            ? MdnsServices.GetHost(address) : "";
        return hotspot.Clients.FirstOrDefault(c => c.Address == host);
    }

    public static string? WithPort(HotspotClient client, string port) =>
        MdnsServices.TryNormalizeEndpoint($"{client.Address}:{port.Trim()}", out var endpoint)
            ? endpoint : null;
}
