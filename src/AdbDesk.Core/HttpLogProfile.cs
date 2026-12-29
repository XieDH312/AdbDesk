using System.Text.Json;
using System.Text.RegularExpressions;

namespace AdbDesk.Core;

/// <summary>Read-only subset of ZapiHttp Capture schema v1. Imported paths and commands are never used.</summary>
public sealed class HttpLogProfile
{
    private const string Levels = "VDIWEF";
    private readonly Dictionary<string, char> _tags = new(StringComparer.Ordinal);
    private readonly string[] _routePrefixes;
    public string Id { get; }
    public string DisplayName { get; }
    public string ParserType { get; }
    public bool PackageFilter { get; }
    public IReadOnlyList<string> PackageNames { get; }
    public int TimeoutMs { get; }
    public int MaxActiveExchanges { get; }
    public int MaxRecentExchanges { get; }
    public int MaxRecentCharacters { get; }
    public string TagSummary => string.Join(" · ", _tags.Select(pair => $"{pair.Key}:{pair.Value}"));
    internal sealed record LegacyRules(Regex RequestStart, Regex Snapshot, Regex ResponseStart, Regex Terminator, string Method);
    internal LegacyRules? Legacy { get; }
    public override string ToString() => DisplayName;

    public bool Accepts(string tag, char level) =>
        _tags.TryGetValue(tag, out var minimum) && minimum != 'S' && Levels.IndexOf(level) >= Levels.IndexOf(minimum);

    public static HttpLogProfile Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 65536)
            throw new InvalidDataException("接口配置不能为空或超过 65,536 个字符。");
        try
        {
            using var document = JsonDocument.Parse(json, new() { MaxDepth = 16, AllowDuplicateProperties = false });
            return new(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or
                                   InvalidOperationException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("无法读取接口配置，请检查 JSON、必填字段及正则表达式。", ex);
        }
    }

    private HttpLogProfile(JsonElement root)
    {
        Require(root.GetProperty("schemaVersion").GetInt32() == 1, "schemaVersion");
        Id = Required(root, "id", 64);
        Require(Regex.IsMatch(Id, @"\A[a-z][a-z0-9-]*\z"), "id");
        DisplayName = Required(root, "displayName", 128);
        PackageNames = Array.AsReadOnly(ReadList(root, "packageNames", @"\A[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+\z"));
        var capture = root.GetProperty("capture");
        PackageFilter = capture.GetProperty("packageFilter").GetBoolean();
        Require(!PackageFilter || PackageNames.Count > 0, "packageNames");
        _ = Number(capture, "pidRefreshMs", 5000, 60000); // AdbDesk uses the device's --uid filter.
        var tags = capture.GetProperty("tags");
        Require(tags.GetArrayLength() is >= 1 and <= 16, "capture.tags");
        foreach (var tag in tags.EnumerateArray())
        {
            var name = Required(tag, "name", 128);
            var level = Required(tag, "minLevel", 1)[0];
            Require(Regex.IsMatch(name, @"\A[A-Za-z0-9_.-]+\z") &&
                    (level == 'S' || Levels.Contains(level)) && _tags.TryAdd(name, level), "capture.tags");
        }

        var limits = root.GetProperty("limits");
        MaxActiveExchanges = Number(limits, "maxActiveExchanges", 1, 1000);
        MaxRecentExchanges = Number(limits, "maxRecentExchanges", 1, 1000);
        MaxRecentCharacters = Number(limits, "maxRecentCharacters", 1024, 16 * 1024 * 1024);
        var correlation = root.GetProperty("correlation");
        TimeoutMs = Number(correlation, "timeoutMs", 1000, 300000);
        _routePrefixes = ReadList(correlation, "routeStripPrefixes", @"\A/[^\p{Cc}]{0,127}\z");
        var parser = root.GetProperty("parser");
        ParserType = Required(parser, "type", 32);
        var strategy = Required(correlation, "strategy", 32);
        if (ParserType == "structured-envelope" && strategy == "request-id") return;
        Require(ParserType == "legacy-sequence" && strategy == "route-pid-fifo", "parser.type / correlation.strategy");
        var continuation = parser.GetProperty("continuation");
        Require(continuation.GetProperty("samePid").GetBoolean() && continuation.GetProperty("sameTid").GetBoolean() &&
                continuation.GetProperty("sameTag").GetBoolean(), "parser.continuation");
        var method = Required(parser.GetProperty("defaults"), "method", 7);
        Require(method is "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS", "parser.defaults.method");
        Legacy = new(Pattern(Required(parser.GetProperty("requestStart"), "pattern", 1024), "url"),
                     Pattern(Required(parser.GetProperty("requestSnapshot"), "pattern", 1024), "body"),
                     Pattern(Required(parser.GetProperty("responseStart"), "pattern", 1024), "route", "body"),
                     Pattern(Required(continuation, "terminatorPattern", 1024)), method);
    }

    private static string Required(JsonElement parent, string key, int max)
    {
        var value = parent.GetProperty(key).GetString() ?? "";
        Require(!string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl), key);
        return value;
    }

    private static int Number(JsonElement parent, string key, int min, int max)
    {
        var value = parent.GetProperty(key).GetInt32();
        Require(value >= min && value <= max, key);
        return value;
    }

    private static string[] ReadList(JsonElement root, string key, string pattern)
    {
        var array = root.GetProperty(key);
        Require(array.GetArrayLength() <= 16, key);
        var values = array.EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
        Require(values.All(value => Regex.IsMatch(value, pattern)), key);
        return values;
    }

    private static void Require(bool condition, string field)
    {
        if (!condition) throw new InvalidDataException($"接口配置字段不受支持或超出范围：{field}");
    }

    private static Regex Pattern(string pattern, params string[] requiredGroups)
    {
        Require(!Regex.IsMatch(pattern, @"\)[*+{]|\\[1-9]"), "pattern");
        var regex = new Regex(pattern.Replace("(?P<", "(?<"), RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));
        var groups = regex.GetGroupNames();
        Require(groups.All(g => int.TryParse(g, out _) || g is "url" or "route" or "body" or "method" or "status" or
            "duration" or "part" or "total" or "requestId" or "errorType" or "errorMessage") &&
            requiredGroups.All(groups.Contains), "pattern 命名捕获组");
        return regex;
    }

    // Legacy requests can log a complete URL while responses log only "detail?x=...".
    internal string NormalizeRoute(string value)
    {
        var path = value.Trim();
        if (path.Contains("://") && Uri.TryCreate(path, UriKind.Absolute, out var uri)) path = uri.AbsolutePath;
        var suffix = path.IndexOfAny(['?', '#']);
        if (suffix >= 0) path = path[..suffix];
        if (!path.StartsWith('/')) path = "/" + path;
        foreach (var prefix in _routePrefixes)
        {
            if (path == prefix) return "/";
            if (path.StartsWith(prefix + "/", StringComparison.Ordinal)) return path[prefix.Length..];
        }
        return path;
    }

    public static IReadOnlyList<HttpLogProfile> BuiltIns { get; } = Array.AsReadOnly(new[]
    {
        Parse("""
            {"schemaVersion":1,"id":"aibrowser","displayName":"AiBrowser HTTP","packageNames":["com.aibrowser.android"],
             "capture":{"tags":[{"name":"AiBrowserHttp","minLevel":"D"}],"packageFilter":true,"pidRefreshMs":5000},
             "parser":{"type":"structured-envelope"},
             "correlation":{"strategy":"request-id","routeStripPrefixes":[],"timeoutMs":60000},
             "limits":{"maxActiveExchanges":200,"maxRecentExchanges":200,"maxRecentCharacters":8388608}}
            """),
        Parse("""
            {"schemaVersion":1,"id":"zapi","displayName":"Zapi HTTP","packageNames":[],
             "capture":{"tags":[{"name":"ZapiHttp","minLevel":"V"}],"packageFilter":false,"pidRefreshMs":5000},
             "parser":{"type":"structured-envelope"},
             "correlation":{"strategy":"request-id","routeStripPrefixes":[],"timeoutMs":60000},
             "limits":{"maxActiveExchanges":200,"maxRecentExchanges":200,"maxRecentCharacters":8388608}}
            """),
        Parse("""
            {"schemaVersion":1,"id":"playmods","displayName":"PlayMods Legacy","packageNames":["net.pro.playmods"],
             "capture":{"tags":[{"name":"Logger","minLevel":"I"}],"packageFilter":true,"pidRefreshMs":5000},
             "parser":{"type":"legacy-sequence",
               "requestStart":{"pattern":"^HttpClientInst\\s*,\\s*send_url\\s*=\\s*(?<url>\\S+)"},
               "requestSnapshot":{"pattern":"^HttpClientInst\\s*,\\s*(?<body>\\{.*)"},
               "responseStart":{"pattern":"^onRequestSuccess\\s*,\\s*(?<route>[^,]+)\\s*,\\s*(?<body>.*)"},
               "continuation":{"samePid":true,"sameTid":true,"sameTag":true,"terminatorPattern":"\\s,\\s*$"},
               "defaults":{"method":"POST"}},
             "correlation":{"strategy":"route-pid-fifo","routeStripPrefixes":["/app"],"timeoutMs":60000},
             "limits":{"maxActiveExchanges":200,"maxRecentExchanges":200,"maxRecentCharacters":8388608}}
            """)
    });
}
