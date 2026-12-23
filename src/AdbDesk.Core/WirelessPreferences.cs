using System.Text.Json;

namespace AdbDesk.Core;

public sealed record WirelessRule(string Name, string DisplayName, string Serial, bool AutoMirror)
{
    internal bool Valid => MdnsServices.IsValidName(Name) && MdnsServices.IsValidName(DisplayName) &&
        !string.IsNullOrWhiteSpace(Serial) && !Serial.Equals("unknown", StringComparison.OrdinalIgnoreCase) &&
        Serial.Length <= 128 && Serial.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
        Name.StartsWith($"adb-{Serial}-", StringComparison.Ordinal) && Name.Length > Serial.Length + 5;

    public bool MatchesSerial(string actual) => Valid && Serial == actual;

    public async Task<PairingResult> VerifyAsync(PairingResult result,
        Func<DeviceInfo, CancellationToken, Task<string>> readSerial, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Connected) return result;
        var device = new DeviceInfo(result.Endpoint, "", "device") { Transport = DeviceTransport.Network };
        var serial = await readSerial(device, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return MatchesSerial(serial) ? result : result with
        {
            Connected = false, Message = "ADB 已响应，但序列号与记住的设备不匹配，未记录连接或启动投屏。"
        };
    }

    public static WirelessRule? Create(WirelessServiceEntry entry, string serial, bool autoMirror)
    {
        if (entry.Type != WirelessServiceEntry.ConnectType || !entry.IsConnected ||
            entry.IsEndpointUnconfirmed || entry.Device?.Transport != DeviceTransport.Network) return null;
        var rule = new WirelessRule(entry.Name, entry.DisplayName, serial, autoMirror);
        return rule.Valid ? rule : null;
    }
}

public sealed record WirelessPreferences(bool AutoDiscover, bool AutoReconnect, WirelessRule[] Devices)
{
    public static WirelessPreferences Default => new(true, true, []);
    public bool HasEnabledDevices => AutoReconnect && Devices.Length > 0;

    public static WirelessPreferences Load(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 128 * 1024) return Default;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var value = JsonSerializer.Deserialize<WirelessPreferences>(bytes);
            return value is { Devices.Length: <= 32 } && value.Devices.All(d => d is { Valid: true }) &&
                value.Devices.DistinctBy(d => d.Name).Count() == value.Devices.Length ? value : Default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return Default; }
    }

    public void Save(string path)
    {
        if (Devices.Length > 32) throw new InvalidOperationException("最多可记住 32 台自动重连设备。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static bool IsUnique(WirelessDiscoverySnapshot snapshot, WirelessServiceEntry row) =>
        snapshot.DeviceListConfirmed && row.Type == WirelessServiceEntry.ConnectType && !row.IsEndpointUnconfirmed &&
        snapshot.Services.Contains(row) &&
        snapshot.Services.Count(s => s.Type == row.Type && s.Name == row.Name) == 1 &&
        snapshot.Services.Count(s => s.Endpoint == row.Endpoint) == 1;

    // A trusted service is a discovery hint, not proof of identity. Read the
    // authorized transport's serial again before any automatic mirror.
    public IEnumerable<WirelessServiceEntry> Candidates(WirelessDiscoverySnapshot snapshot, IReadOnlyList<LocalNetworkAddress> addresses)
    {
        if (!HasEnabledDevices || !snapshot.DeviceListConfirmed) yield break;
        foreach (var row in snapshot.Services)
        {
            if (row.Device is { State: not "offline" } || !Devices.Any(d => d.Name == row.Name) || !IsUnique(snapshot, row) ||
                LocalNetwork.Compare(row.Endpoint, addresses) != SubnetMatch.SameSubnet ||
                addresses.Any(local => local.Address == MdnsServices.GetHost(row.Endpoint)) ||
                snapshot.WirelessDevices.Any(device => device.State != "offline" &&
                    (device.Serial == row.Endpoint || device.Serial.TrimEnd('.') == row.Name + "." + row.Type))) continue;
            yield return row;
        }
    }
}
