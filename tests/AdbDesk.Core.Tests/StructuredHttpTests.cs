using System.Text.Json.Nodes;
using AdbDesk.Core;

internal static class StructuredHttpTests
{
    public static Task RunAsync()
    {
        var profile = HttpLogProfile.BuiltIns.Single(p => p.Id == "aibrowser");
        var results = new List<(JsonObject Data, long Line)>();
        var parser = new StructuredHttpParser(profile, "device-1", (data, line) => results.Add((data, line)));
        long next = 0;
        void Log(string message, int pid = 321) =>
            parser.Accept(new HttpLogRecord(++next, "12-14 11:22:33.000", pid, 123, 'D', "AiBrowserHttp", message, "[ device header ]"));

        const string prefix = "[HTTP#15][/config]";
        Log("ordinary Android diagnostic");
        Log(prefix + "[REQUEST][0/1] ignored");
        Log(prefix + "[REQUEST][1/10001] ignored");
        Log(prefix + "[REQUEST][2/2]  two\"}");
        Log(prefix + "[REQUEST][2/2]  two\"}");
        Check(results.Count == 0, "Ignored log or incomplete phase was published");
        Log("prefix " + prefix + "[REQUEST][1/2] Attempt: 2\nMethod: POST\nURL: https://example.test/config?a=1&a=2&q=hello+world%21#fragment\n" +
            "Headers: {Accept=text/html, application/json, Cookie=a=1; b=2, x-empty=}\nBody: {\"value\":\"one");
        var (first, firstLine) = results.Single();
        var request = first["request"]!;
        Check(firstLine == 4 && first["requestParts"]!.ToString() == "2/2" && first["response"] is null, "Pending snapshot");
        Check(request["method"]!.ToString() == "POST" && request["attempt"]!.GetValue<int>() == 2, "Request metadata");
        Check(request["query"]!["a"]![1]!.ToString() == "2" && request["query"]!["q"]!.ToString() == "hello world!", "Query");
        Check(request["headers"]!["Accept"]!.ToString() == "text/html, application/json" &&
            request["headers"]!["Cookie"]!.ToString() == "a=1; b=2", "Map headers");
        Check(request["body"]!["value"]!.ToString() == "one two", "Joined fragments preserving whitespace");

        Log(prefix + "[REQUEST][1/1] Method: GET", 322);
        Log("[HTTP#15][/other][REQUEST][1/1] Method: PATCH");
        const string headers = "{\"Set-Cookie\":[\"a\",\"b\"],\"x-request-id\":\"abc\"}";
        Log(prefix + "[RESPONSE][1/2] Attempt: 2\nStatus: 200 (1747 ms)\nX-Request-ID: abc\nHeaders: " + headers + "\ncode: 0\nmsg: OK\nBody: {\"data\":");
        Log(prefix + "[RESPONSE][2/2] null}");
        var (matched, line) = results.Last();
        var response = matched["response"]!;
        Check(line == firstLine && matched["exchangeId"]!.ToString() == first["exchangeId"]!.ToString(), "Stable exchange identity");
        Check(matched["request"]!["method"]!.ToString() == "POST" && matched["device"]!.ToString() == "device-1", "PID and route isolation");
        Check(response["statusMessage"]!.ToString() == "" && response["durationMs"]!.ToString() == "1747", "Spaced duration");
        Check(response["requestId"]!.ToString() == "abc" && response["code"]!.ToString() == "0" && response["msg"]!.ToString() == "OK", "Summary");
        Check(response["headersRaw"]!.ToString() == headers && response["headers"]!["Set-Cookie"]![1]!.ToString() == "b", "Header arrays");
        Check(response["body"]!.AsObject().ContainsKey("data") && response["body"]!["data"] is null, "Explicit null");
        Check(response["loggedAt"]!.ToString() == "12-14 11:22:33.000" && response["source"]!["pid"]!.ToString() == "321", "Source");

        Log(prefix + "[RESPONSE_FAILED][1/1] Attempt: 3\nError: ApiResult: first\nsecond (1750ms)\nexample.ApiResult: first\nsecond\n\tat example.Client.call(Client.java:25)");
        var failed = results.Last().Data;
        var error = failed["error"]!;
        Check(failed["exchangeId"]!.ToString() == first["exchangeId"]!.ToString() && failed["response"] is not null, "Late failure");
        Check(error["message"]!.ToString() == "first\nsecond" && error["stackTrace"]!.ToString().StartsWith("example.ApiResult") &&
            error["durationMs"]!.ToString() == "1750" && error["attempt"]!.ToString() == "3", "Multiline error");
        Log(prefix + "[REQUEST][1/1] Method: GET\nBody: null");
        var reused = results.Last().Data;
        Check(reused["exchangeId"]!.ToString() != first["exchangeId"]!.ToString() && reused["response"] is null &&
            reused["request"]!.AsObject().ContainsKey("body"), "ID reuse");
        Log(prefix + "[RESPONSE][1/1] Status: 404 Not Found (3ms)\nHeaders:\nSet-Cookie: a\nset-cookie: b\nCode: header\nBody: raw\nAttempt: 9\nmsg: fake");
        var raw = results.Last().Data["response"]!;
        Check(raw["headers"]!["Set-Cookie"]![1]!.ToString() == "b" && raw["statusMessage"]!.ToString() == "Not Found", "Line header and status");
        Check(raw["attempt"] is null && raw["msg"] is null && raw["bodyRaw"]!.ToString().EndsWith("msg: fake"), "No metadata from body");

        Log("[HTTP#24][/partial][RESPONSE][1/2] Status: 206\nBody: {");
        parser.Complete();
        var partial = results.Single(r => r.Data["httpId"]!.ToString() == "24").Data;
        Check(partial["response"] is null && partial["responseParts"]!.ToString() == "1/2", "No fabricated incomplete response");
        Check(results.Select(r => r.Data["exchangeId"]!.ToString()).Distinct().Count() == 5, "Unexpected merged sessions");

        results.Clear();
        parser = new StructuredHttpParser(HttpLogProfile.Parse("""
            {"schemaVersion":1,"id":"custom","displayName":"HTTP","packageNames":[],
             "capture":{"tags":[{"name":"AiBrowserHttp","minLevel":"D"}],"packageFilter":false,"pidRefreshMs":5000},
             "parser":{"type":"structured-envelope"},
             "correlation":{"strategy":"request-id","routeStripPrefixes":[],"timeoutMs":60000},
             "limits":{"maxActiveExchanges":1,"maxRecentExchanges":1,"maxRecentCharacters":1024}}
            """), "device-2", (data, line) => results.Add((data, line)));
        parser.Accept(new(1, "", 321, 123, 'V', "AiBrowserHttp", prefix + "[REQUEST][1/1] Method: PUT", ""));
        Log(prefix + "[REQUEST][1/2] Method: GET");
        Log("[HTTP#20][/new][REQUEST][1/1] Method: POST");
        Check(results.Count == 2 && results.Last().Data["requestParts"]!.ToString() == "1/2", "Bounded active state and minimum level");
        Log("[HTTP#20][/new][RESPONSE][1/1] Status: 201 Created");
        Log(prefix + "[RESPONSE][1/1] Status: 405");
        Check(results.Last().Data["request"] is null, "Evicted request must not be matched");
        Log("[HTTP#20][/new][RESPONSE_FAILED][1/1] Error: IOException: offline");
        Check(results.Last().Data["response"] is null, "Expired response must not be matched");
        Log("[HTTP#21][/broken][RESPONSE][1/2] Body: {");
        Log("[HTTP#21][/broken][RESPONSE][2/3] }");
        Check(results.Last().Data["response"] is null && results.Last().Data["parseWarnings"] is JsonArray, "Mismatched part totals");
        var size = results.Count;
        parser.Complete();
        Check(results.Count == size, "Completed exchanges must not be republished on close");
        Log("[HTTP#22][/cookies][RESPONSE][1/1] Headers: {Set-Cookie=[a=hidden1, b=hidden2]}\nBody: {}");
        var cookies = new HttpLogExchange(results.Last().Data);
        Check(cookies.Format("headers").Contains("hidden1") && cookies.Format("headers").Contains("hidden2") &&
              cookies.Format("json").Contains("{Set-Cookie=[a=hidden1, b=hidden2]}"), "Original cookie list values and raw header");

        // A malformed type should not be reallocated for every potential duration boundary.
        var malformed = "[HTTP#23][/error][RESPONSE_FAILED][1/1] Error: " + new string('x', 20000) + ": text\n" +
                        string.Concat(Enumerable.Repeat("line (1ms)\n", 1000)) + "tail";
        var before = GC.GetAllocatedBytesForCurrentThread();
        Log(malformed);
        Check(GC.GetAllocatedBytesForCurrentThread() - before < 10 * 1024 * 1024, "Quadratic error suffix allocation");
        Check(results.Last().Data["error"]!["durationMs"] is null, "Malformed error must not claim an elapsed time");
        Log("[HTTP#25][/retry][RESPONSE_FAILED][1/1] Attempt: 2\nURL: https://example.test/retry\nError: SocketTimeoutException (1502 ms)\njava.net.SocketTimeoutException: timeout");
        var timeout = results.Last().Data["error"]!;
        Check(timeout["type"]!.ToString() == "SocketTimeoutException" && timeout["durationMs"]!.GetValue<long>() == 1502,
            "AiBrowser errors without an explicit message still have a type and elapsed time");
        return Task.CompletedTask;
    }

    private static void Check(bool condition, string feature)
    {
        if (!condition) throw new Exception("Structured HTTP log: " + feature);
    }
}
