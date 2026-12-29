using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AdbDesk.Core;
using Microsoft.Win32;

namespace AdbDesk.App;

public partial class LogCaptureWindow
{
    // Capture thread owns parsing. The dispatcher only receives bounded, immutable snapshots.
    private readonly List<HttpLogExchange> _history = [];
    private long _ignoreHttpThrough;
    private int _httpSize, _formatVersion;
    private readonly SemaphoreSlim _formatGate = new(1);
    private string _httpWarning = "", _section = "response", _formatted = "";
    private bool _httpDirty, _importing, _importedJson, _refreshingList;
    private HttpLogExchange? _selected;
    private JsonRow[] _jsonRows = [];

    private sealed record RequestRow(HttpLogExchange Item)
    {
        public string MethodBrush => Item.Method == "GET" ? "#087762" : "#5D42BA";
        public string StatusBrush => Item.IsError ? "#C52A36" : Item.Status.StartsWith('2') ? "#087762" : "#A55104";
        public string Duration => Item.DurationMs is { } ms ? $"{ms:N0} ms" : "—";
        public string DurationBrush => Item.DurationMs >= 1000 ? "#B95305" : "#4D617F";
        public string Subtitle => Item.Host.Length == 0 ? Item.Time : $"{Item.Time}  ·  {Item.Host}";
    }

    private void ReceiveExchange(HttpLogExchange exchange)
    {
        lock (_sync)
        {
            if (exchange.LineNumber > 0 && exchange.LineNumber <= _ignoreHttpThrough) return;
            int index = _history.FindIndex(item => item.Id == exchange.Id);
            if (index >= 0)
            {
                _httpSize -= _history[index].Size;
                _history[index] = exchange;
            }
            else _history.Add(exchange);
            _httpSize += exchange.Size;
            while (_history.Count > 500 || (_history.Count > 1 && _httpSize > 16 * 1024 * 1024))
            {
                _httpSize -= _history[0].Size;
                _history.RemoveAt(0);
            }
            _httpDirty = true;
        }
    }

    private void HttpFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        SearchHint.Visibility = HttpSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        lock (_sync) _httpDirty = true;
    }

    private void RenderRequests()
    {
        HttpLogExchange[] entries;
        string warning;
        bool imported;
        lock (_sync)
        {
            if (!_httpDirty) return;
            entries = _history.ToArray();
            warning = _httpWarning;
            imported = _importedJson;
            _httpDirty = false;
        }
        var keyword = HttpSearch.Text.Trim();
        var filter = HttpFilter.SelectedIndex;
        var filtered = entries.Reverse().Where(x => x.Matches(keyword) && filter switch
        {
            1 => x.IsError, 2 => x.DurationMs >= 1000, 3 => x.Warning.Length != 0, _ => true
        }).Select(x => new RequestRow(x)).ToArray();
        var selected = filtered.FirstOrDefault(r => ReferenceEquals(r.Item, _selected)) ??
                       filtered.FirstOrDefault(r => r.Item.Id == _selected?.Id) ?? filtered.FirstOrDefault();
        var scroll = FindScroll(RequestList);
        var top = (int)(scroll?.VerticalOffset ?? 0);
        var anchor = (!_follow || top > 0) && top < RequestList.Items.Count ? (RequestList.Items[top] as RequestRow)?.Item.Id : null;
        _refreshingList = true;
        RequestList.ItemsSource = filtered;
        RequestList.SelectedItem = selected;
        _refreshingList = false;
        if (anchor is not null) scroll?.ScrollToVerticalOffset(Math.Max(0, Array.FindIndex(filtered, r => r.Item.Id == anchor)));
        NoRequests.Text = entries.Length > 0 ? "没有匹配的请求，请调整筛选条件。" :
            IsCapturing ? "等待匹配的接口日志…" : "暂无接口请求";
        NoRequests.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewInfo.Text = $"{(imported ? "导入" : "最近")} {filtered.Length} / {entries.Length} 条请求" +
            (warning.Length > 0 ? " · " + warning : "");
        ShowRequest(selected?.Item);
    }

    private void Request_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingList) ShowRequest((RequestList.SelectedItem as RequestRow)?.Item);
    }

    private void ShowRequest(HttpLogExchange? item)
    {
        if (ReferenceEquals(item, _selected)) return;
        _selected = item;
        HttpDetails.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        HttpEmpty.Visibility = item is null ? Visibility.Visible : Visibility.Collapsed;
        if (item is not null)
        {
            SummaryText.Text = $"{item.Method}   ·   {item.Status}   ·   {new RequestRow(item).Duration}";
            UrlText.Text = item.Url;
            MetadataText.Text = string.Join("   ·   ", new[] { item.ProfileId, item.RequestId == "" ? "" : "ID " + item.RequestId, item.DetailSummary }.Where(x => x != ""));
            WarningText.Text = item.Warning;
            WarningText.Visibility = item.Warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            LocateButton.IsEnabled = item.LineNumber > 0;
            LocateButton.ToolTip = item.LineNumber == 0 ? "导入记录没有关联的本地原始日志" : "显示原文并暂停自动滚动";
        }
        FormatDetails();
    }

    private void Section_Changed(object sender, RoutedEventArgs e)
    {
        _section = (string)((RadioButton)sender).Tag;
        if (_ready) FormatDetails();
    }

    private async void FormatDetails()
    {
        var version = ++_formatVersion;
        var item = _selected;
        var section = _section;
        ResetDetailSearch();
        JsonList.ItemsSource = _jsonRows = [];
        _formatted = "";
        CopyButton.IsEnabled = SaveButton.IsEnabled = false;
        if (item is null) return;
        await _formatGate.WaitAsync();
        try
        {
            if (_closed || version != _formatVersion) return;
            var result = await Task.Run(() =>
            {
                var text = item.Format(section);
                return (text, lines: JsonRow.Split(text));
            });
            if (_closed || version != _formatVersion) return;
            _formatted = result.text;
            JsonList.ItemsSource = _jsonRows = result.lines;
            FindScroll(JsonList)?.ScrollToTop();
            CopyButton.IsEnabled = SaveButton.IsEnabled = true;
            if (DetailSearch.Text.Length > 0) SearchDetails(false);
        }
        catch (Exception) { if (!_closed && version == _formatVersion) StatusText.Text = "详情格式化失败，请检查原始记录。"; }
        finally { _formatGate.Release(); }
    }

    // Formatted JSON has exactly one value per line. Avoid building a WPF element for every token.
    private sealed class JsonRow(int index, string text, string key, string value)
    {
        public int Index => index;
        public string Text => text;
        public int End { get; private set; }
        public bool Folded { get; set; }
        public string Marker => End <= index ? "" : Folded ? "▸" : "▾";
        public string Key => key;
        public string Value => Folded ? value + (value.EndsWith('{') ? " … }" : " … ]") : value;
        public string Brush => value.TrimStart().FirstOrDefault() switch
        {
            '"' => "#077455", 't' or 'f' or 'n' => "#7940B9",
            >= '0' and <= '9' or '-' => "#215AD3", _ => "#283A56"
        };

        public static JsonRow[] Split(string json)
        {
            const int maxRows = 25000, maxWidth = 8192;
            var rows = new List<JsonRow>();
            var open = new Stack<int>();
            using var reader = new StringReader(json);
            while (reader.ReadLine() is { } text)
            {
                if (rows.Count == maxRows)
                {
                    rows.Add(new(rows.Count, "", "", "… 预览已截断，可复制或导出完整内容。"));
                    break;
                }
                var shown = text.Length > maxWidth ? text[..maxWidth] + "…（复制或导出查看完整内容）" : text;
                var split = shown.IndexOf("\": ", StringComparison.Ordinal);
                var valueStart = split < 0 ? 0 : split + 3;
                if (shown.EndsWith('{') || shown.EndsWith('[')) open.Push(rows.Count);
                else if (shown.TrimStart().FirstOrDefault() is '}' or ']' && open.TryPop(out var start)) rows[start].End = rows.Count;
                rows.Add(new(rows.Count, text, shown[..valueStart], shown[valueStart..]));
            }
            return rows.ToArray();
        }
    }

    private void Fold_Click(object sender, MouseButtonEventArgs e)
    {
        if (((TextBlock)sender).DataContext is not JsonRow row || row.End <= row.Index) return;
        row.Folded = !row.Folded;
        var visible = new List<JsonRow>();
        for (int i = 0; i < _jsonRows.Length; i++)
        {
            var line = _jsonRows[i];
            visible.Add(line);
            if (line.Folded) i = line.End;
        }
        var scroll = FindScroll(JsonList);
        var top = scroll?.VerticalOffset ?? 0;
        JsonList.ItemsSource = visible;
        scroll?.ScrollToVerticalOffset(top);
        e.Handled = true;
    }

    private void Locate_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { LineNumber: > 0 } item) return;
        string missing = "原始日志已清空或超出预览缓存。" + (_captureFolder is null ? "" : "可在采集目录查找。");
        lock (_sync)
        {
            if (item.LineNumber <= _totalLines - _lines.Count)
            {
                StatusText.Text = missing;
                return;
            }
        }
        LevelInput.SelectedIndex = 0;
        TagInput.Text = KeywordInput.Text = "";
        _follow = false;
        UpdateScrollButton();
        RawTab.IsChecked = true;
        RenderPreview();
        if (_visibleLines.FirstOrDefault(x => x.Number == item.LineNumber) is { } target)
        {
            LogText.SelectedItem = target;
            LogText.ScrollIntoView(target);
            StatusText.Text = "已定位原始日志，已清除原始日志筛选并暂停跟随。";
        }
        else StatusText.Text = missing;
    }

    private void CopyText(string text)
    {
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); StatusText.Text = "已复制到剪贴板。"; }
        catch (Exception) { StatusText.Text = "剪贴板暂不可用，请重试。"; }
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyText(_formatted);
    private void Json_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (sender == FindResultList)
        {
            var rows = FindResultList.SelectedItems.Cast<FindLine>().OrderBy(row => row.Start).ToArray();
            CopyText(rows.Length == 0 ? _formatted : FindLine.Copy(rows));
        }
        else
        {
            var rows = JsonList.SelectedItems.OfType<JsonRow>().OrderBy(row => row.Index).ToArray();
            CopyText(rows.Length == 0 ? _formatted : string.Join(Environment.NewLine, rows.Select(r => r.Text)));
        }
        e.Handled = true;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } item) return;
        var dialog = new SaveFileDialog { Title = "导出完整接口 JSON",
            Filter = "HTTP JSON (*.json)|*.json", FileName = $"http-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var json = await Task.Run(() => item.Format("json"));
            await File.WriteAllTextAsync(dialog.FileName, json);
            if (!_closed) StatusText.Text = "已导出到 " + dialog.FileName;
        }
        catch (Exception ex) { if (!_closed) StatusText.Text = "导出失败：" + ex.Message; }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "打开插件导出的 HTTP JSON", Filter = "HTTP JSON (*.json)|*.json", Multiselect = true };
        if (dialog.ShowDialog(this) != true) return;
        await ImportAsync(dialog.FileNames, null);
    }

    private async void Paste_Click(object sender, RoutedEventArgs e)
    {
        try { await ImportAsync([], Clipboard.GetText()); }
        catch (Exception) { StatusText.Text = "无法读取剪贴板。"; }
    }

    private async Task ImportAsync(string[] files, string? pasted)
    {
        if (IsCapturing || _importing || _foregroundLookup is not null) return;
        DismissForeground();
        _importing = true;
        UpdateControls();
        try
        {
            var entries = await Task.Run(async () =>
            {
                if (pasted is not null) return HttpLogExchange.Parse(pasted);
                if (files.Length is < 1 or > 200) throw new InvalidDataException("一次可导入 1 至 200 个文件。");
                var result = new List<HttpLogExchange>();
                var size = 0;
                foreach (var path in files)
                {
                    var json = await ReadLimitedAsync(path, 16 * 1024 * 1024);
                    size += json.Length;
                    if (size > 8 * 1024 * 1024) throw new InvalidDataException("合计超过 8 Mi 个字符，请分批导入。");
                    result.AddRange(HttpLogExchange.Parse(json));
                    if (result.Count > 200) throw new InvalidDataException("一次最多导入 200 条记录。");
                }
                return result;
            });
            if (_closed) return;
            lock (_sync)
            {
                _history.Clear();
                _history.AddRange(entries);
                _httpSize = entries.Sum(x => x.Size);
                _httpWarning = "";
                _importedJson = _httpDirty = true;
            }
            HttpSearch.Text = "";
            HttpFilter.SelectedIndex = 0;
            HttpTab.IsChecked = true;
            RenderRequests();
            StatusText.Text = $"已导入 {entries.Count} 条请求。原始日志页仍保留本次窗口的本地采集记录。";
        }
        catch (Exception ex) { if (!_closed) StatusText.Text = "导入失败：" + ex.Message; }
        finally { _importing = false; if (!_closed) UpdateControls(); }
    }
}
