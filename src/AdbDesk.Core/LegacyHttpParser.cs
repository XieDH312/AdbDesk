using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AdbDesk.Core;

/// <summary>Joins Logger chunks on one thread, then pairs complete messages across threads by PID and route.</summary>
public sealed class LegacyHttpParser(HttpLogProfile profile, string device, Action<JsonObject, long> publish)
{
    private readonly HttpLogProfile.LegacyRules _rules = profile.Legacy ?? throw new ArgumentException("需要 legacy-sequence 配置。");
    private readonly record struct Key(int Pid, int Tid, string Tag);
    private readonly Dictionary<Key, Fragment> _fragments = new();
    private readonly List<Pending> _pending = [];
    private int _fragmentCharacters, _pendingCharacters;
    private long _sequence;

    private sealed record Pending(int Pid, long FirstLine, long Order, long Created, JsonObject Item, string Route, int Characters);

    private sealed class Fragment(HttpLogRecord start, long order, string? route, long now)
    {
        // The full message lives in Body. Do not retain another copy in the log metadata.
        internal readonly HttpLogRecord Start = start with { Message = "" };
        internal readonly long Order = order;
        internal readonly long Created = now;
        internal readonly string CapturedAt = DateTime.UtcNow.ToString("O");
        internal readonly string? Route = route;
        internal readonly StringBuilder Body = new();
        internal string? Url;
        internal int Parts;
        internal long Updated = now;
        internal bool WaitingForSnapshot => Url != null && Parts == 0;
        internal int Characters => Body.Length + (Url?.Length ?? 0);

        private int _depth;
        private bool _quoted, _escaped, _opened;
        internal bool Outside => _depth <= 0 && !_quoted;
        internal bool Complete => _depth == 0 && _opened && !_quoted;

        // A comma or closing brace inside a quoted JSON string is not a record boundary.
        internal void Append(string chunk, long at)
        {
            Parts++;
            Updated = at;
            Body.Append(chunk);
            foreach (var ch in chunk)
            {
                if (_quoted)
                {
                    if (_escaped) _escaped = false;
                    else if (ch == '\\') _escaped = true;
                    else if (ch == '"') _quoted = false;
                }
                else if (ch == '"') _quoted = true;
                else if (ch is '{' or '[') { _depth++; _opened = true; }
                else if (ch is '}' or ']') _depth--;
            }
        }
    }

    public void Accept(HttpLogRecord record)
    {
        if (!profile.Accepts(record.Tag, record.Level)) return;
        long now = Environment.TickCount64;
        Flush(now, false);
        var key = new Key(record.Pid, record.Tid, record.Tag);
        var text = record.Message;
        var head = text[..Math.Min(1024, text.Length)];
        if (_rules.RequestStart.Match(head) is { Success: true } start)
        {
            var url = start.Groups["url"].Value;
            if (string.IsNullOrWhiteSpace(url)) return;
            Interrupt(key);
            _fragments[key] = new(record, ++_sequence, null, now) { Url = url };
            _fragmentCharacters += url.Length;
        }
        else if (_rules.Snapshot.Match(head) is { Success: true } snapshot)
        {
            if (!snapshot.Groups["body"].Success) return;
            if (!_fragments.TryGetValue(key, out var previous) || !previous.WaitingForSnapshot)
            {
                Interrupt(key);
                _fragments[key] = new(record, ++_sequence, null, now);
            }
            Append(key, text[snapshot.Groups["body"].Index..], now);
        }
        else if (_rules.ResponseStart.Match(head) is { Success: true } response)
        {
            var path = response.Groups["route"].Value;
            if (!response.Groups["body"].Success || string.IsNullOrWhiteSpace(path)) return;
            Interrupt(key);
            _fragments[key] = new(record, ++_sequence, profile.NormalizeRoute(path), now);
            Append(key, text[response.Groups["body"].Index..], now);
        }
        else if (_fragments.TryGetValue(key, out var fragment) && !fragment.WaitingForSnapshot)
            Append(key, text, now);

        while (_fragments.Count > profile.MaxActiveExchanges || _fragmentCharacters > profile.MaxRecentCharacters)
            Finish(_fragments.MinBy(entry => entry.Value.Order).Key, "Parser capacity reached");
    }

    private void Interrupt(Key key)
    {
        if (_fragments.TryGetValue(key, out var old))
            Finish(key, old.WaitingForSnapshot ? "Request snapshot unavailable" : "Logical message interrupted before completion");
    }

    private void Append(Key key, string text, long now)
    {
        if (text.Length > profile.MaxRecentCharacters - _fragmentCharacters)
        {
            Finish(key, "Fragment memory limit reached; body is incomplete");
            return;
        }
        var fragment = _fragments[key];
        _fragmentCharacters += text.Length;
        fragment.Append(text, now);
        if (fragment.Complete || (fragment.Outside && _rules.Terminator.IsMatch(text[Math.Max(0, text.Length - 256)..])))
            Finish(key, null);
    }

    private void Finish(Key key, string? warning)
    {
        var fragment = _fragments[key];
        _fragments.Remove(key);
        _fragmentCharacters -= fragment.Characters;
        var warnings = new List<string>();
        if (warning is not null) warnings.Add(warning);
        var phase = new JsonObject();
        StructuredHttpParser.AddLogMetadata(phase, fragment.Start);
        if (fragment.Parts != 0)
        {
            var body = fragment.Body.ToString();
            var offset = Math.Max(0, body.Length - 256);
            if (fragment.Outside && _rules.Terminator.Match(body[offset..]) is { Success: true } suffix)
                body = body[..(offset + suffix.Index)];
            try
            {
                phase["body"] = JsonNode.Parse(body, documentOptions: new() { AllowDuplicateProperties = false, MaxDepth = 60 });
            }
            catch (JsonException)
            {
                phase["bodyRaw"] = body;
                warnings.Add("Invalid or incomplete JSON retained as raw text");
            }
        }
        if (fragment.Route == null) Request(fragment, phase, warnings);
        else Response(fragment, phase, warnings);
    }

    private void Request(Fragment fragment, JsonObject request, List<string> warnings)
    {
        var url = fragment.Url;
        if (request["body"] is JsonObject body && body["send_url"] is JsonValue sendUrl &&
            sendUrl.TryGetValue<string>(out var loggedUrl))
        {
            body.Remove("send_url");
            url = loggedUrl;
        }
        if (string.IsNullOrWhiteSpace(url)) warnings.Add("Request URL unavailable");
        else
        {
            request["url"] = url;
            StructuredHttpParser.AddQuery(request, url);
        }
        request["method"] = _rules.Method;
        warnings.Add($"Method {_rules.Method} supplied by capture profile");
        var route = profile.NormalizeRoute(url ?? "");
        var item = Create(fragment, route);
        item["request"] = request;
        item["requestParts"] = Parts(fragment);
        item["correlationConfidence"] = "unmatched";
        // Keep only the parsed request while waiting, not its original StringBuilder too.
        var pending = new Pending(fragment.Start.Pid, fragment.Start.LineNumber, fragment.Order,
            fragment.Created, item, route, fragment.Characters);
        _pending.Add(pending);
        _pendingCharacters += pending.Characters;
        Emit(item, fragment.Start.LineNumber, warnings);
        while (_pending.Count > profile.MaxActiveExchanges || _pendingCharacters > profile.MaxRecentCharacters)
            Expire(_pending[0], "Pending exchange capacity reached");
    }

    private void Response(Fragment fragment, JsonObject response, List<string> warnings)
    {
        var matches = _pending.Where(p => p.Pid == fragment.Start.Pid && p.Route == fragment.Route).ToArray();
        // Snapshot completion order can differ from request start order.
        var request = matches.MinBy(p => p.Order);
        if (request == null) warnings.Add("No matching request; standalone partial exchange");
        else Remove(request);
        if (matches.Length > 1) warnings.Add("Concurrent requests on the same route matched oldest-first (FIFO)");
        var item = request?.Item ?? Create(fragment, fragment.Route!);
        item["response"] = response;
        item["responseParts"] = Parts(fragment);
        item["correlationConfidence"] = request == null ? "unmatched" : matches.Length > 1 ? "fallback" : "route";
        Emit(item, request?.FirstLine ?? fragment.Start.LineNumber, warnings);
    }

    private JsonObject Create(Fragment fragment, string route)
    {
        var item = new JsonObject
        {
            ["capturedAt"] = fragment.CapturedAt, ["profileId"] = profile.Id,
            ["exchangeId"] = $"{profile.Id}:{fragment.Start.Pid}:{fragment.Order}:{Guid.NewGuid():N}",
            ["route"] = route, ["requestParts"] = "0/0", ["responseParts"] = "0/0"
        };
        if (!string.IsNullOrWhiteSpace(device)) item["device"] = device;
        return item;
    }

    private static string Parts(Fragment fragment)
    {
        var count = Math.Max(1, fragment.Parts);
        return $"{count}/{count}";
    }

    private void Emit(JsonObject item, long firstLine, List<string> warnings)
    {
        item["exportedAt"] = DateTime.UtcNow.ToString("O");
        if (warnings.Count != 0)
        {
            var messages = (item["parseWarnings"] ??= new JsonArray()).AsArray();
            foreach (var warning in warnings) messages.Add(warning);
        }
        publish(item, firstLine);
    }

    private void Remove(Pending request)
    {
        _pending.Remove(request);
        _pendingCharacters -= request.Characters;
    }

    private void Expire(Pending request, string warning)
    {
        Remove(request);
        Emit(request.Item, request.FirstLine, [warning]);
    }

    public void Complete() => Flush(Environment.TickCount64, true);

    private void Flush(long now, bool all)
    {
        foreach (var (key, fragment) in _fragments.Where(entry => all || now - entry.Value.Updated >= profile.TimeoutMs).ToArray())
            Finish(key, fragment.WaitingForSnapshot ? "Request snapshot unavailable" : "Fragment flushed before completion");
        foreach (var request in _pending.Where(p => all || now - p.Created >= profile.TimeoutMs).ToArray())
            Expire(request, all ? "Capture ended; response unavailable" : "Response timeout; partial exchange");
    }
}
