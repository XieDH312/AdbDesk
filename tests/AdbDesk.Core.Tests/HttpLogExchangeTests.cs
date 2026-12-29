using System.Text.Json;
using System.Text.Json.Nodes;
using AdbDesk.Core;

internal static class HttpLogExchangeTests
{
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new Exception(reason);
    }

    public static Task RunAsync()
    {
        const string source = """
            {
              "profileId":"aibrowser", "httpId":35, "exchangeId":"demo-35", "route":"/v1/news",
              "capturedAt":"2026-09-15T12:17:21Z", "requestParts":"2/2", "responseParts":"1/1",
              "request":{
                "method":"POST", "url":"https://demo:hidden0@api.example.test/v1/news?page=2&%74oken=hidden1#hidden2",
                "loggedAt":"09-15 12:17:20.007","attempt":2,
                "query":{"page":"2","TOKEN":["hidden1","hidden3"]},
                "headers":{"Authorization":"Bearer hidden4","x-UDID":"hidden5","X-Sign":"hidden6","X-Request-ID":"trace-42"},
                "headersRaw":"Cookie: hidden7",
                "body":{"items":[{"refresh_token":"hidden8","loginPassword":"hidden9","title":"正文"}]}
              },
              "response":{
                "status":403, "durationMs":1001, "requestId":"trace-42", "loggedAt":"2026-09-15 12:17:21.008",
                "headers":{"SeT-Cookie":["hidden10","hidden11"],"X-Info":["one","two"]},
                "body":{"data":null,"value":{"api_key":"hidden12"}}
              }
            }
            """;
        var mutable = JsonNode.Parse(source)!.AsObject();
        var item = new HttpLogExchange(mutable, 741);
        mutable["request"]!["body"] = "changed";
        Check(item.Id == "demo-35" && item.ProfileId == "aibrowser" && item.Time == "12:17:20.007" &&
              item.LineNumber == 741 && item.Size > 500, "live snapshot identity, original device time and raw log link");
        Check(item.Method == "POST" && item.Host == "api.example.test" && item.Path == "/v1/news" &&
              item.Status == "403" && item.IsError && item.DurationMs == 1001, "structured request summary");
        Check(item.DetailSummary.Contains("2/2") && item.DetailSummary.Contains("1/1") && item.DetailSummary.Contains("第 2 次"),
              "attempt and phase counts in summary");
        Check(item.RequestId == "trace-42" && item.Matches(" TrAcE-42 ") && item.Matches("/NEWS") &&
              item.Matches("API.EXAMPLE") && item.Matches("403") && item.Matches("35"), "summary filters");
        Check(item.Url == "https://demo:hidden0@api.example.test/v1/news?page=2&%74oken=hidden1#hidden2" &&
              item.Matches("page=2&%74oken=hidden1"), "full URL in summary and search");
        foreach (var view in new[] { "request", "response", "headers", "json" })
        {
            var text = item.Format(view);
            Check(text.Contains("hidden"), "original values in " + view);
            using var validJson = JsonDocument.Parse(text);
        }
        Check(item.Format("request").Contains("正文") && item.Format("headers").Contains("two") &&
              item.Format("response").Contains("null"), "unicode values and explicit null remain readable");
        Check(!item.Format("request").Contains("headers") && !item.Format("response").Contains("durationMs") &&
              item.Format("request").Contains("query"), "body tabs omit headers and metadata");
        var fallback = HttpLogExchange.Parse("""{"request":{"method":"GET","url":"/health"},"response":{"code":0,"msg":"ok"}}""").Single();
        Check(fallback.Format("request").Contains("/health") && fallback.Format("response").Contains("msg"),
              "no body falls back to available phase details");
        Check(JsonNode.DeepEquals(JsonNode.Parse(item.Format("json")), JsonNode.Parse(source)),
              "original snapshot preserved through formatting and caller mutations");

        var imported = HttpLogExchange.Parse("""
            [
              {"profileId":"playmods","correlationConfidence":"fallback","parseWarnings":["FIFO"],
               "route":"/items","request":{"method":"POST","url":"https://api.example.test/app/items"},
               "response":{"bodyRaw":"hidden13 malformed"}},
              {"error":{"type":"IOException","message":"Authorization: Bearer hidden14","stackTrace":"hidden15",
                        "loggedAt":"2026-10-09 03:02:01.034", "raw":"hidden16", "durationMs":99,
                        "url":"https://api.example.test/failure?secret=hidden17"}},
              {"request":{"headers":{"x-request-id":["req-1"]}},"responseParts":"1/3"},
              {"response":{"status":200,"body":null},"error":{"type":"TimeoutException","message":"timeout"}}
            ]
            """);
        Check(imported.Count == 4 && imported.All(x => x.LineNumber == 0) && imported.Select(x => x.Id).Distinct().Count() == 4,
              "legacy entries without IDs remain individually selectable and never link to a live log");
        Check(imported[0].Warning.Length > 0 && imported[0].Path == "/items" && !imported[0].IsError &&
              imported[0].DurationMs is null && imported[0].Status != "200", "legacy FIFO warning, no invented HTTP data");
        Check(imported[1].Time == "03:02:01.034" && imported[1].DurationMs == 99 && imported[1].IsError &&
              imported[1].Path == "/failure" && imported[1].Format("response").Contains("IOException"), "failure without request");
        Check(imported[0].Format("response").Contains("hidden13") && imported[1].Format("response").Contains("hidden16") &&
              imported[1].Format("response").Contains("hidden15") && imported[1].Matches("secret=hidden17"),
              "raw fallback fields, stack traces and URL query preserved");
        Check(imported[2].RequestId == "req-1" && imported[2].Warning.Length > 0, "request id from header and partial warning");
        Check(imported[3].IsError && imported[3].Format("response").Contains("TimeoutException"), "late failure after HTTP 200");
        var partial = HttpLogExchange.Parse("""{"exchangeId":"app:89","route":"/ping","responseParts":"1/2"}""").Single();
        Check(partial.Id == "app:89" && partial.Path == "/ping" && partial.Warning.Length > 0 &&
              partial.Format("response") == "null", "truncated fragments without a complete phase remain discoverable");
        var embedded = HttpLogExchange.Parse("""
            {"request":{"query":{"%74oken":"hidden"},"headers":[{"name":"Authorization","value":"hidden"}],
              "body":{"form":[{"key":"api-key","value":"hidden"}],"text":"{\"password\":\"hidden\"}"}}}
            """).Single();
        Check(embedded.Format("json").Contains("hidden"), "credentials within key-value arrays and stringified JSON");
        var split = HttpLogExchange.Parse("""
            {"request":{"headersRaw":"{Set-Cookie=[a=hidden1], x-request-id=hidden2}",
               "headers":{"Set-Cookie":"[a=hidden1]","x-request-id":"hidden2"},
               "body":{"form":[{"Name":"Cookie","Value":"hidden3"},{"KEY":"x-android-id","VALUES":["hidden4"]}],
                       "nested":"{\"key\":\"token\",\"value\":\"hidden5\"}","message":"passwd=hidden6"}},
             "response":{"headers":{"X-Android-ID":"hidden7","X-IMEI":"hidden8","Accept":"text/plain"},
                         "headersRaw":"{\"X-Android-ID\":\"hidden7\",\"Accept\":\"text/plain\"}"},
             "error":{"type":"Authorization","message":"hidden9"}}
            """).Single();
        Check(split.Matches("hidden2") && split.RequestId == "hidden2", "original request-id from legacy header map");
        foreach (var section in new[] { "request", "response", "headers", "json" })
            Check(split.Format(section).Contains("hidden"),
                  "legacy map, nested and alternative credential labels in " + section);
        Check(split.Format("headers").Contains("text/plain") && split.Format("headers").Contains("hidden7") &&
              split.Format("response").Contains("hidden9"), "preserve device IDs and messages regardless of field name");
        var headerOnly = HttpLogExchange.Parse("""{"request":{"headersRaw":"Authorization: Bearer unchanged"},"response":{}}""").Single();
        Check(headerOnly.Format("headers").Contains("Bearer unchanged") && headerOnly.Format("headers").Contains("null"),
              "raw header fallback and absent response headers");
        Check(HttpLogExchange.Parse(source).Single().Id == "demo-35", "single plugin file");
        foreach (var bad in new[] { "{}", "[]", """[{"request":{}},false]""", """{"error":2,"request":{}}""",
                     """{"request":{"body":{"nested":"\uD800"}}}""",
                     """{"request":{"method":"GET","method":"POST"}}""", "[" + string.Join(',', Enumerable.Repeat("""{"response":{}}""", 201)) + "]" })
        {
            try { HttpLogExchange.Parse(bad); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException) { continue; }
            throw new Exception("Invalid HTTP import accepted");
        }
        return Task.CompletedTask;
    }
}
