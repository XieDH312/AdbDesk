using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AdbDesk.Core;

/// <summary>One parser per device, capture and profile. The caller supplies complete logcat records.</summary>
public sealed class StructuredHttpParser(HttpLogProfile profile, string device, Action<JsonObject, long> publish)
{
    private static readonly Regex Envelope = new(@"\[HTTP#([0-9]+)]\[([^]]*)]\[(REQUEST|RESPONSE|RESPONSE_FAILED)]\[([0-9]+)/([0-9]+)]",
        RegexOptions.NonBacktracking);
    private readonly Cache _active = new();
    private readonly Cache _recent = new();
    private readonly record struct Key(int Id, string Route, int Pid);

    public void Accept(HttpLogRecord record)
    {
        if (!profile.Accepts(record.Tag, record.Level)) return;
        var now = Environment.TickCount64;
        while (_active.Oldest is { } stale && now - stale.Updated >= profile.TimeoutMs)
            Publish(_active.Take(stale.Key)!, "等待日志分片或响应超时。");
        while (_recent.Oldest is { } old && now - old.Updated >= profile.TimeoutMs) _recent.Take(old.Key);

        var match = Envelope.Match(record.Message);
        if (!match.Success || !int.TryParse(match.Groups[1].ValueSpan, out var id) ||
            !int.TryParse(match.Groups[4].ValueSpan, out var index) || !int.TryParse(match.Groups[5].ValueSpan, out var total) ||
            index < 1 || total > 10_000 || index > total) return;

        var key = new Key(id, match.Groups[2].Value, record.Pid);
        var kind = match.Groups[3].Value;
        var offset = match.Index + match.Length;
        // AppLogger inserts exactly one space. The next character may belong to a split JSON string.
        if (offset < record.Message.Length && record.Message[offset] == ' ') offset++;
        var payload = record.Message[offset..];
        var exchange = _active.Take(key);
        if (kind == "REQUEST" && index == 1) _recent.Take(key);
        // The application can log an HTTP response followed by a business or transport exception.
        if (kind == "RESPONSE_FAILED") exchange ??= _recent.Take(key);
        if (exchange is not null && index == 1 &&
            ((kind == "REQUEST" && (exchange.Response.Total > 0 || exchange.Failure.Total > 0)) ||
             (exchange.For(kind).Parts.TryGetValue(1, out var first) && first != payload)))
        {
            if (!exchange.Finished) Publish(exchange, "HTTP 编号已复用，原记录不完整。");
            exchange = null;
        }
        exchange ??= new Exchange(key, record.LineNumber, $"{profile.Id}:{key.Pid}:{id}:{Guid.NewGuid():N}");
        exchange.Updated = now;
        var phase = exchange.For(kind);
        var duplicate = phase.Parts.TryGetValue(index, out var previous);
        if ((phase.Total != 0 && phase.Total != total) || (duplicate && previous != payload))
        {
            Publish(exchange, "分片内容或总数冲突，已停止合并。");
            return;
        }
        if (!duplicate)
        {
            // Charge even empty parts against the budget. Keep only the first part's metadata.
            exchange.Size += Math.Max(32, payload.Length);
            if (exchange.Size > 16 * 1024 * 1024)
            {
                Publish(exchange, "接口内容超出解析上限，请查看原始日志。");
                return;
            }
            phase.Total = total;
            phase.Parts.Add(index, payload);
            if (index == 1) phase.Record = record with { Message = "" };
            if (phase.Complete) Publish(exchange);
        }
        if (exchange.Finished)
        {
            _recent.Put(exchange);
            while (_recent.Count > profile.MaxRecentExchanges || _recent.Size > profile.MaxRecentCharacters)
                _recent.Take(_recent.Oldest!.Key);
        }
        else
        {
            _active.Put(exchange);
            while (_active.Count > profile.MaxActiveExchanges || _active.Size > 32 * 1024 * 1024)
                Publish(_active.Take(_active.Oldest!.Key)!, "未完成的请求超过缓存上限。");
        }
    }

    public void Complete()
    {
        while (_active.Oldest is { } pending)
            Publish(_active.Take(pending.Key)!, "采集结束，未收到完整响应。");
        _recent.Clear();
    }

    private sealed class Cache
    {
        private readonly Dictionary<Key, LinkedListNode<Exchange>> _entries = new();
        private readonly LinkedList<Exchange> _order = new();
        public Exchange? Oldest => _order.First?.Value;
        public int Count => _entries.Count;
        public long Size { get; private set; }
        public void Put(Exchange item)
        {
            Take(item.Key);
            _entries.Add(item.Key, _order.AddLast(item));
            Size += item.Size;
        }
        public Exchange? Take(Key key)
        {
            if (!_entries.Remove(key, out var node)) return null;
            _order.Remove(node);
            Size -= node.Value.Size;
            return node.Value;
        }
        public void Clear() { _entries.Clear(); _order.Clear(); Size = 0; }
    }

    private sealed class Exchange(Key key, long line, string identity)
    {
        public readonly Key Key = key;
        public readonly long Line = line;
        public readonly string Identity = identity;
        public readonly string CapturedAt = DateTime.UtcNow.ToString("O");
        public long Updated, Size = key.Route.Length;
        public readonly Phase Request = new(), Response = new(), Failure = new();
        public Phase For(string kind) => kind switch { "REQUEST" => Request, "RESPONSE" => Response, _ => Failure };
        public bool Finished => Failure.Total > 0 ? Failure.Complete : Response.Complete;
    }

    private sealed class Phase
    {
        public readonly Dictionary<int, string> Parts = new();
        public HttpLogRecord? Record;
        public int Total;
        public bool Complete => Total > 0 && Parts.Count == Total;
        public string Progress => $"{Parts.Count}/{Total}";
        public string Join() => Total == 1 ? Parts[1] : string.Concat(Enumerable.Range(1, Total).Select(n => Parts[n]));
    }

    private void Publish(Exchange item, string? warning = null)
    {
        var result = new JsonObject
        {
            ["capturedAt"] = item.CapturedAt, ["exportedAt"] = DateTime.UtcNow.ToString("O"),
            ["profileId"] = profile.Id, ["exchangeId"] = item.Identity, ["httpId"] = item.Key.Id,
            ["correlationConfidence"] = "request-id", ["route"] = item.Key.Route,
            ["requestParts"] = item.Request.Progress, ["responseParts"] = item.Response.Progress
        };
        if (!string.IsNullOrWhiteSpace(device)) result["device"] = device;
        if (warning is not null) result["parseWarnings"] = new JsonArray(warning);
        if (item.Failure.Total > 0) result["failureParts"] = item.Failure.Progress;
        if (item.Request.Complete) result["request"] = ReadPhase(item.Request, "request");
        if (item.Response.Complete) result["response"] = ReadPhase(item.Response, "response");
        if (item.Failure.Complete) result["error"] = ReadPhase(item.Failure, "error");
        publish(result, item.Line);
    }

    internal static void AddLogMetadata(JsonObject phase, HttpLogRecord record)
    {
        if (record.LoggedAt.Length > 0) phase["loggedAt"] = record.LoggedAt;
        phase["source"] = new JsonObject
        {
            ["pid"] = record.Pid, ["tid"] = record.Tid, ["tag"] = record.Tag,
            ["level"] = record.Level.ToString(), ["rawHeader"] = record.RawHeader
        };
    }

    private static readonly Regex Labels = new(@"^[ \t]*(Method|URL|Attempt|(?i:X-Request-ID)|code|msg|Status|Headers|Body|Error):[ \t]?",
        RegexOptions.Multiline | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private static readonly Regex Duration = new(@"\([ \t]*([0-9]{1,18})[ \t]*ms[ \t]*\)[ \t]*\r?$",
        RegexOptions.NonBacktracking | RegexOptions.Multiline);
    private static readonly JsonDocumentOptions JsonLimits = new() { AllowDuplicateProperties = false, MaxDepth = 48 };

    private static JsonObject ReadPhase(Phase phase, string kind)
    {
        var text = phase.Join();
        var result = new JsonObject();
        AddLogMetadata(result, phase.Record!);
        if (kind == "error") result["raw"] = text;
        int? headerStart = null;
        for (var match = Labels.Match(text); match.Success; match = match.NextMatch())
        {
            var name = match.Groups[1].Value;
            var start = match.Index + match.Length;
            if (headerStart is { } begin)
            {
                // Line-based headers can themselves be called Code or X-Request-ID. Only a
                // brace-delimited header block can be followed by standalone summary labels.
                if (name is not ("Body" or "Status" or "URL" or "Method" or "Error") &&
                    (begin >= text.Length || text[begin] != '{' || !text.AsSpan(begin, match.Index - begin).TrimEnd().EndsWith("}")))
                    continue;
                AddHeaders(result, text[begin..match.Index].TrimEnd());
                headerStart = null;
            }
            if (name == "Headers")
            {
                while (start < text.Length && text[start] is ' ' or '\t') start++;
                headerStart = start;
                continue;
            }
            if (name == "Body")
            {
                if (kind != "error")
                {
                    var body = text[start..];
                    if (string.IsNullOrWhiteSpace(body)) result["bodyRaw"] = "";
                    else
                    {
                        try { result["body"] = JsonNode.Parse(body, documentOptions: JsonLimits); }
                        catch (JsonException) { result["bodyRaw"] = body; }
                    }
                }
                break;
            }
            if (name == "Error" && kind == "error") { ReadError(result, text[start..]); break; }
            var end = text.IndexOf('\n', start);
            var value = text[start..(end < 0 ? text.Length : end)].Trim();
            if (value.Length == 0) continue;
            switch (name)
            {
                case "URL":
                    result["url"] = value;
                    if (kind == "request") AddQuery(result, value);
                    break;
                case "Method" when kind == "request": result["method"] = value; break;
                case "Attempt" when value.Length <= 9 && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var attempt):
                    result["attempt"] = attempt;
                    break;
                case "Status" when kind == "response" && value.Length >= 3 &&
                     int.TryParse(value.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var status):
                    result["status"] = status;
                    var elapsed = Duration.Match(value);
                    if (elapsed.Success) result["durationMs"] = long.Parse(elapsed.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
                    result["statusMessage"] = value[3..(elapsed.Success ? elapsed.Index : value.Length)].Trim();
                    break;
                case "code" when kind == "response":
                    if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code)) result["code"] = code;
                    else result["code"] = value;
                    break;
                case "msg" when kind == "response": result["msg"] = value; break;
                default:
                    if (name.Equals("X-Request-ID", StringComparison.OrdinalIgnoreCase)) result["requestId"] = value;
                    break;
            }
        }
        if (headerStart is { } offset) AddHeaders(result, text[offset..].TrimEnd());
        return result;
    }

    private static void ReadError(JsonObject error, string text)
    {
        var end = text.IndexOf('\n');
        if (end < 0) end = text.Length;
        var description = text[..end].TrimEnd();
        var colon = description.IndexOf(':');
        var type = colon < 0 ? "" : description[..colon].Trim();
        // A malformed first line can be very long. Build the class suffix once, not per duration.
        var typeSuffix = "." + type;
        var stackStart = Math.Min(end + 1, text.Length);
        for (var elapsed = Duration.Match(text); elapsed.Success; elapsed = elapsed.NextMatch())
        {
            var after = Math.Min(elapsed.Index + elapsed.Length + 1, text.Length);
            var remaining = text.AsSpan(after);
            var separator = remaining.IndexOfAny(':', '\r', '\n');
            var exception = remaining[..(separator < 0 ? remaining.Length : separator)];
            if (elapsed.Index > end && !remaining.IsWhiteSpace() &&
                (type.Length == 0 || (!exception.SequenceEqual(type) && !exception.EndsWith(typeSuffix, StringComparison.Ordinal))))
                continue;
            error["durationMs"] = long.Parse(elapsed.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
            description = text[..elapsed.Index].TrimEnd();
            stackStart = after;
            break;
        }
        if (colon >= 0) error["type"] = type;
        else if (description.Length <= 256 && !description.Any(char.IsWhiteSpace) &&
                 (description.EndsWith("Exception", StringComparison.Ordinal) || description.EndsWith("Error", StringComparison.Ordinal)))
            error["type"] = description;
        error["message"] = description[(colon + 1)..].TrimStart(' ', '\t');
        if (stackStart < text.Length && !text.AsSpan(stackStart).IsWhiteSpace()) error["stackTrace"] = text[stackStart..];
    }

    // A malformed record with millions of tiny fields must not inflate into millions of JSON nodes.
    // The verbatim URL and headersRaw are still available if secondary parsing is skipped.
    private const int MaxFields = 4096;
    private const string Token = @"[!#$%&'*+.^_\x60|~0-9A-Za-z-]+";
    private static readonly Regex MapHeader = new(@"(?:^|,\s*)(" + Token + ")=", RegexOptions.NonBacktracking);
    private static readonly Regex LineHeader = new(@"^[ \t]*(" + Token + @"):[ \t]?(.*)$", RegexOptions.NonBacktracking | RegexOptions.Multiline);

    private static void AddHeaders(JsonObject phase, string raw)
    {
        phase["headersRaw"] = raw;
        var text = raw.Trim();
        var headers = new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
        var fields = 0;
        if (text.StartsWith('{') && text.EndsWith('}'))
        {
            try
            {
                phase["headers"] = JsonNode.Parse(text, documentOptions: JsonLimits);
                return;
            }
            catch (JsonException) { /* Legacy map formatting uses key=value pairs. */ }
            text = text[1..^1];
            var current = MapHeader.Match(text);
            while (current.Success)
            {
                if (++fields > MaxFields) return;
                var next = current.NextMatch();
                AddValue(headers, current.Groups[1].Value, text[(current.Index + current.Length)..(next.Success ? next.Index : text.Length)]);
                current = next;
            }
        }
        else
        {
            for (var line = LineHeader.Match(text); line.Success; line = line.NextMatch())
            {
                if (++fields > MaxFields) return;
                AddValue(headers, line.Groups[1].Value, line.Groups[2].Value.TrimEnd('\r'));
            }
        }
        phase["headers"] = headers;
    }

    internal static void AddQuery(JsonObject request, string url)
    {
        var query = url.AsSpan();
        var fragment = query.IndexOf('#');
        if (fragment >= 0) query = query[..fragment];
        var start = query.IndexOf('?');
        if (start < 0 || query[(start + 1)..].IsWhiteSpace()) return;
        query = query[(start + 1)..];
        if (query.Count('&') >= MaxFields) return;
        var values = new JsonObject();
        foreach (var span in query.Split('&'))
        {
            var pair = query[span];
            if (pair.IsEmpty) continue;
            var equals = pair.IndexOf('=');
            var key = equals < 0 ? pair : pair[..equals];
            var value = equals < 0 ? "" : WebUtility.UrlDecode(pair[(equals + 1)..].ToString());
            AddValue(values, WebUtility.UrlDecode(key.ToString()), value);
        }
        request["query"] = values;
    }

    private static void AddValue(JsonObject target, string name, string value)
    {
        if (target[name] is JsonArray values) values.Add(value);
        else if (target[name] is { } existing) target[name] = new JsonArray(existing.GetValue<string>(), value);
        else target[name] = value;
    }
}
