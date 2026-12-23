using AdbDesk.Core;

internal static class WindowsHotspotTests
{
    public static async Task RunAsync()
    {
        static Task<HotspotSnapshot> Read(string json) =>
            WindowsHotspot.ReadCoreAsync(_ => Task.FromResult(json), CancellationToken.None);

        var on = await Read("""
            {"State":"On","Clients":[
                {"Name":"  小米\n手机  ","Address":"192.168.137.42"},
                {"Name":"duplicate","Address":"192.168.137.42"},
                {"Name":null,"Address":"10.0.0.22"},
                {"Name":"IPv6","Address":"fe80::1"},
                {"Name":"localhost","Address":"127.0.0.1"},
                {"Name":"invalid","Address":"192.168.137.999"},
                {"Name":"ambiguous","Address":"192.168.137.010"},
                {"Name":"missing"}
            ]}
            """);
        Check(on.IsOn && on.Warning == "", "valid snapshot");
        Check(on.Clients.SequenceEqual([new("小米手机", "192.168.137.42"), new("", "10.0.0.22")]),
            "only unique IPv4 clients, retaining Unicode names and unnamed clients");

        var off = await Read("""{"State":"Off","Clients":[{"Name":"stale","Address":"192.168.137.42"}]}""");
        Check(!off.IsOn && off.Warning == "" && off.Clients.Count == 0, "off suppresses stale clients");
        var empty = await Read("""{"State":"On","Clients":[]}""");
        Check(empty.IsOn && empty.Warning == "" && empty.Clients.Count == 0, "empty hotspot");
        foreach (var invalid in new[] { "", "bad json", "null", "{}", """{"State":"InTransition","Clients":[]}""" })
        {
            var failed = await Read(invalid);
            Check(!failed.IsOn && failed.Warning.Length != 0 && failed.Clients.Count == 0, "failed read differs from off");
        }

        var timeout = await WindowsHotspot.ReadCoreAsync(_ => throw new TimeoutException("private"), CancellationToken.None);
        Check(timeout.Warning.Contains("超时") && !timeout.Warning.Contains("private"), "timeout is nonfatal and private");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try { await WindowsHotspot.ReadAsync(canceled.Token); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Hotspot discovery ignored cancellation");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
