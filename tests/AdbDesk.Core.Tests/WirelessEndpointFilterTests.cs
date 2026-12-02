using System.Collections.Concurrent;
using System.Diagnostics;
using AdbDesk.Core;

internal static class WirelessEndpointFilterTests
{
    private const string ReadyEndpoint = "192.168.1.20:35631";
    private const string OldEndpoint = "192.168.1.20:36693";
    private const string Phone = "adb-R3CW123456-identity";

    internal static async Task ExactLiveEndpointAsync()
    {
        var services = Parse($"{Phone} {MdnsServices.ConnectType} {ReadyEndpoint}",
            $"{Phone} {MdnsServices.ConnectType} {OldEndpoint}");
        var probes = new ConcurrentBag<string>();
        var result = await WirelessEndpointFilter.FilterAsync(services,
            [Network("192.168.001.20:035631")], (endpoint, _) =>
            {
                probes.Add(endpoint);
                return Result(WirelessEndpointProbeState.Unreachable);
            }, CancellationToken.None);

        Equal(ReadyEndpoint, result.Services.Single().Endpoint, "the screenshot's exact online port survives its stale duplicate");
        Equal(1, result.RemovedCount, "one stale advertisement was removed from this refresh");
        Equal(OldEndpoint, probes.Single(), "the known online endpoint needs no TCP probe");
        Equal(0, result.Unconfirmed.Count, "confirmed stale cleanup leaves no unresolved candidate");
    }

    internal static async Task IdentityIsolationAsync()
    {
        var services = Parse(
            $"{Phone} {MdnsServices.ConnectType} {ReadyEndpoint}",
            $"{Phone} {MdnsServices.ConnectType} {OldEndpoint}",
            $"{Phone}-other {MdnsServices.ConnectType} {OldEndpoint}",
            $"{Phone} {MdnsServices.LegacyType} {OldEndpoint}",
            $"{Phone} {MdnsServices.PairingType} {OldEndpoint}",
            $"{Phone} {MdnsServices.PairingType} 192.168.1.20:36694",
            $"adb-R3CW123456-another-identity {MdnsServices.ConnectType} 192.168.1.20:36694");
        var probes = new ConcurrentBag<string>();
        var result = await WirelessEndpointFilter.FilterAsync(services, [Network(ReadyEndpoint)], (endpoint, _) =>
        {
            probes.Add(endpoint);
            return Result(WirelessEndpointProbeState.Unreachable);
        }, CancellationToken.None);

        SameServices(services.Where(service => service != services[1]), result.Services,
            "only the identical full service name and type can share survival evidence");
        Equal(1, result.RemovedCount, "same IP and short serial do not widen stale cleanup");
        Equal(OldEndpoint, probes.Single(), "unique identities and pairing advertisements are never scanned");
    }

    internal static async Task ProbeScopeAsync()
    {
        var services = Parse(
            "ready _adb-tls-connect._tcp 192.168.1.30:5001",
            "ready _adb-tls-connect._tcp 192.168.1.30:5002",
            "pending _adb-tls-connect._tcp 192.168.1.31:5001",
            "pending _adb-tls-connect._tcp 192.168.1.31:5002",
            "unique _adb-tls-connect._tcp 192.168.1.32:5001",
            "pair _adb-tls-pairing._tcp 192.168.1.33:5001",
            "pair _adb-tls-pairing._tcp 192.168.1.33:5002");
        var probes = new ConcurrentBag<string>();
        var result = await WirelessEndpointFilter.FilterAsync(services,
            [Network("192.168.1.30:5001"), Network("192.168.1.31:5001", "unauthorized")], (endpoint, _) =>
            {
                probes.Add(endpoint);
                return Result(WirelessEndpointProbeState.Unreachable);
            }, CancellationToken.None);

        Equal(true, probes.ToHashSet().SetEquals(["192.168.1.30:5002", "192.168.1.31:5002"]),
            "only unmatched duplicate endpoints are probed; pending authorization is live transport evidence");
        Equal(2, probes.Count, "online and unauthorized endpoints require no redundant probe");
        Equal(2, result.RemovedCount, "both confirmed live transports can displace their stale duplicate");
        Equal(true, result.Services.Contains(services[2]), "authorization is preserved rather than treated as a dead port");
    }

    internal static async Task ReachabilityAndAliasesAsync()
    {
        using var directory = new TempDirectory();
        var output = $"{Phone} {MdnsServices.ConnectType} {ReadyEndpoint}\n{Phone} {MdnsServices.ConnectType} {OldEndpoint}";
        Task<WirelessEndpointProbeResult> Reachable(string _, CancellationToken __) => Result(WirelessEndpointProbeState.Reachable);

        var tcpOnly = await Discovery(directory.Path, output, [], Reachable).DiscoverAsync();
        Equal(2, tcpOnly.Services.Count, "two reachable ports remain available");
        Equal(false, tcpOnly.Services.Any(entry => entry.IsConnected), "TCP reachability alone never creates an authorized ADB connection");
        Equal(0, tcpOnly.RemovedStaleEndpoints, "reachable alternatives are not counted as cleanup");

        var alias = Network($"{Phone}.{MdnsServices.ConnectType}.");
        var ambiguous = await Discovery(directory.Path, output, [alias], Reachable).DiscoverAsync();
        Equal(false, ambiguous.Services.Any(entry => entry.IsConnected), "one online mDNS alias cannot mark both candidate ports connected");
        var noProbe = await Discovery(directory.Path, output, [alias]).DiscoverAsync();
        Equal(2, noProbe.Services.Count, "the injectable discovery constructor does no network probing by default");
        Equal(false, noProbe.Services.Any(entry => entry.IsConnected), "a duplicate alias stays ambiguous without probing");

        var exact = await Discovery(directory.Path, output, [alias, Network(ReadyEndpoint)], Reachable).DiscoverAsync();
        Equal(ReadyEndpoint, exact.Services.Single(entry => entry.IsConnected).Endpoint,
            "an exact transport match is retained without lending the alias to the other reachable candidate");
        var pruned = await Discovery(directory.Path, output, [alias], (endpoint, _) =>
            Result(endpoint == ReadyEndpoint ? WirelessEndpointProbeState.Reachable : WirelessEndpointProbeState.Unreachable)).DiscoverAsync();
        Equal(ReadyEndpoint, pruned.Services.Single().Endpoint, "a confirmed reachable alternative displaces a stale alias candidate");
        Equal(true, pruned.Services.Single().IsConnected, "a filtered unique and confirmed port can resolve its online mDNS alias");
        Equal(1, pruned.RemovedStaleEndpoints, "discovery exposes this refresh's removal count");
    }

    internal static async Task NoReplacementAsync()
    {
        var services = Parse($"{Phone} {MdnsServices.ConnectType} {ReadyEndpoint}",
            $"{Phone} {MdnsServices.ConnectType} {OldEndpoint}");
        foreach (var states in new[]
        {
            new[] { WirelessEndpointProbeState.Unreachable, WirelessEndpointProbeState.Unreachable },
            new[] { WirelessEndpointProbeState.Unreachable, WirelessEndpointProbeState.Unknown },
            new[] { WirelessEndpointProbeState.Unknown, WirelessEndpointProbeState.Unknown }
        })
        {
            var result = await WirelessEndpointFilter.FilterAsync(services, [], (endpoint, _) =>
                Result(endpoint == ReadyEndpoint ? states[0] : states[1]), CancellationToken.None);
            SameServices(services, result.Services, "a group without a confirmed replacement remains visible");
            Equal(0, result.RemovedCount, "uncertainty never deletes a whole identity");
            Equal(true, result.Unconfirmed.SetEquals(services), "every retained unresolved endpoint is marked for confirmation");
            Equal(true, result.Warning.Length > 0, "retaining unresolved duplicates is explained");
        }
    }

    internal static async Task ProbeFailureAsync()
    {
        var services = Parse($"{Phone} {MdnsServices.ConnectType} {ReadyEndpoint}",
            $"{Phone} {MdnsServices.ConnectType} {OldEndpoint}");
        foreach (var failure in new Exception[] { new TimeoutException("probe timeout"), new IOException("probe failure"), new InvalidOperationException("probe unavailable") })
        {
            var result = await WirelessEndpointFilter.FilterAsync(services, [Network(ReadyEndpoint)],
                (_, _) => Task.FromException<WirelessEndpointProbeResult>(failure), CancellationToken.None);
            SameServices(services, result.Services, "a failed probe supplies no evidence for deletion");
            Equal(0, result.RemovedCount, "probe exceptions cannot turn into unreachable confirmation");
            Equal(true, result.Unconfirmed.Contains(services[1]), "the failed candidate remains marked unconfirmed");
            Equal(true, result.Warning.Length > 0, "probe failure remains visible");
        }
    }

    internal static async Task BatchDeadlineAndLateResultAsync()
    {
        var services = Parse($"{Phone} {MdnsServices.ConnectType} {ReadyEndpoint}",
            $"{Phone} {MdnsServices.ConnectType} {OldEndpoint}");
        var late = new TaskCompletionSource<WirelessEndpointProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = Stopwatch.StartNew();
        var result = await WirelessEndpointFilter.FilterAsync(services, [Network(ReadyEndpoint)],
            (_, _) => late.Task, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(4));
        Equal(true, watch.Elapsed < TimeSpan.FromMilliseconds(3800), "the three-second batch bound includes a probe that ignores cancellation");
        SameServices(services, result.Services, "batch timeout retains its unresolved candidate");
        Equal(true, result.Unconfirmed.Contains(services[1]), "timed out work is unknown rather than dead");
        Equal(true, result.Warning.Length > 0, "the batch deadline is reported");

        late.SetResult(new(WirelessEndpointProbeState.Unreachable));
        await Task.Yield();
        SameServices(services, result.Services, "a late unreachable result cannot mutate the published snapshot");
        Equal(0, result.RemovedCount, "late completion cannot retroactively remove an endpoint");
        Equal(true, result.Unconfirmed.Contains(services[1]), "late completion cannot rewrite confirmation state");
    }

    internal static async Task CallerCancellationAsync()
    {
        var services = Parse($"{Phone} {MdnsServices.ConnectType} {ReadyEndpoint}",
            $"{Phone} {MdnsServices.ConnectType} {OldEndpoint}");
        var late = new TaskCompletionSource<WirelessEndpointProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var filtering = WirelessEndpointFilter.FilterAsync(services, [Network(ReadyEndpoint)], (_, _) =>
        {
            started.TrySetResult();
            return late.Task;
        }, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        cancellation.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => filtering.WaitAsync(TimeSpan.FromSeconds(1)));
        late.SetResult(new(WirelessEndpointProbeState.Unreachable));

        var calls = 0;
        await ThrowsAsync<OperationCanceledException>(() => WirelessEndpointFilter.FilterAsync(services, [], (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Result(WirelessEndpointProbeState.Reachable);
        }, cancellation.Token));
        Equal(0, calls, "a pre-canceled request starts no endpoint work");
    }

    internal static async Task ProbeBudgetAsync()
    {
        var services = Parse(Enumerable.Range(0, 25).Select(index =>
            $"{Phone} {MdnsServices.ConnectType} 192.168.1.20:{5000 + index}").ToArray());
        var probes = new ConcurrentBag<string>();
        var fourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        var active = 0;
        var peak = 0;
        async Task<WirelessEndpointProbeResult> Probe(string endpoint, CancellationToken token)
        {
            probes.Add(endpoint);
            lock (gate)
            {
                peak = Math.Max(peak, ++active);
                if (active == 4) fourStarted.TrySetResult();
            }
            try
            {
                await release.Task.WaitAsync(token);
                return new(WirelessEndpointProbeState.Unreachable);
            }
            finally { lock (gate) active--; }
        }
        var filtering = WirelessEndpointFilter.FilterAsync(services, [Network("192.168.1.20:5000")], Probe, CancellationToken.None);
        try { await fourStarted.Task.WaitAsync(TimeSpan.FromSeconds(1)); }
        finally { release.TrySetResult(); }
        var result = await filtering.WaitAsync(TimeSpan.FromSeconds(2));

        Equal(4, peak, "a refresh uses four parallel probes without exceeding that limit");
        Equal(16, probes.Count, "only sixteen unknown endpoints may be scanned in one refresh");
        Equal(16, probes.Distinct().Count(), "the probe budget counts distinct endpoints");
        Equal(16, result.RemovedCount, "only probed unreachable alternatives are removed");
        Equal(9, result.Services.Count, "the known live endpoint and eight unscanned candidates remain");
        Equal(8, result.Unconfirmed.Count, "unscanned candidates remain visibly unconfirmed");
    }

    internal static async Task SharedEndpointAsync()
    {
        var services = Parse(
            $"first {MdnsServices.ConnectType} {ReadyEndpoint}",
            $"first {MdnsServices.ConnectType} {OldEndpoint}",
            $"second {MdnsServices.ConnectType} {OldEndpoint}",
            $"second {MdnsServices.ConnectType} 192.168.1.20:36694");
        var probes = new ConcurrentBag<string>();
        var result = await WirelessEndpointFilter.FilterAsync(services, [Network(ReadyEndpoint)], (endpoint, _) =>
        {
            probes.Add(endpoint);
            return Result(WirelessEndpointProbeState.Unreachable);
        }, CancellationToken.None);

        Equal(1, probes.Count(endpoint => endpoint == OldEndpoint), "one shared endpoint is probed once across identities");
        Equal(2, probes.Count, "the other distinct candidate receives its own probe");
        SameServices([services[0], services[2], services[3]], result.Services,
            "shared unreachable evidence only removes the row whose own identity has a live replacement");
        Equal(true, result.Unconfirmed.SetEquals([services[2], services[3]]), "a separate identity without replacement remains unresolved");
        Equal(1, result.RemovedCount, "cross-group probe reuse does not broaden deletion");
    }

    internal static async Task RefreshRecoveryAsync()
    {
        using var directory = new TempDirectory();
        var output = $"{Phone} {MdnsServices.ConnectType} {ReadyEndpoint}\n{Phone} {MdnsServices.ConnectType} {OldEndpoint}";
        var oldState = WirelessEndpointProbeState.Unreachable;
        IReadOnlyList<DeviceInfo> devices = [Network(ReadyEndpoint, name: "My phone")];
        var service = new WirelessDiscoveryService(_ => Task.FromResult(output), _ => Task.FromResult(devices),
            Path.Combine(directory.Path, "names.json"), probeEndpoint: (_, _) => Result(oldState));
        var first = await service.DiscoverAsync();
        Equal(1, first.RemovedStaleEndpoints, "the first refresh cleans the confirmed stale candidate");
        Equal(ReadyEndpoint, first.Services.Single().Endpoint, "only the current port remains in the first snapshot");
        Equal(true, File.Exists(Path.Combine(directory.Path, "names.json")), "verified device names still persist");

        oldState = WirelessEndpointProbeState.Reachable;
        devices = [];
        var recovered = await service.DiscoverAsync();
        Equal(2, recovered.Services.Count, "the next refresh reconsiders a previously removed endpoint");
        Equal(0, recovered.RemovedStaleEndpoints, "cleanup count belongs only to its own refresh");
        Equal(false, recovered.Services.Any(entry => entry.IsConnected), "recovered TCP ports never inherit cached authorization");
        Equal(true, recovered.Services.All(entry => entry.IsHistoricalName && entry.DisplayName == "My phone"),
            "snapshot cleanup preserves the identity's cached name");
        Equal(1, first.Services.Count, "a subsequent refresh cannot mutate an earlier snapshot");
    }

    internal static async Task DiscoveryDeadlineAsync()
    {
        using var directory = new TempDirectory();
        var late = new TaskCompletionSource<WirelessEndpointProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = $"{Phone} {MdnsServices.ConnectType} {ReadyEndpoint}\n{Phone} {MdnsServices.ConnectType} {OldEndpoint}";
        var service = new WirelessDiscoveryService(_ => Task.FromResult(output),
            _ => Task.FromResult<IReadOnlyList<DeviceInfo>>([Network(ReadyEndpoint)]), Path.Combine(directory.Path, "names.json"),
            TimeSpan.FromMilliseconds(40), probeEndpoint: (_, _) => late.Task);
        var snapshot = await service.DiscoverAsync().WaitAsync(TimeSpan.FromSeconds(1));
        Equal(2, snapshot.Services.Count, "endpoint checks share the discovery deadline instead of adding another batch wait");
        Equal(0, snapshot.RemovedStaleEndpoints, "total discovery timeout provides no stale removal evidence");
        Equal(true, snapshot.Services.Single(entry => entry.Endpoint == OldEndpoint).IsEndpointUnconfirmed,
            "a discovery deadline is published as an unconfirmed endpoint");
        Equal(true, snapshot.Warning.Length > 0, "the exhausted discovery deadline is visible");
        late.SetResult(new(WirelessEndpointProbeState.Unreachable));
        await Task.Yield();
        Equal(2, snapshot.Services.Count, "late endpoint work cannot change the completed discovery snapshot");
    }

    private static WirelessDiscoveryService Discovery(string directory, string output, IReadOnlyList<DeviceInfo> devices,
        Func<string, CancellationToken, Task<WirelessEndpointProbeResult>>? probe = null) =>
        new(_ => Task.FromResult(output), _ => Task.FromResult(devices), Path.Combine(directory, "names.json"), probeEndpoint: probe);
    private static IReadOnlyList<MdnsService> Parse(params string[] lines) => MdnsServices.Parse(string.Join('\n', lines));
    private static DeviceInfo Network(string serial, string state = "device", string name = "") =>
        new(serial, "Pixel", state) { Transport = DeviceTransport.Network, DeviceName = name };
    private static Task<WirelessEndpointProbeResult> Result(WirelessEndpointProbeState state) => Task.FromResult(new WirelessEndpointProbeResult(state));
    private static void SameServices(IEnumerable<MdnsService> expected, IReadOnlyList<MdnsService> actual, string message)
    {
        var values = expected.ToArray();
        Equal(values.Length, actual.Count, message);
        Equal(true, values.ToHashSet().SetEquals(actual), message);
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
