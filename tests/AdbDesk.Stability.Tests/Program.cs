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
            foreach (var check in new Func<Task>[] { RefreshAsync, PartialDetailsAsync, QueuedRefreshAsync, TransientFailureAsync, DisconnectAsync, LogBurstAsync, PreviewAsync, ConsoleOutputAsync, PlacementAsync, WirelessRowsAsync, CloseCaptureAsync, DiagnosticsAsync })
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
        var window = new LogCaptureWindow(Tools, Serial, "Test");
        var receive = typeof(LogCaptureWindow).GetMethod("ReceiveLine", Hidden)!.CreateDelegate<Action<LogCaptureLine>>(window);
        var render = typeof(LogCaptureWindow).GetMethod("RenderPreview", Hidden)!.CreateDelegate<Action>(window);
        var text = (TextBox)window.FindName("LogText");
        var lines = Enumerable.Range(1, 3000).Select(i => $"{i} 💻").ToArray();
        for (var n = 0; n < 3000; n += 300)
        {
            foreach (var line in lines.Skip(n).Take(300)) receive(new LogCaptureLine(line, 'I', "Fixture", 1));
            render();
        }
        Check(text.Text == string.Join(Environment.NewLine, lines.TakeLast(2500)), "Log eviction corrupted visible lines");
        ((TextBox)window.FindName("KeywordInput")).Text = "2999";
        render();
        Check(text.Text == "2999 💻", "Keyword filter did not rebuild the preview");
        window.Close();
        return Task.CompletedTask;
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
