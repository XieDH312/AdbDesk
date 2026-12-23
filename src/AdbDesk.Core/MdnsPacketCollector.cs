using System.Globalization;
using System.Text;

namespace AdbDesk.Core;

/// <summary>A bounded cache belonging to one active discovery round, with no network or shared state.</summary>
internal sealed class MdnsPacketCollector
{
    private const int MaximumPacketBytes = 16 * 1024;
    private const int MaximumPacketRecords = 256;
    private const int MaximumRoundRecords = 2048;
    private const int MaximumServices = 1024;
    private const int MaximumFollowUpsPerInterface = 8;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Dictionary<RecordKey, CachedRecord> _records = [];
    private readonly Dictionary<string, HashSet<(string Responder, ushort Type, string Name)>> _asked = [];
    private int _recordsRead;

    internal bool IsLimited { get; private set; }

    internal static byte[] CreateQuery(string serviceType, ushort transactionId)
    {
        if (serviceType is not MdnsServices.ConnectType and not MdnsServices.PairingType and not MdnsServices.LegacyType)
            throw new ArgumentException("Unsupported ADB mDNS service type.", nameof(serviceType));
        return CreateQuestion([.. serviceType.Split('.'), "local"], 12, transactionId);
    }

    private static byte[] CreateQuestion(string[] labels, ushort type, ushort transactionId)
    {
        var bytes = new List<byte> { (byte)(transactionId >> 8), (byte)transactionId, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in labels)
        {
            var encoded = StrictUtf8.GetBytes(label);
            bytes.Add((byte)encoded.Length);
            bytes.AddRange(encoded);
        }
        bytes.AddRange([0, (byte)(type >> 8), (byte)type, 0, 1]);
        return bytes.ToArray();
    }

    internal IReadOnlyList<byte[]> AddPacket(byte[] packet, LocalNetworkAddress network, string responderAddress, DateTimeOffset receivedAt)
    {
        if (packet is null || network is null) return [];
        if (packet.Length > MaximumPacketBytes) { IsLimited = true; return []; }
        if (packet.Length < 12 || !TryNetwork(network, out var local, out var mask) ||
            !TryAddress(responderAddress, out var remote) || !InSubnet(remote, local, mask)) return [];
        var reader = new PacketReader(packet);
        var flags = reader.Read16(2);
        // Responses only: standard opcode, no truncation, and successful response code.
        if ((flags & 0xfa0f) != 0x8000) return [];
        var questions = reader.Read16(4);
        var recordCount = reader.Read16(6) + reader.Read16(8) + reader.Read16(10);
        if (questions > MaximumPacketRecords || recordCount > MaximumPacketRecords || recordCount > MaximumRoundRecords - _recordsRead)
        {
            IsLimited = true;
            return [];
        }
        // Count all parsed RRs, including unknown types and repeated packets, so hostile
        // refreshes cannot evade the round's work budget by reusing the same identity.
        _recordsRead += recordCount;
        var parsed = new List<ResourceRecord>();
        try
        {
            var offset = 12;
            for (var index = 0; index < questions; index++)
            {
                reader.ReadName(ref offset, packet.Length);
                reader.Require(offset, 4, packet.Length);
                offset += 4;
            }
            for (var index = 0; index < recordCount; index++)
            {
                var owner = reader.ReadName(ref offset, packet.Length);
                reader.Require(offset, 10, packet.Length);
                var type = reader.Read16(offset);
                var recordClass = reader.Read16(offset + 2);
                var ttl = reader.Read32(offset + 4);
                var length = reader.Read16(offset + 8);
                offset += 10;
                reader.Require(offset, length, packet.Length);
                var end = offset + length;
                // The high class bit is the mDNS cache-flush bit, not part of IN.
                if ((recordClass & 0x7fff) == 1)
                {
                    if (type == 12)
                    {
                        var target = reader.ReadName(ref offset, end);
                        if (offset != end) throw new InvalidPacketException();
                        parsed.Add(new(owner, type, target, 0, 0, 0, "", ttl, (recordClass & 0x8000) != 0));
                    }
                    else if (type == 33)
                    {
                        reader.Require(offset, 7, end);
                        var priority = reader.Read16(offset);
                        var weight = reader.Read16(offset + 2);
                        var port = reader.Read16(offset + 4);
                        offset += 6;
                        var target = reader.ReadName(ref offset, end);
                        if (offset != end) throw new InvalidPacketException();
                        parsed.Add(new(owner, type, target, priority, weight, port, "", ttl, (recordClass & 0x8000) != 0));
                    }
                    else if (type == 1)
                    {
                        if (length != 4) throw new InvalidPacketException();
                        var address = $"{packet[offset]}.{packet[offset + 1]}.{packet[offset + 2]}.{packet[offset + 3]}";
                        parsed.Add(new(owner, type, null, 0, 0, 0, address, ttl, (recordClass & 0x8000) != 0));
                    }
                }
                offset = end;
            }
            if (offset != packet.Length) throw new InvalidPacketException();
        }
        catch (InvalidPacketException) { return []; }
        catch (DecoderFallbackException) { return []; }

        // Commit only after the complete packet validates: a malformed trailing record
        // must not publish earlier answers or delete a valid identity with a forged goodbye.
        var scope = new ResponseScope(FormatAddress(local), FormatAddress(remote));
        var pending = parsed.Select(record => (Record: record,
            Key: new RecordKey(scope, record.Type, record.Owner.Key, record.Target?.Key ?? "", record.Priority, record.Weight, record.Port, record.Address))).ToArray();
        foreach (var rrset in pending.Where(entry => entry.Record.CacheFlush && entry.Record.Ttl > 0 && entry.Record.Type is 1 or 33)
            .Select(entry => (entry.Record.Type, entry.Record.Owner.Key)).Distinct())
        {
            var incoming = pending.Where(entry => entry.Record.Ttl > 0 && entry.Record.Type == rrset.Type && entry.Record.Owner.Key == rrset.Key)
                .Select(entry => entry.Key).ToHashSet();
            // RFC6762's one-second grace keeps records from a split response intact.
            // Old members not refreshed by this RRset expire shortly; a goodbye still
            // removes only its precise RR, independently of the cache-flush flag.
            var expiresAt = receivedAt <= DateTimeOffset.MaxValue.AddSeconds(-1) ? receivedAt.AddSeconds(1) : DateTimeOffset.MaxValue;
            foreach (var old in _records.Where(entry => entry.Key.Scope == scope && entry.Key.Type == rrset.Type && entry.Key.Owner == rrset.Key &&
                !incoming.Contains(entry.Key) && receivedAt - entry.Value.ReceivedAt >= TimeSpan.FromSeconds(1)).ToArray())
                if (old.Value.ExpiresAt > expiresAt) _records[old.Key] = old.Value with { ExpiresAt = expiresAt };
        }
        foreach (var record in parsed)
        {
            var key = new RecordKey(scope, record.Type, record.Owner.Key, record.Target?.Key ?? "", record.Priority, record.Weight, record.Port, record.Address);
            if (record.Ttl == 0) _records.Remove(key);
            else
            {
                var seconds = Math.Min((long)record.Ttl, (DateTimeOffset.MaxValue - receivedAt).Ticks / TimeSpan.TicksPerSecond);
                _records[key] = new(record, scope, local, mask, receivedAt, receivedAt.AddSeconds(seconds));
            }
        }
        return parsed.Any(record => record.Ttl > 0 && record.Type is 12 or 33) ? FollowUps(scope, receivedAt) : [];
    }

    private IReadOnlyList<byte[]> FollowUps(ResponseScope scope, DateTimeOffset now)
    {
        if (!_asked.TryGetValue(scope.InterfaceAddress, out var asked)) _asked[scope.InterfaceAddress] = asked = [];
        if (asked.Count >= MaximumFollowUpsPerInterface) return [];
        // Only follow a live, validated ADB PTR. A common host name like Android.local
        // seen on another phone cannot satisfy or suppress this phone's question.
        var live = _records.Values.Where(record => record.Scope == scope && record.ExpiresAt > now).ToArray();
        var services = live.Where(record => record.Record.Type == 33).ToLookup(record => record.Record.Owner.Key);
        var hosts = live.Where(UsableAddress).Select(record => record.Record.Owner.Key).ToHashSet();
        var queries = new List<byte[]>();
        foreach (var (_, instance, _) in Advertisements(live))
        {
            if (!services.Contains(instance.Key)) Ask(instance, 33);
            foreach (var service in services[instance.Key])
            {
                if (service.Record.Port != 0 && service.Record.Target is { Labels.Length: >= 2 } host &&
                    AsciiEqual(host.Labels[^1], "local") && !hosts.Contains(host.Key))
                    Ask(host, 1);
                if (asked.Count == MaximumFollowUpsPerInterface) break;
            }
            if (asked.Count == MaximumFollowUpsPerInterface) break;
        }
        return queries;

        void Ask(DnsName name, ushort type)
        {
            if (asked.Add((scope.ResponderAddress, type, name.Key)))
                queries.Add(CreateQuestion(name.Labels, type, (ushort)Random.Shared.Next(ushort.MaxValue + 1)));
        }
    }

    private static IEnumerable<(ResponseScope Scope, DnsName Instance, string Type)> Advertisements(IEnumerable<CachedRecord> records)
    {
        foreach (var pointer in records)
            if (pointer.Record.Type == 12 && TryServiceType(pointer.Record.Owner, out var type) &&
                pointer.Record.Target is { } instance && TryInstance(instance, out var instanceType) && type == instanceType)
                yield return (pointer.Scope, instance, type);
    }

    private static bool UsableAddress(CachedRecord record) =>
        record.Record.Type == 1 && TryAddress(record.Record.Address, out var remote) && InSubnet(remote, record.Local, record.Mask);

    internal IReadOnlyList<MdnsService> Build(DateTimeOffset now)
    {
        foreach (var key in _records.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
            _records.Remove(key);
        var result = new List<MdnsService>();
        var seen = new HashSet<MdnsService>();
        // A scoped lookup is essential: multiple phones commonly advertise Android.local.
        var services = _records.Values.Where(record => record.Record.Type == 33)
            .DistinctBy(record => (record.Scope, record.Record.Owner.Key, record.Record.Target?.Key, record.Record.Port))
            .ToLookup(record => (record.Scope, record.Record.Owner.Key));
        // Reject unusable A records once before joining with SRV ports; invalid
        // records must not multiply parsing work while producing no services.
        var addresses = _records.Values.Where(UsableAddress)
            .ToLookup(record => (record.Scope, record.Record.Owner.Key));
        foreach (var (scope, instance, type) in Advertisements(_records.Values))
        {
            foreach (var service in services[(scope, instance.Key)])
            {
                if (service.Record.Port == 0 || service.Record.Target is not { Labels.Length: > 0 } host) continue;
                foreach (var address in addresses[(scope, host.Key)])
                {
                    var entry = new MdnsService(instance.Labels[0], type, $"{address.Record.Address}:{service.Record.Port.ToString(CultureInfo.InvariantCulture)}");
                    if (seen.Add(entry))
                    {
                        // A small RR set can otherwise expand into an unbounded-looking
                        // PTR/SRV/A Cartesian product after the socket deadline has passed.
                        if (result.Count >= MaximumServices) { IsLimited = true; return result; }
                        result.Add(entry);
                    }
                }
            }
        }
        return result;
    }

    private static bool TryServiceType(DnsName name, out string type)
    {
        type = "";
        if (name.Labels.Length != 3 || !AsciiEqual(name.Labels[1], "_tcp") || !AsciiEqual(name.Labels[2], "local")) return false;
        type = AsciiLower(name.Labels[0]) switch
        {
            "_adb-tls-connect" => MdnsServices.ConnectType,
            "_adb-tls-pairing" => MdnsServices.PairingType,
            "_adb" => MdnsServices.LegacyType,
            _ => ""
        };
        return type.Length > 0;
    }

    private static bool TryInstance(DnsName name, out string type)
    {
        type = "";
        return name.Labels.Length == 4 && MdnsServices.IsValidName(name.Labels[0]) &&
            TryServiceType(new DnsName(name.Labels[1..]), out type);
    }

    private static bool TryNetwork(LocalNetworkAddress network, out uint local, out uint mask)
    {
        local = mask = 0;
        if (!network.IsLan || !TryAddress(network.Address, out local) || !TryIpv4(network.Mask, out mask)) return false;
        var inverse = ~mask;
        return mask != 0 && (inverse & (inverse + 1)) == 0 && InSubnet(local, local, mask);
    }

    private static bool TryAddress(string? text, out uint address)
    {
        address = 0;
        if (!TryIpv4(text, out address)) return false;
        var first = address >> 24;
        return first is > 0 and < 224 && first != 127 && (address & 0xffff0000) != 0xa9fe0000;
    }

    private static bool TryIpv4(string? text, out uint address)
    {
        address = 0;
        var parts = text?.Split('.');
        if (parts is not { Length: 4 }) return false;
        foreach (var part in parts)
        {
            if (!byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return false;
            address = (address << 8) | value;
        }
        return true;
    }

    private static bool InSubnet(uint address, uint local, uint mask)
    {
        if ((address & mask) != (local & mask)) return false;
        var hostMask = ~mask;
        // /31 and /32 have no directed network/broadcast endpoint to exclude.
        return hostMask <= 1 || ((address & hostMask) != 0 && (address & hostMask) != hostMask);
    }

    private static string FormatAddress(uint address) => $"{address >> 24}.{(address >> 16) & 255}.{(address >> 8) & 255}.{address & 255}";
    private static string AsciiLower(string text) => string.Concat(text.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c));
    private static bool AsciiEqual(string left, string right) => AsciiLower(left) == right;
    private sealed class DnsName(string[] labels)
    {
        internal string[] Labels { get; } = labels;
        // Length-prefix every label; literal dots or separators inside a label cannot
        // alias a different DNS name. Only ASCII case is folded as DNS requires.
        internal string Key { get; } = string.Concat(labels.Select(label => label.Length.ToString(CultureInfo.InvariantCulture) + ":" + AsciiLower(label)));
    }
    private readonly record struct ResponseScope(string InterfaceAddress, string ResponderAddress);
    private readonly record struct RecordKey(ResponseScope Scope, ushort Type, string Owner, string Target, ushort Priority, ushort Weight, ushort Port, string Address);
    private sealed record ResourceRecord(DnsName Owner, ushort Type, DnsName? Target, ushort Priority, ushort Weight, ushort Port, string Address, uint Ttl, bool CacheFlush);
    private sealed record CachedRecord(ResourceRecord Record, ResponseScope Scope, uint Local, uint Mask, DateTimeOffset ReceivedAt, DateTimeOffset ExpiresAt);
    private sealed class InvalidPacketException : Exception { }

    private sealed class PacketReader(byte[] packet)
    {
        private readonly HashSet<int> _nameOffsets = [];

        internal ushort Read16(int offset) => (ushort)((packet[offset] << 8) | packet[offset + 1]);
        internal uint Read32(int offset) => ((uint)Read16(offset) << 16) | Read16(offset + 2);
        internal void Require(int offset, int length, int end)
        {
            if (offset < 0 || length < 0 || end > packet.Length || offset > end - length) throw new InvalidPacketException();
        }

        internal DnsName ReadName(ref int offset, int end)
        {
            var labels = new List<string>();
            var learnedOffsets = new List<int>();
            var visited = new HashSet<int>();
            var cursor = offset;
            var limit = end;
            var consumed = -1;
            var wireBytes = 1;
            var depth = 0;
            while (true)
            {
                Require(cursor, 1, limit);
                if (!visited.Add(cursor)) throw new InvalidPacketException();
                var start = cursor;
                var length = packet[cursor++];
                learnedOffsets.Add(start);
                if ((length & 0xc0) == 0xc0)
                {
                    Require(cursor, 1, limit);
                    var target = ((length & 0x3f) << 8) | packet[cursor++];
                    // RFC1035 compression points to a prior name occurrence. Requiring
                    // a known label boundary also prevents pointers into TTL/RDATA bytes.
                    if (target >= start || !_nameOffsets.Contains(target) || ++depth > 16) throw new InvalidPacketException();
                    if (consumed < 0) consumed = cursor;
                    cursor = target;
                    limit = packet.Length;
                    continue;
                }
                if ((length & 0xc0) != 0) throw new InvalidPacketException();
                if (length == 0)
                {
                    offset = consumed < 0 ? cursor : consumed;
                    foreach (var boundary in learnedOffsets) _nameOffsets.Add(boundary);
                    return new DnsName(labels.ToArray());
                }
                Require(cursor, length, limit);
                wireBytes += length + 1;
                if (wireBytes > 255 || labels.Count >= 127) throw new InvalidPacketException();
                var label = StrictUtf8.GetString(packet, cursor, length);
                if (!MdnsServices.IsValidName(label)) throw new InvalidPacketException();
                labels.Add(label);
                cursor += length;
            }
        }
    }
}
