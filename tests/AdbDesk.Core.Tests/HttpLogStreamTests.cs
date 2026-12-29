using AdbDesk.Core;

internal static class HttpLogStreamTests
{
    public static Task RunAsync()
    {
        var profile = HttpLogProfile.BuiltIns.Single(p => p.Id == "aibrowser");
        var options = new LogCaptureOptions("serial", "dir", PackageName: "com.aibrowser.android", HttpProfile: profile);
        options.Validate();
        foreach (var invalid in new[] { options with { PackageName = null }, options with { PackageName = "com.other" }, options with { CrashOnly = true } })
        {
            try { invalid.Validate(); throw new Exception("Expected invalid HTTP scope to fail closed"); }
            catch (ArgumentException) { }
        }
        var command = LogCaptureOptions.BuildCommand("serial", false, 1234, true);
        if (!command.Arguments.SequenceEqual(new[] { "-s", "serial", "logcat", "-v", "long", "-b", "main", "-b", "system", "-b", "crash", "--uid=1234", "*:V" }))
            throw new Exception("Single source must include all raw logs at selected UID");
        List<HttpLogExchange> data = [];
        List<LogCaptureLine> lines = [];
        var decoder = new HttpLogStream(profile, "serial", lines.Add, data.Add, _ => throw new Exception("Unexpected parsing error"));
        const string header = "[ 09-29 10:00:00.000  100:  211 D/AiBrowserHttp ]\r\n";
        var text = "--------- beginning of main\n" +
            header.Replace("D/", "V/") + "[HTTP#1][/ping][REQUEST][1/1] Method: PUT\n\n" +
            header.Replace("AiBrowserHttp", "DifferentTag") + "[HTTP#2][/ping][REQUEST][1/1] Method: GET\n\n" +
            header + "[HTTP#3][/ping][REQUEST][1/1] Method: POST\r\nURL: https://example.test/ping\r\nBody: {}\r\n\r\n" +
            header + "[HTTP#3][/ping][RESPONSE][1/1] Status: 200 OK (12ms)\nBody: {\"a\":\"" + new string('x', 20000) + "tail\"}";
        for (var pos = 0; pos < text.Length; pos += 7) decoder.Append(text.Substring(pos, Math.Min(7, text.Length - pos)));
        decoder.Complete();
        if (data.Count == 0 || data.Select(x => x.Id).Distinct().Count() != 1 || data.Last().Status != "200" ||
            data.Last().Method != "POST" || !data.Last().Format("json").Contains("tail"))
            throw new Exception("Expected one correlated response across arbitrary pipe and preview boundaries");
        if (!lines[(int)data.Last().LineNumber - 1].Text.Contains("[REQUEST]") ||
            !lines.Any(l => l.Matches('D', "AiBrowserHttp", "https://example.test")) ||
            !lines.Any(l => l.Tag == "DifferentTag") || lines.Any(l => l.Text.Length > 16384))
            throw new Exception("Incorrect source link, metadata or preview bounds");
        return Task.CompletedTask;
    }
}
