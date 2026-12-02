using System.Net;
using System.Net.Sockets;

namespace AdbDesk.Core;

internal enum WirelessEndpointProbeState { Reachable, Unreachable, Unknown }

internal sealed record WirelessEndpointProbeResult(WirelessEndpointProbeState State, string Message = "");

internal sealed record WirelessEndpointFilterResult(
    IReadOnlyList<MdnsService> Services, IReadOnlySet<MdnsService> Unconfirmed, int RemovedCount, string Warning);

/// <summary>Checks only duplicate advertised endpoints; TCP reachability never establishes ADB authorization.</summary>
internal static class WirelessEndpointFilter
{
    private static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);
    private const int MaximumEndpoints = 16;
    private const int MaximumConcurrency = 4;

    internal static async Task<WirelessEndpointFilterResult> FilterAsync(
        IReadOnlyList<MdnsService> services,
        IReadOnlyList<DeviceInfo> devices,
        Func<string, CancellationToken, Task<WirelessEndpointProbeResult>> probe,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(probe);
        token.ThrowIfCancellationRequested();

        var repeatedGroups = services.Where(service => service.Type != MdnsServices.PairingType)
            .GroupBy(service => (service.Name, service.Type))
            .Where(group => group.Select(service => service.Endpoint).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .Select(group => group.Key).ToHashSet();
        if (repeatedGroups.Count == 0) return new(services, new HashSet<MdnsService>(), 0, "");

        var activeEndpoints = ActiveEndpoints(devices);
        var endpoints = services.Where(service => repeatedGroups.Contains((service.Name, service.Type)) &&
                !activeEndpoints.Contains(service.Endpoint))
            .Select(service => service.Endpoint).Distinct(StringComparer.Ordinal).Take(MaximumEndpoints).ToArray();

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(BatchTimeout);
        // The gate belongs to bounded wrappers, never to a potentially non-cooperative supplied probe.
        using var gate = new SemaphoreSlim(MaximumConcurrency, MaximumConcurrency);
        var probes = endpoints.Select(async endpoint =>
        {
            var entered = false;
            try
            {
                await gate.WaitAsync(budget.Token).ConfigureAwait(false);
                entered = true;
                budget.Token.ThrowIfCancellationRequested();
                var task = probe(endpoint, budget.Token);
                ObserveFault(task);
                var result = await task.WaitAsync(budget.Token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                budget.Token.ThrowIfCancellationRequested();
                return (Endpoint: endpoint, Result: result);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return (Endpoint: endpoint, Result: new WirelessEndpointProbeResult(
                    WirelessEndpointProbeState.Unknown, "无线地址确认超时。"));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                return (Endpoint: endpoint, Result: new WirelessEndpointProbeResult(
                    WirelessEndpointProbeState.Unknown, ShortMessage(exception)));
            }
            finally
            {
                if (entered) gate.Release();
            }
        }).ToArray();
        var completed = await Task.WhenAll(probes).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var byEndpoint = completed.ToDictionary(result => result.Endpoint, result => result.Result, StringComparer.Ordinal);
        var confirmedGroups = services.Where(service => repeatedGroups.Contains((service.Name, service.Type)) &&
                (activeEndpoints.Contains(service.Endpoint) ||
                 byEndpoint.TryGetValue(service.Endpoint, out var result) && result.State == WirelessEndpointProbeState.Reachable))
            .Select(service => (service.Name, service.Type)).ToHashSet();
        var kept = new List<MdnsService>(services.Count);
        var unconfirmed = new HashSet<MdnsService>();
        var removed = 0;
        foreach (var service in services)
        {
            token.ThrowIfCancellationRequested();
            var group = (service.Name, service.Type);
            if (!repeatedGroups.Contains(group) || activeEndpoints.Contains(service.Endpoint))
            {
                kept.Add(service);
                continue;
            }

            byEndpoint.TryGetValue(service.Endpoint, out var result);
            if (result?.State == WirelessEndpointProbeState.Unreachable && confirmedGroups.Contains(group))
            {
                removed++;
                continue;
            }

            kept.Add(service);
            if (result?.State != WirelessEndpointProbeState.Reachable) unconfirmed.Add(service);
        }

        token.ThrowIfCancellationRequested();
        return new(kept, unconfirmed, removed, unconfirmed.Count > 0
            ? "部分重复无线地址尚未确认，已保留为待确认记录。" : "");
    }

    // Also used when the enclosing discovery deadline expires: preserve all candidates, with exact live transports confirmed.
    internal static WirelessEndpointFilterResult PreserveUnconfirmed(
        IReadOnlyList<MdnsService> services, IReadOnlyList<DeviceInfo> devices)
    {
        var repeatedGroups = services.Where(service => service.Type != MdnsServices.PairingType)
            .GroupBy(service => (service.Name, service.Type))
            .Where(group => group.Select(service => service.Endpoint).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .Select(group => group.Key).ToHashSet();
        var activeEndpoints = ActiveEndpoints(devices);
        var unconfirmed = services.Where(service => repeatedGroups.Contains((service.Name, service.Type)) &&
            !activeEndpoints.Contains(service.Endpoint)).ToHashSet();
        return new(services, unconfirmed, 0, "无线地址确认超时，未确认的重复地址已保留。");
    }

    private static HashSet<string> ActiveEndpoints(IReadOnlyList<DeviceInfo> devices)
    {
        var endpoints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in devices)
        {
            if (device.Transport == DeviceTransport.Network && (device.State is "device" or "unauthorized") &&
                MdnsServices.TryNormalizeEndpoint(device.Serial, out var endpoint))
                endpoints.Add(endpoint);
        }
        return endpoints;
    }

    internal static async Task<WirelessEndpointProbeResult> ProbeAsync(string endpoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!MdnsServices.TryNormalizeEndpoint(endpoint, out var normalized))
            return new(WirelessEndpointProbeState.Unknown, "无线地址格式无法确认。");

        var address = IPAddress.Parse(MdnsServices.GetHost(normalized));
        var port = int.Parse(normalized[(normalized.LastIndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        var allUnreachable = true;
        var message = "";
        for (var attemptNumber = 0; attemptNumber < 2; attemptNumber++)
        {
            token.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(ConnectTimeout);
            try
            {
                using var client = new TcpClient(address.AddressFamily);
                // No DNS lookup, ADB command, or application data: connect only to this exact advertised IPv4 port.
                var connection = client.ConnectAsync(address, port, attempt.Token).AsTask();
                ObserveFault(connection);
                await connection.WaitAsync(attempt.Token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return new(WirelessEndpointProbeState.Reachable);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && attempt.IsCancellationRequested)
            {
                allUnreachable = false;
                message = "无线地址连接超时。";
            }
            catch (SocketException exception)
            {
                token.ThrowIfCancellationRequested();
                // A short silence is inconclusive; remove only after two explicit negative responses.
                var unreachable = exception.SocketErrorCode is SocketError.ConnectionRefused or
                    SocketError.HostUnreachable or SocketError.HostDown;
                allUnreachable &= unreachable;
                message = ShortMessage(exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                allUnreachable = false;
                message = ShortMessage(exception);
            }

            token.ThrowIfCancellationRequested();
            if (attemptNumber == 0) await Task.Delay(RetryDelay, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        return new(allUnreachable ? WirelessEndpointProbeState.Unreachable : WirelessEndpointProbeState.Unknown, message);
    }

    private static string ShortMessage(Exception exception)
    {
        var message = exception.Message;
        return message[..Math.Min(message.Length, 1000)];
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
