using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;

namespace AdbDesk.Core;

public sealed record HotspotClient(string Name, string Address);
public sealed record HotspotSnapshot(bool IsOn, IReadOnlyList<HotspotClient> Clients, string Warning);

public static class WindowsHotspot
{
    // Windows PowerShell 5.1 projects WinRT without a Windows-specific target framework.
    // Project only the display name and IPv4 addresses; never serialize the WinRT client.
    private const string Query = """
        $ErrorActionPreference = 'Stop'
        $profile = [Windows.Networking.Connectivity.NetworkInformation,Windows.Networking.Connectivity,ContentType=WindowsRuntime]::GetInternetConnectionProfile()
        if ($null -eq $profile) { throw 'No connection profile' }
        $manager = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager,Windows.Networking.NetworkOperators,ContentType=WindowsRuntime]::CreateFromConnectionProfile($profile)
        $state = $manager.TetheringOperationalState.ToString()
        $clients = @(
            if ($state -eq 'On') {
                foreach ($client in $manager.GetTetheringClients()) {
                    $names = $client.HostNames
                    $name = $names | Where-Object { $_.Type -eq 'DomainName' } | Select-Object -First 1
                    foreach ($entry in $names) {
                        if ($entry.Type -eq 'Ipv4') {
                            @{ Name = [string]$name.DisplayName; Address = $entry.RawName }
                        }
                    }
                }
            }
        )
        $json = @{ State = $state; Clients = $clients } | ConvertTo-Json -Depth 3 -Compress
        [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
        """;

    public static Task<HotspotSnapshot> ReadAsync(CancellationToken token) =>
        ReadCoreAsync(ct => Task.Run(() => QueryAsync(ct), ct), token);

    private static async Task<string> QueryAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var result = await ProcessRunner.RunAsync(shell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", Query],
            TimeSpan.FromSeconds(3), cancellationToken: token).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new IOException("无法查询移动热点");
        // ProcessRunner inherits the console code page; keep the pipe ASCII even for localized names.
        return Encoding.UTF8.GetString(Convert.FromBase64String(result.StandardOutput));
    }

    private sealed record SnapshotData(string? State, HotspotClient?[]? Clients);

    internal static async Task<HotspotSnapshot> ReadCoreAsync(Func<CancellationToken, Task<string>> query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var json = await query(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var data = JsonSerializer.Deserialize<SnapshotData>(json);
            if (data?.State == "Off") return new(false, [], "");
            if (data is not { State: "On", Clients: not null }) return Unavailable;

            var clients = new List<HotspotClient>();
            var seen = new HashSet<string>();
            foreach (var item in data.Clients)
            {
                if (item?.Address is not { } ip || !DeviceNetworkInfo.IsUsableIpv4(ip)
                    || !IPAddress.TryParse(ip, out var address) || address.ToString() != ip || !seen.Add(ip)) continue;
                var name = new string((item.Name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
                clients.Add(new(name, ip));
            }
            return new(true, clients, "");
        }
        catch (TimeoutException) { return new(false, [], "读取电脑热点设备超时。"); }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or InvalidOperationException
            or IOException or NotSupportedException or FormatException or JsonException)
        {
            return Unavailable;
        }
    }

    private static readonly HotspotSnapshot Unavailable = new(false, [], "无法读取电脑热点设备。");
}
