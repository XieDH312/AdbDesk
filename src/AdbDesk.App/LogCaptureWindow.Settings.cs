using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AdbDesk.Core;
using Microsoft.Win32;

namespace AdbDesk.App;

public partial class LogCaptureWindow
{
    private sealed record DeviceOption(string Serial, string Label, bool Ready = true);
    private sealed record LogSettings(string Serial, string Package, string User, string Folder, bool Crash, string Rule,
        bool Raw, int Level, string Tag, bool Follow, int HttpFilter, string[] Profiles);

    private const string AllPackages = "全部应用";
    private readonly Dictionary<string, string> _imported = [];
    private readonly Dictionary<string, HttpLogProfile> _profiles = HttpLogProfile.BuiltIns.ToDictionary(p => p.Id);
    private readonly string _settingsPath;
    private bool _ready, _updating;
    private CancellationTokenSource? _listing;
    private string[] _packages = [];
    private string? Package => PackageInput.Text.Trim() is "" or AllPackages ? null : PackageInput.Text.Trim();
    private HttpLogProfile? ActiveProfile => CrashInput.IsChecked == true || ProfileInput.SelectedIndex == 1 ? null :
        ProfileInput.SelectedItem as HttpLogProfile ??
        _profiles.Values.FirstOrDefault(p => Package is { } package && p.PackageNames.Contains(package)) ??
        _profiles.Values.FirstOrDefault(p => p.Id == "zapi" && !p.PackageFilter);

    private void InitializeSettings(string name, RunningApp? app)
    {
        FolderInput.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AdbDeskLogs");
        _deviceReady = _serial != "";
        DeviceInput.ItemsSource = new[] { new DeviceOption(_serial, _deviceReady ? $"{name} · {_serial}" : "选择设备（可离线导入）", _deviceReady) };
        DeviceInput.SelectedIndex = 0;
        var rule = "";
        try
        {
            if (File.Exists(_settingsPath) && new FileInfo(_settingsPath).Length <= 8 * 1024 * 1024 &&
                JsonSerializer.Deserialize<LogSettings>(File.ReadAllText(_settingsPath)) is { } saved)
            {
                foreach (var json in (saved.Profiles ?? []).Take(16))
                {
                    var profile = HttpLogProfile.Parse(json);
                    _imported[profile.Id] = json;
                    _profiles[profile.Id] = profile;
                }
                if (!string.IsNullOrWhiteSpace(saved.Folder)) FolderInput.Text = saved.Folder;
                if (saved.Serial == _serial && _deviceReady)
                {
                    PackageInput.Text = saved.Package ?? "";
                    UserInput.Text = saved.User ?? "0";
                    CrashInput.IsChecked = saved.Crash;
                    rule = saved.Rule;
                }
                RawTab.IsChecked = saved.Raw;
                HttpTab.IsChecked = !saved.Raw;
                LevelInput.SelectedIndex = Math.Clamp(saved.Level, 0, 5);
                TagInput.Text = saved.Tag ?? "";
                _follow = saved.Follow;
                HttpFilter.SelectedIndex = Math.Clamp(saved.HttpFilter, 0, 3);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { StatusText.Text = "上次设置读取不完整，请检查配置后开始采集。"; }
        RefreshProfiles(rule);
        PackageInput.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(Package_Changed), true);
        _ready = true;
        RefreshPackages();
        UpdateRuleHint();
        if (app is not null) PrefillAppScope(app.PackageName, app.UserId);
        ChangeView();
    }

    private void SaveSettings()
    {
        if (!_ready) return;
        try
        {
            var settings = new LogSettings(_serial, Package ?? "", UserInput.Text.Trim(), FolderInput.Text.Trim(),
                CrashInput.IsChecked == true, ProfileInput.SelectedIndex == 1 ? "#raw" : (ProfileInput.SelectedItem as HttpLogProfile)?.Id ?? "",
                RawTab.IsChecked == true, LevelInput.SelectedIndex, TagInput.Text, _follow, HttpFilter.SelectedIndex,
                _imported.Values.ToArray());
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var tmp = _settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(settings));
                File.Move(tmp, _settingsPath, true);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { StatusText.Text = "无法保存日志偏好设置。"; }
    }

    public void UpdateDevices(IReadOnlyList<DeviceInfo> devices)
    {
        if (_closed || _closeRequested) return;
        var choices = devices.Where(d => d.IsReady).Select(d =>
            new DeviceOption(d.Serial, $"{(d.DeviceName.Length > 0 ? d.DeviceName : d.Model)} · {d.Serial}")).ToList();
        var ready = choices.Any(c => c.Serial == _serial);
        if (!ready) choices.Insert(0, new(_serial, _serial == "" ? "选择设备（可离线导入）" : $"已离线 · {_serial}", false));
        if (DeviceInput.ItemsSource is not IEnumerable<DeviceOption> old || !old.SequenceEqual(choices))
        {
            _updating = true;
            DeviceInput.ItemsSource = choices;
            DeviceInput.SelectedValue = _serial;
            _updating = false;
        }
        SetDeviceReady(ready);
    }

    private void Device_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updating || IsCapturing || DeviceInput.SelectedItem is not DeviceOption device || device.Serial == _serial) return;
        DismissForeground();
        _listing?.Cancel();
        _serial = device.Serial;
        _deviceReady = device.Ready;
        _packages = [];
        PackageInput.Text = "";
        UserInput.Text = "0";
        ProfileInput.SelectedIndex = 0;
        RefreshPackages();
        ResetBuffer();
        ResetViews();
        SetStorage(null, null);
        StatusText.Text = "已切换设备，请选择应用后开始采集。";
        UpdateControls();
        RenderPreview();
    }

    private void User_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        DismissForeground();
        _listing?.Cancel();
        _packages = [];
        RefreshPackages();
    }

    private void RefreshPackages()
    {
        var previous = PackageInput.Text;
        var known = _profiles.Values.SelectMany(p => p.PackageNames).Distinct().ToArray();
        var choices = new[] { AllPackages }.Concat(known).Concat(_packages).Distinct().ToArray();
        _updating = true;
        PackageInput.Items.Filter = null;
        PackageInput.ItemsSource = choices;
        PackageInput.Text = previous;
        _updating = false;
        FilterPackages();
        UpdateRuleHint();
    }

    private void FilterPackages()
    {
        if (_updating || PackageInput.ItemsSource is not string[] choices) return;
        var filter = Package;
        var previous = PackageInput.Text;
        var editor = PackageInput.Template?.FindName("PART_EditableTextBox", PackageInput) as TextBox;
        var caret = editor?.CaretIndex ?? previous.Length;
        _updating = true;
        try
        {
            PackageInput.Items.Filter = filter is null || choices.Contains(filter) ? null :
                item => item is string name && (name == AllPackages || name.Contains(filter, StringComparison.OrdinalIgnoreCase));
            // Filtering away the previous selection can clear WPF's editable text.
            // Never silently widen a typed package scope to all applications.
            if (PackageInput.Text != previous)
            {
                PackageInput.Text = previous;
                if (editor is not null) editor.CaretIndex = Math.Min(caret, editor.Text.Length);
            }
        }
        finally { _updating = false; }
    }

    private async void Packages_Opened(object sender, EventArgs e)
    {
        if (!_ready || !_deviceReady || IsCapturing || _listing is not null || CanCapture?.Invoke() == false) return;
        if (!int.TryParse(UserInput.Text.Trim(), out var user)) { StatusText.Text = "请在设置中检查 Android 用户编号。"; return; }
        using var source = new CancellationTokenSource();
        _listing = source;
        try
        {
            var names = await _service.PackageNamesAsync(_serial, user, source.Token);
            if (source.IsCancellationRequested || _closed || IsCapturing) return;
            _packages = names;
            RefreshPackages();
            StatusText.Text = $"用户 {user} · 已读取 {names.Length} 个包，列表顶部另含内置或导入规则中的包名。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed && !source.IsCancellationRequested) StatusText.Text = "读取包名失败，仍可手动输入。" + ex.Message; }
        finally { _listing = null; }
    }

    private void Package_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _updating || IsCapturing) return;
        if (ForegroundPanel.Visibility == Visibility.Visible) DismissForeground();
        FilterPackages();
        if (ProfileInput.SelectedItem is HttpLogProfile { PackageFilter: true } p &&
            (Package is not { } name || !p.PackageNames.Contains(name))) ProfileInput.SelectedIndex = 0;
        UpdateRuleHint();
    }

    private void RefreshProfiles(string id)
    {
        _updating = true;
        ProfileInput.ItemsSource = new object[] { "自动匹配", "仅原始日志" }.Concat(_profiles.Values).ToArray();
        if (id != null && _profiles.TryGetValue(id, out var profile)) ProfileInput.SelectedItem = profile;
        else ProfileInput.SelectedIndex = id == "#raw" ? 1 : 0;
        _updating = false;
    }

    private void Profile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updating) return;
        ApplyProfile();
    }

    private void ApplyProfile()
    {
        if (ProfileInput.SelectedItem is HttpLogProfile { PackageFilter: true } p &&
            (Package is not { } name || !p.PackageNames.Contains(name)))
        {
            _updating = true;
            PackageInput.Text = p.PackageNames[0];
            _updating = false;
        }
        UpdateRuleHint();
        if (ActiveProfile is null) RawTab.IsChecked = true;
        else HttpTab.IsChecked = true;
    }

    private void UpdateRuleHint()
    {
        if (!_ready) return;
        PackageHint.Visibility = PackageInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ProfileInput.IsEnabled = CrashInput.IsChecked != true;
        ResetProfile.IsEnabled = ProfileInput.SelectedItem is HttpLogProfile p && _imported.ContainsKey(p.Id);
        RuleHint.Text = ActiveProfile is { } profile
            ? $"{profile.DisplayName}   ·   {profile.TagSummary}" + (profile.PackageFilter ? "   ·   指定应用 UID" : "")
            : "仅采集原始日志，可在设置中启用接口解析";
    }

    private void Crash_Click(object sender, RoutedEventArgs e) => ApplyProfile();
    private void SaveLogs_Changed(object sender, RoutedEventArgs e)
    {
        if (_ready && !IsCapturing && _captureFolder is null) SetStorage(null, null);
    }

    private void SaveLogs_Click(object sender, RoutedEventArgs e)
    {
        if (SaveLogsInput.IsChecked == true && SettingsPanel.Visibility != Visibility.Visible)
            Settings_Click(sender, e);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var show = SettingsPanel.Visibility != Visibility.Visible;
        SettingsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.Content = show ? "设置  ▴" : "设置  ▾";
    }

    private async void ImportProfile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "导入插件的接口规则（schemaVersion 1）", Filter = "规则文件 (*.json)|*.json" };
        try
        {
            var google = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Google");
            if (Directory.Exists(google))
            {
                var folder = Directory.EnumerateDirectories(google, "AndroidStudio*")
                    .OrderDescending(StringComparer.OrdinalIgnoreCase)
                    .Select(path => Path.Combine(path, "zapi-http-capture", "profiles"))
                    .FirstOrDefault(Directory.Exists);
                if (folder is not null) dialog.InitialDirectory = folder;
            }
            if (dialog.ShowDialog(this) != true) return;
            var json = await ReadLimitedAsync(dialog.FileName, 256 * 1024);
            var profile = await Task.Run(() => HttpLogProfile.Parse(json));
            if (_closed || IsCapturing) return;
            if (_imported.Count >= 16 && !_imported.ContainsKey(profile.Id)) throw new InvalidDataException("请先移除一项已导入的规则（最多 16 项）。");
            _imported[profile.Id] = json;
            _profiles[profile.Id] = profile;
            RefreshProfiles(profile.Id);
            RefreshPackages();
            CrashInput.IsChecked = false;
            ApplyProfile();
            StatusText.Text = $"已导入 {profile.DisplayName}，仅在 AdbDesk 中使用。";
            SaveSettings();
        }
        catch (Exception ex) { if (!_closed) StatusText.Text = "导入失败：" + ex.Message; }
    }

    private void ResetProfile_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileInput.SelectedItem is not HttpLogProfile p || !_imported.Remove(p.Id)) return;
        if (HttpLogProfile.BuiltIns.SingleOrDefault(rule => rule.Id == p.Id) is { } original) _profiles[p.Id] = original;
        else _profiles.Remove(p.Id);
        RefreshProfiles(p.Id);
        RefreshPackages();
        ApplyProfile();
        SaveSettings();
    }

    private static async Task<string> ReadLimitedAsync(string path, int maxBytes)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length > maxBytes) throw new InvalidDataException($"文件超过 {maxBytes / 1024:N0} KiB 上限。");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}
