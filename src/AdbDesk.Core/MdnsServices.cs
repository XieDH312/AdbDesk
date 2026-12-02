using System.Globalization;
using System.Text;

namespace AdbDesk.Core;

internal sealed record MdnsService(string Name, string Type, string Endpoint);

internal static class MdnsServices
{
    public const string PairingType = "_adb-tls-pairing._tcp";
    public const string ConnectType = "_adb-tls-connect._tcp";
    public const string LegacyType = "_adb._tcp";

    public static IReadOnlyList<MdnsService> Parse(string output)
    {
        var services = new List<MdnsService>();
        var seen = new HashSet<MdnsService>();
        using var reader = new StringReader(output ?? string.Empty);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || !TryNormalizeEndpoint(fields[^1], out var endpoint)) continue;
            var type = fields[^2].TrimEnd('.');
            if (type is not PairingType and not ConnectType and not LegacyType) continue;
            // The last two tokens are the service type and endpoint. Preserve all
            // text before them, including internal spaces and collision suffixes.
            var endpointStart = line.TrimEnd().Length - fields[^1].Length;
            var typeEnd = endpointStart;
            while (typeEnd > 0 && char.IsWhiteSpace(line[typeEnd - 1])) typeEnd--;
            var typeStart = typeEnd - fields[^2].Length;
            var name = line[..typeStart].Trim().TrimEnd('.');
            if (!IsValidName(name)) continue;
            var service = new MdnsService(name, type, endpoint);
            if (seen.Add(service)) services.Add(service);
        }
        return services;
    }

    internal static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255) return false;
        try { _ = new UTF8Encoding(false, true).GetByteCount(name); }
        catch (EncoderFallbackException) { return false; }
        foreach (var rune in name.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate) return false;
        return true;
    }

    internal static IReadOnlyList<string> FindCandidates(string output, string name, string type, IReadOnlyList<LocalNetworkAddress> localAddresses) =>
        Parse(output).Where(service => service.Name == name && service.Type == type)
            .Select(service => service.Endpoint).Distinct(StringComparer.Ordinal)
            .OrderByDescending(endpoint => LocalNetwork.Compare(endpoint, localAddresses) == SubnetMatch.SameSubnet).ToArray();

    public static bool TryNormalizeEndpoint(string value, out string endpoint)
    {
        endpoint = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        var separator = trimmed.LastIndexOf(':');
        if (separator <= 0 || separator == trimmed.Length - 1 || trimmed[..separator].Contains(':')) return false;
        var addressParts = trimmed[..separator].Split('.');
        if (addressParts.Length != 4) return false;
        var normalizedAddressParts = new string[4];
        for (var index = 0; index < addressParts.Length; index++)
        {
            if (!byte.TryParse(addressParts[index], NumberStyles.None, CultureInfo.InvariantCulture, out var addressPart))
                return false;
            normalizedAddressParts[index] = addressPart.ToString(CultureInfo.InvariantCulture);
        }
        if (!int.TryParse(trimmed[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is <= 0 or > 65535) return false;
        endpoint = $"{string.Join('.', normalizedAddressParts)}:{port}";
        return true;
    }

    public static string GetHost(string normalizedEndpoint) =>
        normalizedEndpoint[..normalizedEndpoint.LastIndexOf(':')];
}
