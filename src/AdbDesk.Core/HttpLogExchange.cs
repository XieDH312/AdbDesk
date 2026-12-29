using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AdbDesk.Core;

/// <summary>Immutable snapshot shared by live logcat and Android Studio HTTP JSON imports.</summary>
public sealed class HttpLogExchange
{
    private static readonly JsonDocumentOptions ReadOptions = new() { AllowDuplicateProperties = false, MaxDepth = 64 };
    private static readonly JsonSerializerOptions SnapshotOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Regex Clock = new(@"\d{2}:\d{2}:\d{2}(?:\.\d+)?", RegexOptions.NonBacktracking);
    private readonly JsonElement _json;
    private readonly string _search;

    public string Id { get; }
    public string ProfileId { get; }
    public string Time { get; }
    public string Method { get; }
    public string Url { get; }
    public string Path { get; }
    public string Host { get; }
    public string Status { get; }
    public string RequestId { get; }
    public string DetailSummary { get; }
    public string Warning { get; }
    public int? DurationMs { get; }
    public bool IsError { get; }
    public long LineNumber { get; }
    public int Size { get; }

    public HttpLogExchange(JsonObject json, long lineNumber = 0)
        : this(JsonSerializer.SerializeToElement(json, SnapshotOptions), lineNumber) { }

    public static IReadOnlyList<HttpLogExchange> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 8 * 1024 * 1024)
            throw new InvalidDataException("请选择非空的 HTTP JSON，最多 8 Mi 个字符。");
        try
        {
            // JsonDocument decodes escaped strings lazily. Reject broken surrogate pairs before
            // they can throw while formatting a selected row, and cap very dense arrays.
            var utf8 = Encoding.UTF8.GetBytes(json);
            var reader = new Utf8JsonReader(utf8);
            var tokens = 0;
            while (reader.Read())
            {
                if (++tokens > 500_000) throw new InvalidDataException("JSON 元素过多，请分批导入。");
                if (reader.ValueIsEscaped) _ = reader.GetString();
            }
            using var document = JsonDocument.Parse(utf8, ReadOptions);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object) return [new(root.Clone(), 0)];
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() is < 1 or > 200)
                throw new InvalidDataException("请选择一条 HTTP 记录或包含 1 至 200 条记录的 JSON 数组。");
            return root.EnumerateArray().Select(entry => new HttpLogExchange(entry.Clone(), 0)).ToArray();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException("无法读取 HTTP JSON，请检查格式、重复字段和嵌套深度。", ex);
        }
    }

    private HttpLogExchange(JsonElement json, long lineNumber)
    {
        var request = Field(json, "request");
        var response = Field(json, "response");
        var error = Field(json, "error");
        var details = new List<string>();
        if ((Number(request, "attempt") ?? Number(response, "attempt") ?? Number(error, "attempt")) is int attempt)
            details.Add($"第 {attempt} 次尝试");
        var incomplete = false;
        foreach (var (key, label) in new[] { ("requestParts", "请求分片"), ("responseParts", "响应分片"), ("failureParts", "异常分片") })
        {
            if (Text(json, key)?.Split('/') is not [var part, var total] ||
                !int.TryParse(part, out var count) || !int.TryParse(total, out var expected) || expected <= 0 || count < 0) continue;
            details.Add($"{label} {count}/{expected}");
            incomplete |= count < expected;
        }
        DetailSummary = string.Join(" · ", details);
        // At shutdown even the first phase can still be missing some logcat fragments.
        var exchangeId = Text(json, "exchangeId");
        if ((!Exists(request) && !Exists(response) && !Exists(error) && !(incomplete && exchangeId is not null)) ||
            new[] { request, response, error }.Any(x => Exists(x) && x.ValueKind != JsonValueKind.Object))
            throw new InvalidDataException("HTTP 记录应包含 request、response 或 error 对象。");

        _json = json;
        LineNumber = lineNumber;
        Size = json.GetRawText().Length;
        Id = exchangeId ?? Guid.NewGuid().ToString("N");
        ProfileId = Text(json, "profileId") ?? "";
        var clock = Clock.Match(Text(request, "loggedAt") ?? Text(response, "loggedAt") ??
                                Text(error, "loggedAt") ?? Text(json, "capturedAt") ?? "");
        Time = clock.Success ? clock.Value : "—";
        Method = Text(request, "method") ?? "—";
        var route = Text(json, "route");
        Url = Text(request, "url") ?? Text(response, "url") ?? Text(error, "url") ?? route ?? "—";
        Host = HttpUri(Url)?.Host ?? "";
        var target = route ?? Url;
        Path = HttpUri(target)?.AbsolutePath ?? target.Split(['?', '#'], 2)[0];
        var httpId = Text(json, "httpId");
        RequestId = Text(request, "requestId") ?? Text(response, "requestId") ?? Text(error, "requestId") ??
                    HeaderId(request) ?? HeaderId(response) ?? httpId ?? exchangeId ?? "";
        var status = Number(response, "status");
        Status = status?.ToString() ?? (Exists(error) ? "异常" : !Exists(response) ? "未响应" : "—");
        DurationMs = Number(response, "durationMs") ?? Number(error, "durationMs");
        IsError = Exists(error) || status >= 400;

        var notes = new List<string>();
        if (!Exists(request) || (!Exists(response) && !Exists(error)) || incomplete)
            notes.Add("记录不完整");
        if (Text(json, "correlationConfidence") is "fallback" or "unmatched") notes.Add("关联待核实");
        if (Exists(error)) notes.Add(Text(error, "type") ?? "请求异常");
        if (Field(json, "parseWarnings") is { ValueKind: JsonValueKind.Array } warnings && warnings.GetArrayLength() > 0)
            notes.Add("解析提示见完整 JSON");
        Warning = string.Join(" · ", notes);
        _search = string.Join('\t', Method, Url, Path, Host, Status, RequestId, httpId, ProfileId);
    }

    public bool Matches(string keyword) =>
        string.IsNullOrWhiteSpace(keyword) || _search.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase);

    private static JsonElement Field(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;
    private static bool Exists(JsonElement value) => value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    private static string? Text(JsonElement parent, string name)
    {
        var field = Field(parent, name);
        return field.ValueKind is JsonValueKind.Number or JsonValueKind.String && field.ToString().Trim() is { Length: > 0 } text
            ? text : null;
    }
    private static int? Number(JsonElement parent, string name) =>
        int.TryParse(Text(parent, name), out var n) && n >= 0 ? n : null;
    private static string? HeaderId(JsonElement phase)
    {
        var headers = Field(phase, "headers");
        if (headers.ValueKind == JsonValueKind.Object)
            foreach (var header in headers.EnumerateObject())
            {
                if (!header.Name.Equals("X-Request-ID", StringComparison.OrdinalIgnoreCase)) continue;
                var value = header.Value;
                if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0) value = value[0];
                if (value.ValueKind == JsonValueKind.String) return value.GetString();
            }
        return null;
    }

    /// <summary>Display, clipboard and exports use the same original values.</summary>
    public string Format(string section)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions
        {
            Indented = Size <= 1024 * 1024,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        var request = Field(_json, "request");
        var response = Field(_json, "response");
        var error = Field(_json, "error");
        switch (section)
        {
            case "request":
                WritePhase(writer, request, true);
                break;
            case "response" when Exists(error):
                writer.WriteStartObject();
                if (Exists(response)) { writer.WritePropertyName("response"); WritePhase(writer, response, false); }
                writer.WritePropertyName("error");
                WriteFields(writer, error, ["type", "message", "stackTrace", "raw"]);
                writer.WriteEndObject();
                break;
            case "response":
                WritePhase(writer, response, false);
                break;
            case "headers":
                writer.WriteStartObject();
                foreach (var name in new[] { "request", "response", "error" })
                {
                    var phase = Field(_json, name);
                    if (!Exists(phase)) continue;
                    writer.WritePropertyName(name);
                    var headers = Field(phase, "headers");
                    if (!Exists(headers)) headers = Field(phase, "headersRaw");
                    if (headers.ValueKind == JsonValueKind.Undefined) writer.WriteNullValue();
                    else headers.WriteTo(writer);
                }
                writer.WriteEndObject();
                break;
            case "json":
                _json.WriteTo(writer);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(section));
        }
        writer.Flush();
        return Encoding.UTF8.GetString(bytes.WrittenSpan);
    }

    private static void WritePhase(Utf8JsonWriter writer, JsonElement phase, bool request)
    {
        if (!Exists(phase)) { writer.WriteNullValue(); return; }
        if (request && Exists(Field(phase, "query")))
            WriteFields(writer, phase, ["query", "body", "bodyRaw"]);
        else if (phase.TryGetProperty("body", out var body))
            body.WriteTo(writer);
        else if (request)
            WriteFields(writer, phase, ["method", "url", "bodyRaw"]);
        else
            WriteFields(writer, phase, ["status", "statusMessage", "code", "msg", "bodyRaw"]);
    }

    private static void WriteFields(Utf8JsonWriter writer, JsonElement phase, ReadOnlySpan<string> fields)
    {
        writer.WriteStartObject();
        foreach (var key in fields)
        {
            if (!phase.TryGetProperty(key, out var value)) continue;
            writer.WritePropertyName(key);
            value.WriteTo(writer);
        }
        writer.WriteEndObject();
    }

    private static Uri? HttpUri(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
}
