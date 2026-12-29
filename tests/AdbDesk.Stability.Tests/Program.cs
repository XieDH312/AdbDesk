using System.Collections;
using System.Windows.Controls;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using AdbDesk.App;
using AdbDesk.Core;

// No application startup, real ADB, scrcpy, phone, or network required.
// The child process simulates only the external commands used by these tests.
internal static class Program
{
    private static readonly ToolPaths Tools = new(Environment.ProcessPath!, Environment.ProcessPath!);
    private const string Serial = "192.0.2.25:33001";
    private const string Fixture = "ADBDESK_STABILITY_FIXTURE";
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static string FileAt(string name) => Path.Combine(Environment.GetEnvironmentVariable(Fixture)!, name);
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, Hidden)!;
    private static MethodInfo Method(string name) => typeof(MainWindow).GetMethod(name, Hidden)!;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0) return FakeTool(args);
        var folder = Directory.CreateTempSubdirectory("adbdesk-stability-");
        Environment.SetEnvironmentVariable(Fixture, folder.FullName);
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var styles = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "App.xaml"))
            .Split("<Application.Resources>")[1].Split("</Application.Resources>")[0];
        application.Resources = (ResourceDictionary)XamlReader.Parse(
            "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" + styles + "</ResourceDictionary>");
        var dispatcher = application.Dispatcher;
        var failed = 0;
        dispatcher.BeginInvoke(new Action(async () =>
        {
            foreach (var check in new Func<Task>[] { RefreshAsync, PartialDetailsAsync, QueuedRefreshAsync, TransientFailureAsync, DisconnectAsync, LogBurstAsync, PreviewAsync, HttpViewerAsync, LogStorageAsync, PreviewLimitsAsync, ForegroundLogsAsync, ConsoleOutputAsync, PlacementAsync, WirelessRowsAsync, CloseCaptureAsync, DiagnosticsAsync })
            {
                try { await check().WaitAsync(TimeSpan.FromSeconds(30)); Console.WriteLine($"PASS {check.Method.Name}"); }
                catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL {check.Method.Name} {ex.GetBaseException()}"); }
            }
            dispatcher.BeginInvokeShutdown(DispatcherPriority.ApplicationIdle);
        }));
        Dispatcher.Run();
        folder.Delete(true);
        return failed == 0 ? 0 : 1;
    }

    private static int FakeTool(string[] args)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Fixture))) return 1;
        if (args is ["--serial", Serial, ..]) { Thread.Sleep(20000); return 0; }
        if (args is ["disconnect", Serial])
        {
            File.WriteAllText(FileAt("mode"), "empty");
            Console.WriteLine("disconnected " + Serial);
            return 0;
        }
        if (args is ["devices", "-l"])
        {
            File.AppendAllText(FileAt("polls"), "P");
            var mode = File.ReadAllText(FileAt("mode"));
            if (mode == "error") return 1;
            if (mode == "wait")
            {
                File.WriteAllText(FileAt("listing"), "");
                Thread.Sleep(800);
                return 0;
            }
            Console.WriteLine("List of devices attached");
            if (mode == "slow") Console.WriteLine("USB_A device usb:1-2 model:Fast transport_id:1");
            if (mode != "empty") Console.WriteLine(Serial + " device model:Slow transport_id:2");
            return 0;
        }
        if (args is ["-s", var serial, var command, ..])
        {
            if (serial == Serial && File.ReadAllText(FileAt("mode")) == "http")
            {
                if (args is [_, _, "logcat", "--help"]) Console.WriteLine("--uid");
                else if (command == "shell" && args[3].StartsWith("dumpsys "))
                {
                    var result = File.ReadAllText(FileAt("foreground"));
                    if (result.StartsWith("delay"))
                    {
                        File.WriteAllText(FileAt("lookup-started"), "");
                        Thread.Sleep(600);
                    }
                    Console.WriteLine(result);
                }
                else if (command == "shell" && args[3].EndsWith("com.zapibrowser.android") && args[3].Contains("--user 10 "))
                    Console.WriteLine("package:com.zapibrowser.android uid:1010002");
                else if (command == "shell") Console.WriteLine("package:com.aibrowser.android uid:10001");
                else if (command == "logcat" && args.Contains("--uid=1010002"))
                {
                    Console.WriteLine("[ 09-29 10:00:01.000  123:  456 I/Test ]\nwork profile log\n");
                    Console.Out.Flush();
                    Thread.Sleep(20000);
                }
                else if (args is [_, _, "logcat", "-v", "long", ..] && args.Contains("--uid=10001"))
                {
                    Console.WriteLine("[ 09-29 10:00:00.000  123:  456 D/AiBrowserHttp ]");
                    Console.WriteLine("[HTTP#3][/books][REQUEST][1/1] Method: GET\nURL: https://example.test/books\n");
                    Console.WriteLine("[ 09-29 10:00:00.010  123:  456 D/AiBrowserHttp ]");
                    Console.WriteLine("[HTTP#3][/books][RESPONSE][1/1] Status: 200 OK (1250ms)\nBody: {\"token\":\"fixture-secret\",\"data\":{\"count\":3}}\n");
                    Console.Out.Flush();
                    Thread.Sleep(20000);
                }
                else return 1;
                return 0;
            }
            if (serial == Serial && command == "shell" && (File.ReadAllText(FileAt("mode")) != "network" || args[3] == "ip"))
            {
                File.AppendAllText(FileAt("slow"), args[3] + " ");
                Thread.Sleep(15000);
            }
            if (command == "get-devpath") Console.WriteLine(serial == "USB_A" ? "usb:1-2" : "unknown");
            else if (args[3] == "settings") Console.WriteLine("USB name");
            else if (args[3] == "getprop") Console.WriteLine("[ro.build.version.release]: [15]");
            return 0;
        }
        return 1;
    }

    private static MainWindow Window(string mode)
    {
        File.WriteAllText(FileAt("mode"), mode);
        var window = new MainWindow();
        Field("_adbService").SetValue(window, new AdbService(Tools));
        return window;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static async Task UntilAsync(Func<bool> condition, int seconds = 5)
    {
        var start = Stopwatch.StartNew();
        while (!condition() && start.Elapsed < TimeSpan.FromSeconds(seconds)) await Task.Delay(50);
        Check(condition(), "Condition did not become true in time");
    }

    private static async Task RefreshAsync()
    {
        var window = Window("slow");
        var watch = Stopwatch.StartNew();
        await (Task)Method("RefreshDevicesAsync").Invoke(window, null)!;
        var basicMs = watch.ElapsedMilliseconds;
        Check(window.Devices.Count == 2, "Did not show both rows while one wireless shell was stuck");
        await UntilAsync(() => File.Exists(FileAt("slow")));
        await UntilAsync(() => window.Devices.Any(d => d.DisplayName == "USB name"));
        Check(window.Devices.Single(d => d.Serial == Serial).Device.DetailsError.Length == 0, "Fast device waited for the slow one");
        Console.WriteLine($"Both rows after {basicMs} ms, USB details by {watch.ElapsedMilliseconds} ms");
        await UntilAsync(() => window.Devices.Single(d => d.Serial == Serial).Device.TimedOutAt.HasValue, 10);
        Check(window.Devices.Single(d => d.Serial == Serial).Device.DetailsError == AdbService.DeviceDetailsTimeoutMessage, "Missing timeout");
        Check(!File.ReadAllText(FileAt("slow")).Contains("getprop"), "Timeout did not abort subsequent probes");
    }

    private static async Task PartialDetailsAsync()
    {
        var window = Window("network");
        await (Task)Method("RefreshDevicesAsync").Invoke(window, null)!;
        await UntilAsync(() => window.Devices.Single().Device.TimedOutAt == DeviceProbeStep.Network, 10);
        var row = window.Devices.Single();
        Check(row.DisplayName == "USB name" && row.Device.AndroidVersion == "15" &&
            row.Device.DetailsError == AdbService.DeviceDetailsTimeoutMessage, "IP timeout discarded successful device properties");
    }

    private static async Task QueuedRefreshAsync()
    {
        File.WriteAllText(FileAt("polls"), "");
        var window = Window("wait");
        var refresh = (Task)Method("RefreshDevicesAsync").Invoke(window, null)!;
        await UntilAsync(() => File.Exists(FileAt("listing")));
        for (var i = 0; i < 4; i++) Method("RefreshButton_Click").Invoke(window, [window, new RoutedEventArgs()]);
        await refresh;
        Check(File.ReadAllText(FileAt("polls")).Length == 2, "Manual refresh was lost or not coalesced");
    }

    private static async Task TransientFailureAsync()
    {
        var window = Window("error");
        var row = new DeviceRow(new DeviceInfo("USB_B", "USB", "device")) { IsSelected = true };
        window.Devices.Add(row);
        await (Task)Method("RefreshDevicesAsync").Invoke(window, null)!;
        Check(row.IsReady && row.IsSelected, "A single list error invalidated a working device");
        await (Task)Method("RefreshDevicesAsync").Invoke(window, null)!;
        Check(!row.IsReady && !row.IsSelected, "Repeated list failures left a stale device actionable");
    }

    private static async Task DisconnectAsync()
    {
        var window = Window("disconnect");
        using var mirrors = new MirrorService(Tools);
        Field("_mirrorService").SetValue(window, mirrors);
        mirrors.Changed += Method("MirrorService_Changed").CreateDelegate<Action<MirrorEvent>>(window);
        var bars = (IDictionary)Field("_mirrorToolbars").GetValue(window)!;
        var info = new DeviceInfo(Serial, "Fixture", "device") { Transport = DeviceTransport.Network };
        window.Devices.Add(new DeviceRow(info));
        try
        {
            mirrors.Start(info, new MirrorOptions());
            await UntilAsync(() => bars.Contains(Serial));
            var bar = bars[Serial]!;
            var timer = (DispatcherTimer)bar.GetType().GetField("_timer", Hidden)!.GetValue(bar)!;
            var result = await (Task<DisconnectResult>)Method("DisconnectDeviceAsync").Invoke(window, [info, CancellationToken.None])!;
            await Task.Delay(500);
            Check(result.Disconnected && window.Devices.Count == 0 && !mirrors.IsRunning(Serial), "Disconnect failed");
            Check(!timer.IsEnabled && bars.Count == 0, "Toolbar still polling after wireless disconnect");
        }
        finally { Method("DisposeMirrorDisplay").Invoke(window, null); }
    }

    private static async Task LogBurstAsync()
    {
        var window = Window("empty");
        var callback = Method("MirrorService_Changed").CreateDelegate<Action<MirrorEvent>>(window);
        var posts = 0;
        void Count(object? sender, DispatcherHookEventArgs args) => posts++;
        window.Dispatcher.Hooks.OperationPosted += Count;
        try { for (var n = 0; n < 2000; n++) callback(new MirrorEvent(Serial, "line-" + n, true)); }
        finally { window.Dispatcher.Hooks.OperationPosted -= Count; }
        await UntilAsync(() => window.MirrorLogs.LastOrDefault()?.EndsWith("line-1999") == true);
        Console.WriteLine($"Burst of 2000 events posted {posts} dispatcher operations, {window.MirrorLogs.Count} visible lines");
        Check(posts < 20 && window.MirrorLogs.Count <= 300, $"Burst posted {posts} dispatcher operations");
    }

    private static Task PreviewAsync()
    {
        var window = new LogCaptureWindow(Tools, Serial, "Test", settingsFolder: FileAt("raw-settings"));
        ((RadioButton)window.FindName("RawTab")).IsChecked = true;
        var receive = typeof(LogCaptureWindow).GetMethod("ReceiveLine", Hidden)!.CreateDelegate<Action<LogCaptureLine>>(window);
        var render = typeof(LogCaptureWindow).GetMethod("RenderPreview", Hidden)!.CreateDelegate<Action>(window);
        var text = (ListBox)window.FindName("LogText");
        var lines = Enumerable.Range(1, 10500).Select(i => $"{i} 💻").ToArray();
        for (var n = 0; n < lines.Length; n += 300)
        {
            foreach (var line in lines.Skip(n).Take(300)) receive(new LogCaptureLine(line, 'I', "Fixture", 1));
            render();
        }
        Check(text.Items.Cast<object>().Select(x => x.ToString()).SequenceEqual(lines.TakeLast(10000)), "Log eviction corrupted visible lines");
        text.SelectAll();
        receive(new LogCaptureLine("10501 💻", 'I', "Fixture", 1));
        var refresh = Stopwatch.StartNew();
        render();
        Check(refresh.ElapsedMilliseconds < 1000 && text.SelectedItems.Count == 9999 &&
              text.SelectedItems.Cast<object>().All(row => row.ToString() != "10501 💻"), "Burst lost selection or blocked UI after Ctrl+A");
        ((TextBox)window.FindName("KeywordInput")).Text = "2999";
        render();
        Check(text.Items.Count == 1 && text.Items[0].ToString() == "2999 💻", "Keyword filter did not rebuild the preview");
        window.Close();
        return Task.CompletedTask;
    }

    private static async Task HttpViewerAsync()
    {
        File.WriteAllText(FileAt("mode"), "http");
        var settings = FileAt("http-settings");
        var window = new LogCaptureWindow(Tools, Serial, "Test", settingsFolder: settings);
        T Get<T>(string id) => (T)window.FindName(id);
        void Click(string id) => Get<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string Json() => (string)window.GetType().GetField("_formatted", Hidden)!.GetValue(window)!;
        Task Import(string json) => (Task)window.GetType().GetMethod("ImportAsync", Hidden)!.Invoke(window, [Array.Empty<string>(), json])!;
        try
        {
            var root = (Grid)window.Content;
            root.Measure(new(860, 550)); root.Arrange(new Rect(0, 0, 860, 550)); root.UpdateLayout();
            var packages = Get<ComboBox>("PackageInput");
            packages.SelectedItem = "net.pro.playmods";
            var editor = (TextBox)packages.Template.FindName("PART_EditableTextBox", packages);
            editor.Text = "browser";
            Check(packages.Text == "browser" && packages.Items.Contains("com.aibrowser.android") &&
                  !packages.Items.Contains("net.pro.playmods"), "Filtering cleared application scope or kept unrelated packages");
            packages.SelectedItem = "com.aibrowser.android";
            editor.Text = "com.example.custom";
            Check(packages.Text == "com.example.custom", "Manual package was silently widened to all packages");
            window.UpdateDevices([new DeviceInfo(Serial, "Pixel", "device"), new DeviceInfo("USB_2", "Other", "device")]);
            Get<ComboBox>("DeviceInput").SelectedValue = "USB_2";
            Check(window.Serial == "USB_2", "Cannot select alternate device");
            window.PrefillAppScope("com.aibrowser.android", 0, Serial);
            Check(window.Serial == Serial && Get<TextBlock>("RuleHint").Text.Contains("AiBrowser") &&
                Get<RadioButton>("HttpTab").IsChecked == true, "App prefill did not pick matching profile");
            Get<TextBox>("FolderInput").Text = FileAt("capture");
            Get<CheckBox>("SaveLogsInput").IsChecked = true;
            Click("StartButton");
            Check(window.IsCapturing && !Get<ComboBox>("DeviceInput").IsEnabled, "Device selector not locked");
            window.PrefillAppScope("net.pro.playmods", 0, "USB_2");
            Check(window.Serial == Serial && packages.Text == "com.aibrowser.android", "Running capture target changed");
            await UntilAsync(() => Get<ListBox>("RequestList").Items.Count == 1 && Json().Contains("count"));
            Check(Json().Contains("fixture-secret") && Get<TextBlock>("SummaryText").Text.Contains("200"), "Live response must preserve original values");
            Get<ComboBox>("HttpFilter").SelectedIndex = 1;
            await UntilAsync(() => Get<ListBox>("RequestList").Items.Count == 0);
            Get<ComboBox>("HttpFilter").SelectedIndex = 2;
            await UntilAsync(() => Get<ListBox>("RequestList").Items.Count == 1);
            Click("LocateButton");
            Check(Get<ListBox>("LogText").SelectedItem?.ToString()?.Contains("[REQUEST]") == true, "HTTP request lost original row");
            await window.StopCaptureAsync();
            var raw = Directory.GetFiles(FileAt("capture"), "logcat-*.txt", SearchOption.AllDirectories);
            Check(raw.Length == 2 && raw.Any(p => File.ReadAllText(p).Contains("fixture-secret")), "Raw file was affected by display filters");
            await Import("""{"request":{"method":"POST","url":"https://example.test/one"},"response":{"status":403,"body":{"token":"fixture-secret","code":9}}}""");
            await UntilAsync(() => Json().Contains("code"));
            Check(!Get<Button>("LocateButton").IsEnabled && Json().Contains("fixture-secret"), "Offline import lost source data");
            await Import("""{"request":{"method":"POST","url":"https://example.test/one","headers":{"Authorization":"example-token"},"body":{"value":"test"}},"response":{"status":403,"body":{"USER":"user user","nested":{"x":"User"}}}}""");
            var find = Get<TextBox>("DetailSearch");
            var count = Get<TextBlock>("DetailCount");
            find.Text = "user";
            await UntilAsync(() => count.Text == "1 / 4");
            Check(Get<ListBox>("RequestList").Items.Count == 1 && Get<TextBox>("HttpSearch").Text == "", "Detail query filtered the request list");
            Click("DetailPrevious");
            Check(count.Text == "4 / 4", "Previous should wrap");
            Click("DetailNext"); Click("DetailNext");
            Check(count.Text == "2 / 4", "Next must move within the same line");
            var hitLine = Get<ListBox>("FindResultList").Items[1];
            var highlighted = (TextBlock)hitLine.GetType().GetProperty("HighlightedLine")!.GetValue(hitLine)!;
            var hits = highlighted.Inlines.OfType<System.Windows.Documents.Run>().Where(run => run.Background != null).ToArray();
            Check(hits.Length == 3 && hits[1].Text == "user" && hits[0].Text == "USER" &&
                hits[0].Background == hits[2].Background && hits[0].Background != hits[1].Background,
                "All matches should be highlighted, with a separate color for the current one");
            Get<RadioButton>("HeadersTab").IsChecked = true;
            await UntilAsync(() => count.Text == "0 / 0" && Json().Contains("example-token"));
            Check(!Get<Button>("DetailNext").IsEnabled, "No-match search should disable navigation");
            find.Text = "EXAMPLE";
            await UntilAsync(() => count.Text == "1 / 1");
            Get<RadioButton>("ResponseTab").IsChecked = true;
            find.Text = "nested"; find.Text = "USER";
            await UntilAsync(() => count.Text == "1 / 4");
            await Import(System.Text.Json.JsonSerializer.Serialize(new { response = new { status = 200, body = new { value = new string('a', 19000) + "USER" } } }));
            await UntilAsync(() => count.Text == "1 / 1");
            Check(Get<ListBox>("FindResultList").Items.Count > 1, "Long unbroken values should be searchable past preview truncation");
            Click("ClearDetailSearch");
            Check(find.Text == "" && Get<ListBox>("JsonList").Visibility == Visibility.Visible, "Clear did not restore JSON tree");
            await Import("invalid");
            Check(Get<ListBox>("RequestList").Items.Count == 1, "Bad import cleared previous results");
            Get<ComboBox>("HttpFilter").SelectedIndex = 1;
        }
        finally { await window.StopAndCloseAsync(); }
        window = new LogCaptureWindow(Tools, Serial, "Test", settingsFolder: settings);
        Check(Get<CheckBox>("SaveLogsInput").IsChecked == false && Get<TextBox>("FolderInput").Text == FileAt("capture"),
            "Reopening the log viewer should remember the directory without enabling recording");
        Check(Get<ComboBox>("PackageInput").Text == "com.aibrowser.android" &&
              Get<ComboBox>("HttpFilter").SelectedIndex == 1 && Get<TextBox>("DetailSearch").Text == "",
              "Viewer should remember selection but never detail search terms");
        window.Close();
    }

    private static async Task LogStorageAsync()
    {
        File.WriteAllText(FileAt("mode"), "http");
        var settings = FileAt("storage-settings");
        var window = new LogCaptureWindow(Tools, Serial, "Test", settingsFolder: settings);
        T Get<T>(string id) => (T)window.FindName(id);
        void Click(string id) => Get<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var save = Get<CheckBox>("SaveLogsInput");
        var folder = Get<TextBox>("FolderInput");
        var list = Get<ListBox>("RequestList");
        var raw = Get<ListBox>("LogText");
        try
        {
            window.PrefillAppScope("com.aibrowser.android", 0);
            folder.Text = FileAt("memory-only");
            Check(save.IsChecked == false && !folder.IsEnabled, "Capture must default to memory only");
            Click("StartButton");
            await UntilAsync(() => list.Items.Count == 1 && window.IsCapturing);
            Check(!save.IsEnabled && !Get<Button>("FolderButton").IsEnabled && !Directory.Exists(folder.Text),
                "Memory-only capture must not create a session directory");
            Click("PauseScrollButton");
            Check(window.IsCapturing && Get<Button>("PauseScrollButton").Content.ToString() == "继续滚动", "Pausing stopped the client");
            Click("ClearPreviewButton");
            Check(list.Items.Count == 0 && window.IsCapturing, "Clear requests stopped capture");
            Get<RadioButton>("RawTab").IsChecked = true;
            Check(raw.Items.Count > 0, "Clearing requests also cleared raw logs");
            Click("ClearPreviewButton");
            Check(raw.Items.Count == 0 && window.IsCapturing, "Clear raw stopped capture");
            Click("PauseScrollButton");
            await window.StopCaptureAsync();
            Check(!Directory.Exists(folder.Text) && !Get<Button>("FolderButton").IsEnabled, "Memory-only stop created files");
            save.IsChecked = true;
            Check(folder.IsEnabled, "Saving requires an editable folder");
            var invalid = FileAt("not-a-directory");
            File.WriteAllText(invalid, "unchanged");
            folder.Text = invalid;
            Click("StartButton");
            await UntilAsync(() => raw.Items.Count > 0 && Get<TextBlock>("StorageText").Text.Contains("失败"));
            Check(window.IsCapturing && File.ReadAllText(invalid) == "unchanged" && !Get<Button>("FolderButton").IsEnabled,
                "Storage failure interrupted stream or enabled an invalid directory");
            await window.StopCaptureAsync();
            folder.Text = FileAt("saved-session");
            Click("StartButton");
            await UntilAsync(() => Get<Button>("FolderButton").IsEnabled && raw.Items.Count > 0);
            Click("ClearPreviewButton");
            await window.StopCaptureAsync();
            Check(Directory.GetFiles(folder.Text, "session.txt", SearchOption.AllDirectories).Length == 1 &&
                Directory.GetFiles(folder.Text, "logcat-*.txt", SearchOption.AllDirectories).Any(path => File.ReadAllText(path).Contains("[HTTP#3]")),
                "Clearing memory removed saved data");
            save.IsChecked = false;
            folder.Text = "";
            Click("StartButton");
            await UntilAsync(() => !Get<Button>("FolderButton").IsEnabled && raw.Items.Count > 0 && window.IsCapturing);
            await window.StopCaptureAsync();
            Check(!Get<Button>("FolderButton").IsEnabled, "Opening the previous session folder should be disabled");
        }
        finally { await window.StopAndCloseAsync(); }
    }

    private static Task PreviewLimitsAsync()
    {
        var window = new LogCaptureWindow(Tools, Serial, "Test", settingsFolder: FileAt("preview-limit-settings"));
        T Get<T>(string id) => (T)window.FindName(id);
        void Click(string id) => Get<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var line = typeof(LogCaptureWindow).GetMethod("ReceiveLine", Hidden)!.CreateDelegate<Action<LogCaptureLine>>(window);
        var receive = typeof(LogCaptureWindow).GetMethod("ReceiveExchange", Hidden)!.CreateDelegate<Action<HttpLogExchange>>(window);
        var render = typeof(LogCaptureWindow).GetMethod("RenderPreview", Hidden)!.CreateDelegate<Action>(window);
        HttpLogExchange Request(int i) => new(new System.Text.Json.Nodes.JsonObject
        {
            ["exchangeId"] = i.ToString(),
            ["request"] = new System.Text.Json.Nodes.JsonObject { ["url"] = $"https://example.test/{i}" }
        }, i);
        var requests = Get<ListBox>("RequestList");
        var raw = Get<ListBox>("LogText");
        try
        {
            for (int i = 1; i <= 510; i++)
            {
                line(new($"request {i}", 'I', "HTTP", 1));
                receive(Request(i));
            }
            render();
            Check(requests.Items.Count == 500 && Get<TextBlock>("UrlText").Text.EndsWith("/510"), "HTTP preview limit/order");
            Get<RadioButton>("RawTab").IsChecked = true;
            Click("ClearPreviewButton");
            Get<RadioButton>("HttpTab").IsChecked = true;
            Click("LocateButton");
            Check(requests.Items.Count == 500 && Get<TextBlock>("StatusText").Text.Contains("已清空"), "Stale link after raw clear");
            Click("ClearPreviewButton");
            receive(Request(510));
            render();
            Check(requests.Items.Count == 0, "Late fragment restored a cleared request");
            Click("PauseScrollButton");
            line(new("new request", 'I', "HTTP", 1));
            receive(Request(511));
            render();
            Check(requests.Items.Count == 1, "Pausing dropped incoming HTTP records");
            Click("LocateButton");
            Check(raw.SelectedItem?.ToString() == "new request", "Line number mismatch after clearing both tabs");
            var large = new LogCaptureLine(new string('x', 16384), 'I', "HTTP", 1);
            for (int i = 0; i < 300; i++) line(large);
            render();
            Check(raw.Items.Count == 256, "Oversized raw preview exceeded its character budget");
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    }

    private static async Task ForegroundLogsAsync()
    {
        File.WriteAllText(FileAt("mode"), "http");
        var window = new LogCaptureWindow(Tools, Serial, "Test", settingsFolder: FileAt("foreground-settings"));
        T Get<T>(string id) => (T)window.FindName(id);
        void Click(string id) => Get<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var package = Get<ComboBox>("PackageInput");
        var user = Get<TextBox>("UserInput");
        var button = Get<Button>("ForegroundButton");
        var panel = Get<Border>("ForegroundPanel");
        const string browser = "topResumedActivity=ActivityRecord{abc u0 com.aibrowser.android/.Main t17}";
        const string work = "ResumedActivity: ActivityRecord{def u10 com.zapibrowser.android/.Main t18}";
        async Task ReadAsync(string output)
        {
            File.WriteAllText(FileAt("foreground"), output);
            Click("ForegroundButton");
            await UntilAsync(() => button.IsEnabled);
        }
        try
        {
            var root = (Grid)window.Content;
            root.Measure(new(860, 550)); root.Arrange(new Rect(0, 0, 860, 550)); root.UpdateLayout();
            package.Text = "manual.example";
            await ReadAsync("ACTIVITY MANAGER ACTIVITIES");
            Check(package.Text == "manual.example" && !window.IsCapturing, "No foreground widened the capture scope");
            await ReadAsync(browser + "\n" + work);
            var choice = Get<ComboBox>("ForegroundChoice");
            Check(panel.Visibility == Visibility.Visible && choice.Items.Count == 2 && package.Text == "manual.example",
                "Split-screen lookup silently chose a package");
            choice.SelectedIndex = 1;
            Click("ApplyForegroundButton");
            Check(package.Text == "com.zapibrowser.android" && user.Text == "10" && !window.IsCapturing,
                "Work profile did not prefill without starting a capture");
            await ReadAsync(browser);
            Check(package.Text == "com.aibrowser.android" && user.Text == "0" && Get<TextBlock>("RuleHint").Text.Contains("AiBrowser"),
                "One-click lookup failed to apply the app rule");
            Click("StartButton");
            var requests = Get<ListBox>("RequestList");
            await UntilAsync(() => requests.Items.Count == 1);
            await ReadAsync(browser);
            Check(panel.Visibility == Visibility.Collapsed && window.IsCapturing, "Same app restarted capture");
            await ReadAsync(work);
            Check(panel.Visibility == Visibility.Visible && window.IsCapturing && package.Text == "com.aibrowser.android",
                "Lookup changed the live capture without confirmation");
            Click("CancelForegroundButton");
            Check(requests.Items.Count == 1 && window.IsCapturing, "Cancel discarded the original capture");
            await ReadAsync(work);
            Click("ApplyForegroundButton");
            Get<RadioButton>("RawTab").IsChecked = true;
            await UntilAsync(() => window.IsCapturing && Get<ListBox>("LogText").Items.Cast<object>()
                .Any(x => x.ToString()!.Contains("work profile log")));
            Check(package.Text == "com.zapibrowser.android" && user.Text == "10" && requests.Items.Count == 0,
                "Switch did not start a fresh capture for the selected user");
            await window.StopCaptureAsync();
            File.WriteAllText(FileAt("foreground"), "delay\n" + browser);
            Click("ForegroundButton");
            await UntilAsync(() => File.Exists(FileAt("lookup-started")));
            window.SetDeviceReady(false);
            await Task.Delay(750);
            Check(!button.IsEnabled && package.Text == "com.zapibrowser.android" && panel.Visibility == Visibility.Collapsed,
                "Offline device applied a late foreground result");
        }
        finally { await window.StopAndCloseAsync(); }
    }

    private static Task ConsoleOutputAsync()
    {
        var console = new ConsolePage();
        var output = (TextBox)console.FindName("OutputText");
        var send = typeof(ConsolePage).GetMethod("QueueOutput", Hidden)!.CreateDelegate<Action<string, bool>>(console);
        var flush = typeof(ConsolePage).GetMethod("FlushOutput", Hidden)!.CreateDelegate<Action>(console);
        for (var n = 0; n < 11; n++)
        {
            send(new string('x', 51000) + "\r\n" + n, false);
            flush();
        }
        Check(output.Text.Length < 301000 && output.Text.EndsWith("\r\n10"), "Console lost the latest output during eviction");
        send("tail", true);
        flush();
        Check(output.Text.EndsWith("[stderr] tail"), "Incremental stderr lost");
        console.Shutdown();
        return Task.CompletedTask;
    }

    private static Task WirelessRowsAsync()
    {
        var discovery = new WirelessDiscoveryService(Tools, FileAt("names.json"));
        var window = new WirelessDiscoveryWindow(discovery, new PairingService(Tools), new AdbService(Tools), _ => Task.CompletedTask, _ => { });
        var phone = new DeviceInfo(Serial, "Xiaomi", "device") { Transport = DeviceTransport.Network };
        var snapshot = new WirelessDiscoverySnapshot([], "") { DeviceListConfirmed = true, WirelessDevices = [phone] };
        var hotspot = new HotspotSnapshot(true, [new("Xiaomi", "192.0.2.25"), new("POCO", "192.0.2.26")], "");
        var method = typeof(WirelessDiscoveryWindow).GetMethod("RenderSnapshot", Hidden)!;
        method.Invoke(window, [snapshot, hotspot]);
        var list = (ItemsControl)window.FindName("ServicesList");
        Check(list.Items.Count == 2, "Missing direct or hotspot-only row");
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(620, 425));
        root.Arrange(new Rect(0, 0, 620, 425));
        root.UpdateLayout();
        var boxes = Descendants(root).OfType<TextBox>().Where(b => b.Name == "ConnectionPort" && b.Visibility == Visibility.Visible).ToArray();
        Check(boxes.Length == 1, "Only a hotspot client without a connection endpoint needs port input");
        boxes[0].Text = "32931";
        method.Invoke(window, [snapshot, hotspot]);
        root.UpdateLayout();
        Check(Descendants(root).OfType<TextBox>().Any(b => b.Name == "ConnectionPort" && b.Text == "32931"), "Live discovery dropped manual input");
        var advertised = new WirelessServiceEntry("adb-unit-GUID", WirelessServiceEntry.ConnectType, Serial, null, "POCO", false);
        method.Invoke(window, [new WirelessDiscoverySnapshot([advertised], "") { DeviceListConfirmed = true }, hotspot]);
        root.UpdateLayout();
        Check(list.Items.Count == 2 && Descendants(root).OfType<TextBox>().Count(b => b.Name == "ConnectionPort" &&
            b.Visibility == Visibility.Visible) == 2, "Hotspot duplicate or missing fallback for port change");
        window.Close();
        return Task.CompletedTask;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static Task PlacementAsync()
    {
        var type = typeof(MainWindow).Assembly.GetType("AdbDesk.App.WirelessWindowPlacement")!;
        var clamp = type.GetMethod("Clamp", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<double, double, double, double, double>>();
        var top = 48 * 0.8;
        var bottom = 756 * 0.8;
        Check(clamp(250, top, bottom, bottom - top - 16) == top + 8, "125% work-area rounding");
        Check(clamp(400, 0, 1080, 560) == 400, "A fitting window moved unexpectedly");
        return Task.CompletedTask;
    }

    private static async Task CloseCaptureAsync()
    {
        var window = new NetworkCaptureWindow(Tools, Guid.NewGuid().ToString("N"), "Fixture");
        var closed = 0;
        window.Closed += (_, _) => closed++;
        window.Close();
        window.Close();
        await Task.WhenAll(window.StopAndCloseAsync(), window.StopAndCloseAsync());
        Check(window.IsClosed && closed == 1, "Capture shutdown reentered Closing");
    }

    private static async Task DiagnosticsAsync()
    {
        var type = typeof(MainWindow).Assembly.GetType("AdbDesk.App.LocalDiagnostics");
        Check(type != null, "No local crash / responsiveness monitoring");
        var folder = FileAt("diagnostics");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "stability.log"), new string('x', 1024 * 1024));
        using var log = (IDisposable)Activator.CreateInstance(type!, folder, Dispatcher.CurrentDispatcher)!;
        try { throw new IOException(@"D:\private\secret.txt " + Serial); }
        catch (IOException ex) { type!.GetMethod("RecordException")!.Invoke(log, ["test", ex]); }
        type!.GetMethod("RecordRefresh", Hidden)!.Invoke(log, [137L, 2]);
        type.GetMethod("RecordDetailTimeout", Hidden)!.Invoke(log, [DeviceProbeStep.Network, 6000L]);
        Thread.Sleep(3500); // Deliberately stall only this isolated dispatcher.
        await UntilAsync(() => Directory.Exists(folder) && Directory.GetFiles(folder).Any(p => File.ReadAllText(p).Contains("ui-stall")));
        var text = string.Join("\n", Directory.GetFiles(folder).Select(File.ReadAllText));
        Check(File.Exists(Path.Combine(folder, "stability.previous.log")), "Large diagnostics file was not rotated");
        Check(text.Contains("ms=137") && text.Contains("step=Network"), "Refresh timing or timeout stage missing");
        Check(text.Contains("IOException") && text.Contains("DiagnosticsAsync"), "Exception type or method missing");
        Check(!text.Contains("secret") && !text.Contains(Serial) && !text.Contains(@":\"), "Sensitive data recorded");
    }
}
