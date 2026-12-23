namespace AdbDesk.Core;

/// <summary>Transient, dispatcher-owned state. Only the opt-in rules survive an app restart.</summary>
public sealed class WirelessSession
{
    private readonly HashSet<string> _paused = [];
    private readonly Dictionary<string, (string Serial, long? Transport)> _seen = [];
    private readonly Dictionary<string, (string Serial, long? Transport)> _mirrors = [];
    private readonly Dictionary<string, (string Endpoint, long At, int Count)> _attempts = [];

    public bool Paused(string name) => _paused.Contains(name);

    public void Observe(WirelessDiscoverySnapshot snapshot, WirelessPreferences preferences)
    {
        if (!snapshot.DeviceListConfirmed) return;
        foreach (var row in snapshot.Services)
            if (row.IsConnected && preferences.Devices.Any(d => d.Name == row.Name) && WirelessPreferences.IsUnique(snapshot, row))
                _seen[row.Name] = (row.Device!.Serial, row.Device.TransportId);
        foreach (var (name, transport) in _mirrors.ToArray())
            if (!snapshot.WirelessDevices.Any(d => d.IsReady && (d.Serial, d.TransportId) == transport))
                _mirrors.Remove(name);
    }

    public void Pause(DeviceInfo device, WirelessPreferences preferences, string serial = "")
    {
        foreach (var rule in preferences.Devices)
        {
            if (rule.MatchesSerial(serial) || device.Serial.TrimEnd('.') == rule.Name + "." + WirelessServiceEntry.ConnectType ||
                _seen.TryGetValue(rule.Name, out var seen) && seen == (device.Serial, device.TransportId))
                _paused.Add(rule.Name);
        }
    }

    public void Resume(string name)
    {
        _paused.Remove(name);
        _attempts.Remove(name);
    }

    public void Forget(string name)
    {
        Resume(name);
        _seen.Remove(name);
        _mirrors.Remove(name);
    }

    public long LastAttempt(WirelessServiceEntry row) =>
        _attempts.TryGetValue(row.Name, out var attempt) && attempt.Endpoint == row.Endpoint ? attempt.At : 0;

    public bool BeginAttempt(WirelessServiceEntry row) => BeginAttempt(row, Environment.TickCount64);

    internal bool BeginAttempt(WirelessServiceEntry row, long now)
    {
        if (Paused(row.Name)) return false;
        var count = 0;
        // Failed connects can themselves produce an offline/removed notification.
        // Keep the budget local to this phone and port across those events.
        if (_attempts.TryGetValue(row.Name, out var previous) && previous.Endpoint == row.Endpoint)
        {
            var elapsed = now - previous.At;
            if (elapsed < 5000 || previous.Count >= 2 && elapsed < 60000) return false;
            if (elapsed < 60000) count = previous.Count;
        }
        _attempts[row.Name] = (row.Endpoint, now, count + 1);
        return true;
    }

    public bool NeedsMirror(WirelessRule rule, DeviceInfo device) =>
        rule.AutoMirror && device.IsReady && !Paused(rule.Name) &&
        (!_mirrors.TryGetValue(rule.Name, out var mirrored) || mirrored != (device.Serial, device.TransportId));

    public void SkipCurrentMirror(WirelessRule rule)
    {
        if (_seen.TryGetValue(rule.Name, out var current)) _mirrors[rule.Name] = current;
    }

    public void MirrorHandled(WirelessRule rule, DeviceInfo device) =>
        _mirrors[rule.Name] = (device.Serial, device.TransportId);
}
