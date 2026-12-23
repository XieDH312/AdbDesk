using System.Text;
using System.Text.Json;
using AdbDesk.Core;

internal static class MdnsPacketCollectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 29, 8, 0, 0, TimeSpan.Zero);
    private static readonly LocalNetworkAddress Hotspot = new("Hotspot", "192.168.137.1", "255.255.255.0", "", "电脑热点", true);
    private static readonly string[] Type = ["_adb-tls-connect", "_tcp", "local"];
    private static readonly string[] Instance = ["adb-phoneID (2)", .. Type];
    private static readonly string[] Host = ["Android", "local"];

    internal static Task ParsingAsync()
    {
        foreach (var type in new[] { MdnsServices.ConnectType, MdnsServices.PairingType, MdnsServices.LegacyType })
        {
            var query = MdnsPacketCollector.CreateQuery(type, 0xbeef);
            Equal("BEEF00000001000000000000", Convert.ToHexString(query[..12]), "query uses the supplied ID, one question and no answer records");
            var expected = Name([.. type.Split('.'), "local"]).Concat(new byte[] { 0, 12, 0, 1 }).ToArray();
            Equal(Convert.ToHexString(expected), Convert.ToHexString(query[12..]), "legacy unicast query asks exactly PTR/IN without QU");
        }
        var collector = new MdnsPacketCollector();
        collector.AddPacket(CompressedPhoneResponse(), Hotspot, "192.168.137.86", Now);
        Equal(new MdnsService("adb-phoneID (2)", MdnsServices.ConnectType, "192.168.137.86:32931"), collector.Build(Now).Single(),
            "captured legacy-unicast PTR/SRV/A compression shape preserves the entire sanitized phone identity");
        Equal(false, collector.IsLimited, "a normal response stays within collection limits");
        var unicode = new[] { "我的 Phone (2)", "_ADB-TLS-CONNECT", "_TCP", "LOCAL" };
        var unicodeCollector = new MdnsPacketCollector();
        unicodeCollector.AddPacket(Packet(Ptr(unicode[1..], unicode), Srv(unicode, Host, 5555), Address(Host, "192.168.137.86")), Hotspot, "192.168.137.86", Now);
        Equal("我的 Phone (2)", unicodeCollector.Build(Now).Single().Name, "safe Unicode and case in the instance label are not rewritten");
        Equal(MdnsServices.ConnectType, unicodeCollector.Build(Now).Single().Type, "DNS service type comparison is ASCII case insensitive");

        var text = MdnsServices.Parse("  adb-phoneID (2).   _adb-tls-connect._tcp.  192.168.137.086:032931  \n" +
            "adb-phoneID (2) _adb-tls-connect._tcp 192.168.137.86:32931\n" +
            "adb-phoneID _adb-tls-connect._tcp 192.168.137.86:32931\n" +
            "my  phone (2) _adb-tls-pairing._tcp 192.168.137.86:31234");
        Equal(3, text.Count, "text parsing retains deduplication while distinguishing a collision suffix");
        Equal("adb-phoneID (2)", text[0].Name, "complete name before the final type and endpoint is retained");
        Equal("my  phone (2)", text[2].Name, "internal double spaces are identity data");
        Equal(1, MdnsServices.FindCandidates("my  phone (2) _adb-tls-pairing._tcp 192.168.137.86:31234", "my  phone (2)", MdnsServices.PairingType, [Hotspot]).Count,
            "pairing still resolves a complete exact identity");
        Equal(0, MdnsServices.Parse("bad\tname _adb._tcp 192.168.137.86:5555").Count, "control characters inside the name are rejected");
        return Task.CompletedTask;
    }

    internal static Task AssemblyAsync()
    {
        var collector = new MdnsPacketCollector();
        collector.AddPacket(Packet(Address(Host, "192.168.137.86")), Hotspot, "192.168.137.86", Now);
        collector.AddPacket(Packet(Srv(Instance, Host, 32931)), Hotspot, "192.168.137.86", Now);
        Equal(0, collector.Build(Now).Count, "SRV and A alone cannot advertise a service");
        collector.AddPacket(Packet(Ptr(Type, Instance)), Hotspot, "192.168.137.86", Now);
        Equal(1, collector.Build(Now).Count, "out-of-order packets form a complete service within one scope");
        collector.AddPacket(Packet(Ptr(Type, Instance, 0)), Hotspot, "192.168.137.86", Now);
        Equal(0, collector.Build(Now).Count, "TTL zero removes the exact PTR immediately");
        collector.AddPacket(Packet(Ptr(Type, Instance, 2)), Hotspot, "192.168.137.86", Now);
        Equal(1, collector.Build(Now.AddSeconds(1)).Count, "record is usable before its TTL expires");
        Equal(0, collector.Build(Now.AddSeconds(2)).Count, "expired PTR records cannot rediscover stale services");

        string[] otherInstance = ["adb-phoneID", .. Type];
        collector.AddPacket(Packet(Ptr(Type, Instance), Ptr(Type, otherInstance), Srv(otherInstance, Host, 32932)), Hotspot, "192.168.137.86", Now.AddSeconds(3));
        Equal(2, collector.Build(Now.AddSeconds(3)).Count, "base name and name with (2) remain separate complete identities");
        collector.AddPacket(Packet(Srv(Instance, Host, 32931, 0)), Hotspot, "192.168.137.86", Now.AddSeconds(3));
        Equal("adb-phoneID", collector.Build(Now.AddSeconds(3)).Single().Name, "goodbye deletes only the matching SRV and leaves its sibling identity");
        collector.AddPacket(Packet(Address(Host, "192.168.137.86", 0)), Hotspot, "192.168.137.86", Now.AddSeconds(3));
        Equal(0, collector.Build(Now.AddSeconds(3)).Count, "A goodbye removes complete associations");
        Equal(0, new MdnsPacketCollector().Build(Now).Count, "a new discovery round has no records from its predecessor");

        var isolated = new MdnsPacketCollector();
        isolated.AddPacket(Packet(Ptr(Type, Instance), Srv(Instance, Host, 32931)), Hotspot, "192.168.137.86", Now);
        isolated.AddPacket(Packet(Address(Host, "192.168.137.87")), Hotspot, "192.168.137.87", Now);
        var secondInterface = Hotspot with { Address = "192.168.137.2" };
        isolated.AddPacket(Packet(Address(Host, "192.168.137.88")), secondInterface, "192.168.137.86", Now);
        Equal(0, isolated.Build(Now).Count, "Android.local cannot associate across response sources or querying interfaces");
        isolated.AddPacket(Packet(Address(Host, "192.168.137.86")), Hotspot, "192.168.137.86", Now);
        Equal("192.168.137.86:32931", isolated.Build(Now).Single().Endpoint, "only the matching interface and responder complete the chain");

        var flushed = new MdnsPacketCollector();
        flushed.AddPacket(Packet(Ptr(Type, Instance), Srv(Instance, Host, 32931), Address(Host, "192.168.137.86")), Hotspot, "192.168.137.86", Now);
        flushed.AddPacket(Packet(Address(Host, "192.168.137.87", flush: true)), Hotspot, "192.168.137.86", Now.AddSeconds(2));
        Equal("192.168.137.87:32931", flushed.Build(Now.AddSeconds(3)).Single().Endpoint, "cache-flush replaces old A records after the one-second grace");
        flushed.AddPacket(Packet(Srv(Instance, Host, 32932, flush: true)), Hotspot, "192.168.137.86", Now.AddSeconds(4));
        Equal("192.168.137.87:32932", flushed.Build(Now.AddSeconds(5)).Single().Endpoint, "cache-flush replaces an old SRV endpoint without retaining its old port");
        flushed.AddPacket(Packet(Address(Host, "192.168.137.88", flush: true), Address(Host, "192.168.137.89", flush: true)), Hotspot, "192.168.137.86", Now.AddSeconds(6));
        Equal(2, flushed.Build(Now.AddSeconds(7)).Count, "all members of the new A RRset survive the same packet's cache-flush");

        var path = Path.Combine(Path.GetTempPath(), "AdbDesk-mdns-name-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new WirelessDeviceName("adb-phoneID (2)", MdnsServices.ConnectType, "Second phone"),
                new WirelessDeviceName("adb-phoneID", MdnsServices.ConnectType, "First phone"),
                new WirelessDeviceName("my  phone", MdnsServices.ConnectType, "Spaces"),
                new WirelessDeviceName("bad\nname", MdnsServices.ConnectType, "Invalid"),
                new WirelessDeviceName("  ", MdnsServices.ConnectType, "Invalid")
            }));
            var names = new WirelessDeviceNameStore(path).Load();
            Equal(3, names.Entries.Count, "name cache permits full safe identities with spaces and rejects controls or empty identities");
            Equal("Second phone", names.Entries.Single(n => n.Name == "adb-phoneID (2)").DisplayName, "cache does not strip the collision suffix");
            Equal("First phone", names.Entries.Single(n => n.Name == "adb-phoneID").DisplayName, "base identity has independent history");
        }
        finally { File.Delete(path); }
        return Task.CompletedTask;
    }

    internal static Task FollowUpsAsync()
    {
        const string phone = "192.168.137.86";
        var collector = new MdnsPacketCollector();
        string[] name = ["小米.14 (2)", .. Type];
        var ptr = Packet(Ptr(Type, name));
        var srv = Packet(Srv(name, Host, 32931));
        var address = Packet(Address(Host, phone));
        static void CheckQuestion(byte[] question, string[] labels, byte type)
        {
            var expected = Name(labels).Concat(new byte[] { 0, type, 0, 1 });
            Equal("00000001000000000000", Convert.ToHexString(question[2..12]), "follow-up has one question and no other records");
            Equal(Convert.ToHexString(expected.ToArray()), Convert.ToHexString(question[12..]), "specific record and original DNS label boundaries are preserved");
        }

        Equal(0, collector.AddPacket(ptr[..^1], Hotspot, phone, Now).Count, "a malformed response cannot cause a query");
        Equal(0, collector.AddPacket(ptr, Hotspot, "192.168.101.86", Now).Count, "ignore off-subnet advertisements");
        Equal(0, collector.AddPacket(Packet(Ptr(["_http", "_tcp", "local"], name)), Hotspot, phone, Now).Count, "no query for unrelated PTRs");
        Equal(0, collector.AddPacket(Packet(Ptr(Type, Instance, 0)), Hotspot, phone, Now).Count, "no query on goodbye");
        CheckQuestion(collector.AddPacket(ptr, Hotspot, phone, Now).Single(), name, 33);
        Equal(0, collector.AddPacket(ptr, Hotspot, phone, Now).Count, "one question per scope even after a repeated advertisement");
        Equal(0, collector.AddPacket(srv, Hotspot, "192.168.137.87", Now).Count, "SRV from another phone cannot trigger host lookup");
        Equal(0, collector.AddPacket(srv, Hotspot with { Address = "192.168.137.2" }, phone, Now).Count, "SRV from another interface cannot trigger host lookup");
        Equal(0, collector.AddPacket(Packet(Srv(name, ["unrelated", "example"], 32931)), Hotspot, phone, Now).Count, "never ask for non-local host names");
        CheckQuestion(collector.AddPacket(srv, Hotspot, phone, Now).Single(), Host, 1);
        Equal(0, collector.AddPacket(address, Hotspot, phone, Now).Count, "A responses complete the chain without another query");
        Equal(0, collector.AddPacket(CompressedPhoneResponse(), Hotspot, phone, Now).Count, "a complete answer needs no follow-up");
        var partial = Packet(Ptr(Type, Instance), Srv(Instance, Host, 40000));
        CheckQuestion(collector.AddPacket(partial, Hotspot, "192.168.137.88", Now).Single(), Host, 1);
        Equal(0, collector.AddPacket(partial, Hotspot, "192.168.137.88", Now).Count, "each phone gets only one A question for the shared host name");
        Equal(2, collector.Build(Now).Count, "no endpoint is inferred from an incomplete reply's sender IP");

        var expired = new MdnsPacketCollector();
        expired.AddPacket(Packet(Ptr(Type, name, 1)), Hotspot, phone, Now);
        Equal(0, expired.AddPacket(srv, Hotspot, phone, Now.AddSeconds(1)).Count, "an expired advertisement cannot trigger host lookup");
        var bounded = new MdnsPacketCollector();
        var many = Packet(Enumerable.Range(0, 20).Select(i => Ptr(Type, [$"Phone {i}", .. Type])).ToArray());
        Equal(8, bounded.AddPacket(many, Hotspot, phone, Now).Count, "a single interface cannot emit an unbounded burst");
        Equal(0, bounded.AddPacket(ptr, Hotspot, "192.168.137.87", Now).Count, "the question budget spans all responders on an interface");
        Equal(1, bounded.AddPacket(ptr, Hotspot with { Address = "192.168.137.2" }, phone, Now).Count, "one busy interface cannot consume another's budget");
        return Task.CompletedTask;
    }

    internal static Task BoundariesAsync()
    {
        var good = CompressedPhoneResponse();
        foreach (var bit in new ushort[] { 0x0000, 0x8200, 0x8800, 0x8001 })
        {
            var invalid = good.ToArray();
            Set16(invalid, 2, bit);
            Empty(invalid, "query, TC, nonstandard opcode and error responses are ignored");
        }
        for (var length = 0; length < good.Length; length++)
            Empty(good[..length], "each truncated prefix is rejected atomically without publishing partial data");
        var cyclic = good.ToArray();
        cyclic[45] = 0xc0; cyclic[46] = 45;
        Empty(cyclic, "self-referential compression pointer cannot loop");
        var forward = good.ToArray();
        forward[45] = 0xc0; forward[46] = 75;
        Empty(forward, "forward compression pointer is rejected");
        var outOfBounds = good.ToArray();
        outOfBounds[45] = 0xff; outOfBounds[46] = 0xff;
        Empty(outOfBounds, "out of bounds pointer cannot read outside packet");
        var invalidUtf8 = Packet(Ptr(Type, Instance), Srv(Instance, Host, 32931), Address(Host, "192.168.137.86"));
        invalidUtf8[13] = 0xff;
        Empty(invalidUtf8, "invalid UTF8 in any parsed name invalidates the packet");
        var invalidLength = good.ToArray();
        Set16(invalidLength, 55, ushort.MaxValue);
        Empty(invalidLength, "RDATA length cannot overrun packet");
        var invalidA = Packet(Ptr(Type, Instance), Srv(Instance, Host, 32931), new Rr(Host, 1, [192, 168, 137], 120));
        Empty(invalidA, "A RDATA must contain exactly four bytes");
        var badSrvLength = Packet(Ptr(Type, Instance), new Rr(Instance, 33, [0, 0, 0, 0, 0, 1], 120), Address(Host, "192.168.137.86"));
        Empty(badSrvLength, "SRV must contain a complete target name after the port");
        Empty(Packet(Ptr(["_adb-tls-connect._tcp", "local"], Instance), Srv(Instance, Host, 32931), Address(Host, "192.168.137.86")),
            "a dot inside one label cannot impersonate two service type labels");
        Empty(Packet(Ptr(Type, ["name._adb-tls-connect", "_tcp", "local"]), Srv(["name._adb-tls-connect", "_tcp", "local"], Host, 32931), Address(Host, "192.168.137.86")),
            "PTR target and SRV owner require an exact four-label instance name");
        Empty(Packet(Ptr([.. Type, "evil"], Instance), Srv(Instance, Host, 32931), Address(Host, "192.168.137.86")), "suffix extensions are not local service owners");
        Empty(Packet(Ptr(Type, Instance), Srv(Instance, Host, 0), Address(Host, "192.168.137.86")), "port zero is not usable");
        foreach (var address in new[] { "192.168.1.86", "0.0.0.0", "127.0.0.1", "224.0.0.251", "255.255.255.255", "169.254.1.1", "192.168.137.255", "192.168.137.0" })
            Empty(Packet(Ptr(Type, Instance), Srv(Instance, Host, 32931), Address(Host, address)), "invalid or off-subnet A records cannot become connection endpoints");
        foreach (var source in new[] { "192.168.1.86", "127.0.0.1", "224.0.0.251", "::1" })
        {
            var collector = new MdnsPacketCollector();
            collector.AddPacket(good, Hotspot, source, Now);
            Equal(0, collector.Build(Now).Count, "parser independently validates source address and subnet");
        }
        foreach (var network in new[] { Hotspot with { IsLan = false }, Hotspot with { Mask = "255.0.255.0" }, Hotspot with { Address = "169.254.1.1" } })
        {
            var collector = new MdnsPacketCollector();
            collector.AddPacket(good, network, "192.168.137.86", Now);
            Equal(0, collector.Build(Now).Count, "invalid querying interface cannot supply a discovery scope");
        }
        var depthLimit = new MdnsPacketCollector();
        depthLimit.AddPacket(PointerChainResponse(17), Hotspot, "192.168.137.86", Now);
        Equal(1, depthLimit.Build(Now).Count, "sixteen compression indirections remain bounded and usable");
        Empty(PointerChainResponse(18), "compression depth over sixteen is rejected without recursion");
        Empty(Packet(Ptr(Type, Instance), Srv(Instance, Host, 32931), Address(["Android.local"], "192.168.137.86")), "A owner and SRV target compare complete labels rather than dotted display text");
        Empty(Packet(Ptr(Type, Instance), Srv(Instance, Host, 32931), Address(Host, "192.168.137.86"), new Rr([new string('x', 64)], 99, [], 120)), "reserved label-length bits cannot be treated as a 64-byte label");
        var oversized = new MdnsPacketCollector();
        oversized.AddPacket(new byte[16 * 1024 + 1], Hotspot, "192.168.137.86", Now);
        Equal(true, oversized.IsLimited, "oversized packet marks partial discovery");
        var tooMany = new MdnsPacketCollector();
        tooMany.AddPacket(Packet(Enumerable.Repeat(Address(Host, "192.168.137.86"), 257).ToArray()), Hotspot, "192.168.137.86", Now);
        Equal(true, tooMany.IsLimited, "record counts above 256 are rejected before parsing");
        var bounded = new MdnsPacketCollector();
        var batch = Packet(Enumerable.Repeat(Address(Host, "192.168.137.86"), 256).ToArray());
        for (var i = 0; i < 9; i++) bounded.AddPacket(batch, Hotspot, "192.168.137.86", Now);
        Equal(true, bounded.IsLimited, "the round has a cumulative 2048 record parse budget even for repeated records");
        var multiplied = new MdnsPacketCollector();
        var combinations = new[] { Ptr(Type, Instance) }
            .Concat(Enumerable.Range(0, 40).Select(index => Srv(Instance, Host, (ushort)(30000 + index))))
            .Concat(Enumerable.Range(40, 40).Select(index => Address(Host, $"192.168.137.{index}"))).ToArray();
        multiplied.AddPacket(Packet(combinations), Hotspot, "192.168.137.86", Now);
        var partial = multiplied.Build(Now);
        Equal(1024, partial.Count, "81 records cannot expand past the 1024 unique-service output limit");
        Equal(1024, partial.Distinct().Count(), "the partial result consists of unique complete service tuples");
        Equal(true, multiplied.IsLimited, "the service Cartesian-product limit reports partial discovery immediately");
        return Task.CompletedTask;
    }

    // Sanitized captured-response wire shape: one echoed PTR question, PTR answer,
    // and cache-flush SRV/A additionals. The original phone identifier is not retained.
    private static byte[] CompressedPhoneResponse()
    {
        var bytes = new List<byte> { 0xbe, 0xef, 0x84, 0, 0, 1, 0, 1, 0, 0, 0, 2 };
        bytes.AddRange(Name(Type)); bytes.AddRange([0, 12, 0, 1]);
        bytes.AddRange([0xc0, 12, 0, 12, 0, 1, 0, 0, 0, 120, 0, 18]);
        bytes.Add(15); bytes.AddRange(Encoding.UTF8.GetBytes("adb-phoneID (2)")); bytes.AddRange([0xc0, 12]);
        bytes.AddRange([0xc0, 57, 0, 33, 0x80, 1, 0, 0, 0, 120, 0, 16, 0, 0, 0, 0, 0x80, 0xa3, 7]);
        bytes.AddRange(Encoding.UTF8.GetBytes("Android")); bytes.AddRange([0xc0, 34]);
        bytes.AddRange([0xc0, 93, 0, 1, 0x80, 1, 0, 0, 0, 120, 0, 4, 192, 168, 137, 86]);
        return bytes.ToArray();
    }

    private sealed record Rr(string[] Owner, ushort Type, byte[] Data, uint Ttl, bool Flush = false);
    private static Rr Ptr(string[] owner, string[] target, uint ttl = 120) => new(owner, 12, Name(target), ttl);
    private static Rr Srv(string[] owner, string[] target, ushort port, uint ttl = 120, bool flush = false) =>
        new(owner, 33, new byte[] { 0, 0, 0, 0, (byte)(port >> 8), (byte)port }.Concat(Name(target)).ToArray(), ttl, flush);
    private static Rr Address(string[] owner, string address, uint ttl = 120, bool flush = false) =>
        new(owner, 1, address.Split('.').Select(byte.Parse).ToArray(), ttl, flush);
    private static byte[] Name(string[] labels)
    {
        var result = new List<byte>();
        foreach (var label in labels)
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            result.Add((byte)bytes.Length); result.AddRange(bytes);
        }
        result.Add(0);
        return result.ToArray();
    }
    private static byte[] Packet(params Rr[] records)
    {
        var result = new List<byte> { 0, 0, 0x84, 0, 0, 0, (byte)(records.Length >> 8), (byte)records.Length, 0, 0, 0, 0 };
        foreach (var record in records)
        {
            result.AddRange(Name(record.Owner));
            result.AddRange([(byte)(record.Type >> 8), (byte)record.Type, record.Flush ? (byte)0x80 : (byte)0, 1,
                (byte)(record.Ttl >> 24), (byte)(record.Ttl >> 16), (byte)(record.Ttl >> 8), (byte)record.Ttl,
                (byte)(record.Data.Length >> 8), (byte)record.Data.Length]);
            result.AddRange(record.Data);
        }
        return result.ToArray();
    }
    private static byte[] PointerChainResponse(int questions)
    {
        var result = new List<byte> { 0, 0, 0x84, 0, 0, (byte)questions, 0, 3, 0, 0, 0, 0 };
        var previous = 12;
        for (var index = 0; index < questions; index++)
        {
            var start = result.Count;
            if (index == 0) result.AddRange(Name(Type));
            else result.AddRange([(byte)(0xc0 | (previous >> 8)), (byte)previous]);
            result.AddRange([0, 12, 0, 1]);
            previous = start;
        }
        result.AddRange(Packet(Ptr(Type, Instance), Srv(Instance, Host, 32931), Address(Host, "192.168.137.86"))[12..]);
        return result.ToArray();
    }
    private static void Set16(byte[] bytes, int offset, ushort value)
    {
        bytes[offset] = (byte)(value >> 8); bytes[offset + 1] = (byte)value;
    }
    private static void Empty(byte[] packet, string message)
    {
        var collector = new MdnsPacketCollector();
        collector.AddPacket(packet, Hotspot, "192.168.137.86", Now);
        Equal(0, collector.Build(Now).Count, message);
    }
    private static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{message}: {expected} != {actual}");
    }
}
