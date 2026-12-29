using System.Text.Json.Nodes;
using AdbDesk.Core;

internal static class LegacyHttpTests
{
    public static Task RunAsync()
    {
        var ai = HttpLogProfile.BuiltIns.Single(p => p.Id == "aibrowser");
        var zapi = HttpLogProfile.BuiltIns.Single(p => p.Id == "zapi");
        var play = HttpLogProfile.BuiltIns.Single(p => p.Id == "playmods");
        Check(ai.Accepts("AiBrowserHttp", 'D') && !ai.Accepts("AiBrowserHttp", 'V') &&
              ai.PackageFilter && ai.PackageNames.Single() == "com.aibrowser.android", "AiBrowser profile");
        Check(!zapi.PackageFilter && zapi.Accepts("ZapiHttp", 'V') && !zapi.Accepts("ZapiHttpTest", 'V'), "Zapi profile");
        Check(play.Accepts("Logger", 'I') && !play.Accepts("Logger", 'D') &&
              play.PackageNames.Single() == "net.pro.playmods", "PlayMods profile");

        var custom = HttpLogProfile.Parse(Custom);
        Check(custom.Accepts("Custom", 'E') && !custom.Accepts("Custom", 'I') &&
              !HttpLogProfile.Parse(Custom.Replace("\"W\"", "\"S\"")).Accepts("Custom", 'F'), "custom tags");
        foreach (var invalid in new[]
                 {
                     "{}", "{", Custom.Replace("Custom", "A:V *:V"), Custom.Replace("1024", "1023"),
                     Custom.Replace("(?<url>", "(?<unsupported>"), Custom.Replace("send", "(a+)+"),
                     Custom.Replace("send", "(?=send)"), Custom.Replace("sameTag\":true", "sameTag\":false"),
                     Custom.Replace("route-pid-fifo", "request-id"), Custom.Replace("schemaVersion\":1", "schemaVersion\":2"),
                     Custom.Replace("app.example", "app../evil"), Custom.Replace("one", "bad/id"), new string('x', 65537)
                 })
        {
            try { HttpLogProfile.Parse(invalid); throw new Exception("Invalid profile accepted"); }
            catch (InvalidDataException) { }
        }

        long line = 0;
        var events = new List<(JsonObject Item, long First)>();
        LegacyHttpParser Parser(HttpLogProfile p) => new(p, "emulator", (item, first) => events.Add((item.DeepClone().AsObject(), first)));
        var parser = Parser(play);
        void Add(string text, int tid = 1, int pid = 100, string tag = "Logger") =>
            parser.Accept(new(++line, "09-28 10:11:12.345", pid, tid, 'W', tag, text, "test header"));

        Add("HttpClientInst , send_url = https://example.test/app/vod/a?q=1&q=2 , ");
        Add("HttpClientInst , {\"send_url\":\"https://example.test/app/vod/a?q=1&q=2\",\"id\":4 , ");
        Add("\"s\":\"a } , escaped \\");
        Add("\" quote\"} , ");
        var requestId = events.Last().Item["exchangeId"]!.ToString();
        Add("onRequestSuccess , vod/a#x , {\"code\":", 2);
        Add("onRequestSuccess , vod/a , {\"ignored\":true} , ", 3, 101);
        Check(events.Last().Item["correlationConfidence"]!.ToString() == "unmatched", "cross-process correlation");
        Add("0} , ", 2);
        var (result, first) = events.Last();
        Check(first == 1 && result["exchangeId"]!.ToString() == requestId && result["route"]!.ToString() == "/vod/a", "stable key");
        Check(result["requestParts"]!.ToString() == "3/3" && result["responseParts"]!.ToString() == "2/2", "parts");
        Check(result["request"]!["query"]!["q"]!.AsArray().Count == 2 &&
              result["request"]!["body"]!["send_url"] is null &&
              result["request"]!["body"]!["s"]!.ToString() == "a } , escaped \" quote", "snapshot");
        Check(result["response"]!["body"]!["code"]!.ToString() == "0" && result["response"]!["status"] is null &&
              result["response"]!["source"]!["tid"]!.ToString() == "2" && result["parseWarnings"] is JsonArray, "response");

        Add("HttpClientInst , send_url = https://example.test/app/latest?x=0 , ", 1);
        Add("HttpClientInst , send_url = https://example.test/app/latest?x=1 , ", 2);
        Add("HttpClientInst , {} , ", 2);
        Add("HttpClientInst , {} , ", 1);
        Add("onRequestSuccess , latest , null , ", 3);
        Check(events.Last().Item["correlationConfidence"]!.ToString() == "fallback" &&
              events.Last().Item["request"]!["source"]!["tid"]!.ToString() == "1" &&
              events.Last().Item["response"]!.AsObject().ContainsKey("body"), "FIFO by request start and JSON null");
        Add("onRequestSuccess , latest , bad-json , ", 4);
        Check(events.Last().Item["response"]!["bodyRaw"]!.ToString() == "bad-json" &&
              events.Last().Item["correlationConfidence"]!.ToString() == "route", "raw response");
        Add("onRequestSuccess , missing , {\"incomplete\":", 5);
        parser.Complete();
        Check(events.Last().Item["response"]!["bodyRaw"]!.ToString() == "{\"incomplete\":", "flush partial");

        events.Clear();
        parser = Parser(custom);
        Add("send /app/custom", tag: "Custom");
        Add("form {\"p\":1}", tag: "Custom");
        Add("reply custom {\"ok\":true}", tag: "Custom");
        Check(events.Last().Item["request"]!["method"]!.ToString() == "PUT" &&
              events.Last().Item["response"]!["body"]!["ok"]!.GetValue<bool>(), "custom regex");
        Add("reply extra " + new string('x', 1025), tag: "Custom");
        Check(events.Last().Item["parseWarnings"] is JsonArray && events.Last().Item["route"]!.ToString() == "/extra", "fragment limit");
        Add("form {\"send_url\":\"/app/first\"}", tag: "Custom");
        Add("form {\"send_url\":\"/app/second\"}", tag: "Custom");
        Add("form {\"send_url\":\"/app/third\"}", tag: "Custom");
        Check(events.Last().Item["route"]!.ToString() == "/first" &&
              events.Last().Item["parseWarnings"]!.ToString().Contains("capacity"), "bounded pending requests");
        Add("reply first {}", tag: "Custom");
        Check(events.Last().Item["request"] is null, "no association after eviction");
        Add("reply duplicate {\"q\":1,\"q\":2}", tag: "Custom");
        Check(events.Last().Item["response"]!["bodyRaw"] is not null, "ambiguous JSON stays raw");
        parser.Complete();
        return Task.CompletedTask;
    }

    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new Exception("Legacy HTTP: " + detail);
    }

    private const string Custom = """
        {
          "schemaVersion":1,"id":"one","displayName":"Test","packageNames":["app.example"],
          "capture":{"tags":[{"name":"Custom","minLevel":"W"}],"packageFilter":true,"pidRefreshMs":5000},
          "parser":{"type":"legacy-sequence","requestStart":{"pattern":"^send (?<url>.+)"},
            "requestSnapshot":{"pattern":"^form (?<body>.*)"},"responseStart":{"pattern":"^reply (?<route>\\S+) (?<body>.*)"},
            "continuation":{"samePid":true,"sameTid":true,"sameTag":true,"terminatorPattern":"\\s,\\s*$"},
            "defaults":{"method":"PUT"}},
          "correlation":{"strategy":"route-pid-fifo","timeoutMs":1000,"routeStripPrefixes":["/app"],"ensureLeadingSlash":true},
          "limits":{"maxActiveExchanges":2,"maxRecentExchanges":3,"maxRecentCharacters":1024},
          "output":{"defaultDirectory":"unused"}
        }
        """;
}
