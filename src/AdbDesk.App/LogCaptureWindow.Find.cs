using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace AdbDesk.App;

public partial class LogCaptureWindow
{
    private CancellationTokenSource? _findOperation;
    private FindLine[] _findLines = [];
    private FindLine? _currentLine;
    private int _match, _matchCount;

    private void DetailSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (_ready) SearchDetails(true);
    }

    private void ResetDetailSearch()
    {
        _findOperation?.Cancel();
        _match = _matchCount = 0;
        _currentLine = null;
        _findLines = [];
        FindResultList.ItemsSource = null;
        FindResultList.Visibility = Visibility.Collapsed;
        JsonList.Visibility = Visibility.Visible;
        DetailNext.IsEnabled = DetailPrevious.IsEnabled = false;
        DetailCount.Text = "";
        var empty = DetailSearch.Text.Length == 0;
        ClearDetailSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        DetailSearchHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SearchDetails(bool debounce)
    {
        ResetDetailSearch();
        var query = DetailSearch.Text;
        var source = _formatted;
        if (query.Length == 0 || source.Length == 0) return;
        using var operation = new CancellationTokenSource();
        _findOperation = operation;
        var token = operation.Token;
        DetailCount.Text = "…";
        try
        {
            if (debounce) await Task.Delay(90, token);
            var result = await Task.Run(() => FindLine.Scan(source, query, token), token);
            if (token.IsCancellationRequested || _closed) return;
            (_findLines, _matchCount) = result;
            if (_matchCount == 0) { DetailCount.Text = "0 / 0"; return; }
            FindResultList.ItemsSource = _findLines;
            JsonList.Visibility = Visibility.Collapsed;
            FindResultList.Visibility = Visibility.Visible;
            DetailNext.IsEnabled = DetailPrevious.IsEnabled = true;
            MoveToMatch(0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && !_closed)
            {
                ResetDetailSearch();
                StatusText.Text = "查找失败：" + ex.Message;
            }
        }
        finally { if (_findOperation == operation) _findOperation = null; }
    }

    private void MoveToMatch(int index)
    {
        if (_matchCount == 0) return;
        _match = (index + _matchCount) % _matchCount;
        var low = 0;
        var high = _findLines.Length - 1;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_findLines[middle].EndMatch <= _match) low = middle + 1;
            else high = middle;
        }
        var line = _findLines[low];
        if (_currentLine != line) _currentLine?.Highlight(-1);
        _currentLine = line;
        line.Highlight(_match);
        DetailCount.Text = $"{_match + 1:N0} / {_matchCount:N0}";
        FindResultList.ScrollIntoView(line);
    }

    private void DetailNext_Click(object sender, RoutedEventArgs e) => MoveToMatch(_match + 1);
    private void DetailPrevious_Click(object sender, RoutedEventArgs e) => MoveToMatch(_match - 1);
    private void ClearDetailSearch_Click(object sender, RoutedEventArgs e)
    {
        DetailSearch.Clear();
        DetailSearch.Focus();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HttpTab.IsChecked != true || _selected is null) return;
        var focus = DetailSearch.IsKeyboardFocusWithin;
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            DetailSearch.Focus();
            DetailSearch.SelectAll();
        }
        else if (focus && e.Key == Key.Escape) DetailSearch.Clear();
        else if (e.Key == Key.F3 || (focus && e.Key is Key.Enter or Key.Up or Key.Down))
        {
            var reverse = e.Key == Key.Up || (e.Key != Key.Down && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            MoveToMatch(_match + (reverse ? -1 : 1));
        }
        else return;
        e.Handled = true;
    }

    // A temporary, expanded view keeps the JSON tree's folds and selection untouched.
    // Index matches by line, not by individual hit. Only realized lines create WPF runs.
    private sealed class FindLine(string source, string query, int start, int length, int firstMatch, int endMatch)
        : INotifyPropertyChanged
    {
        public int Start => start;
        public int EndMatch => endMatch;
        private int End => start + length;
        private int _active = -1;
        private bool _reveal;
        public event PropertyChangedEventHandler? PropertyChanged;

        public static (FindLine[] Lines, int Count) Scan(string text, string query, CancellationToken token)
        {
            var rows = new List<FindLine>();
            var count = 0;
            int pos = 0;
            while (pos < text.Length)
            {
                var newline = text.IndexOf('\n', pos);
                var end = newline < 0 ? text.Length : newline;
                if (end > pos && text[end - 1] == '\r') end--;
                do
                {
                    token.ThrowIfCancellationRequested();
                    // Very long values (including compact JSON) must remain searchable past
                    // the normal preview limit. Never split a hit or a UTF-16 pair.
                    var stop = Math.Min(end, pos + 384);
                    if (stop < end && char.IsHighSurrogate(text[stop - 1])) stop--;
                    var first = count;
                    var cursor = pos;
                    var limit = Math.Min(end, stop + query.Length - 1);
                    while (cursor < stop)
                    {
                        var offset = text.IndexOf(query, cursor, limit - cursor, StringComparison.OrdinalIgnoreCase);
                        if (offset < 0 || offset >= stop) break;
                        count++;
                        cursor = offset + query.Length;
                        if (cursor > stop) stop = cursor;
                    }
                    rows.Add(new(text, query, pos, stop - pos, first, count));
                    pos = stop;
                } while (pos < end);
                if (newline < 0) break;
                pos = newline + 1;
            }
            return (count > 0 ? rows.ToArray() : [], count);
        }

        public static string Copy(FindLine[] rows)
        {
            var text = new StringBuilder();
            int previous = -1;
            foreach (var row in rows)
            {
                if (previous != -1 && previous != row.Start) text.AppendLine();
                text.Append(row.Text);
                previous = row.End;
            }
            return text.ToString();
        }

        private string Text => source.Substring(start, length);

        public void Highlight(int match)
        {
            _active = match;
            _reveal = match >= 0;
            PropertyChanged?.Invoke(this, new(nameof(HighlightedLine)));
        }

        public TextBlock HighlightedLine
        {
            get
            {
                var text = Text;
                var block = new TextBlock { TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
                int separator = text.IndexOf("\": ", StringComparison.Ordinal);
                int valueStart = separator < 0 ? 0 : separator + 3;
                var color = text.AsSpan(valueStart).TrimStart() is ['"', ..] ? Brushes.SeaGreen : Brushes.DarkSlateBlue;

                void Plain(int from, int to)
                {
                    if (from < valueStart)
                    {
                        block.Inlines.Add(new Run(text[from..Math.Min(valueStart, to)]) { Foreground = Brushes.RoyalBlue });
                        from = valueStart;
                    }
                    if (from < to) block.Inlines.Add(new Run(text[from..to]) { Foreground = color });
                }

                var pos = 0;
                for (var n = firstMatch; n < endMatch; n++)
                {
                    int hit = text.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase);
                    if (hit < 0) break;
                    if (hit > pos) Plain(pos, hit);
                    pos = hit + query.Length;
                    var active = n == _active;
                    // Keep dense hits individually navigable without creating hundreds of
                    // adjacent same-color runs per line in long encoded values.
                    if (!active)
                    {
                        while (n + 1 < endMatch && n + 1 != _active &&
                               text.AsSpan(pos).StartsWith(query, StringComparison.OrdinalIgnoreCase))
                        {
                            pos += query.Length;
                            n++;
                        }
                    }
                    var run = new Run(text[hit..pos])
                    {
                        Background = active ? Brushes.DarkOrange : Brushes.Khaki,
                        Foreground = Brushes.Black
                    };
                    block.Inlines.Add(run);
                    if (active) block.Loaded += (_, _) =>
                    {
                        if (!_reveal || _active < 0) return;
                        _reveal = false;
                        run.BringIntoView();
                    };
                }
                if (pos < text.Length) Plain(pos, text.Length);
                return block;
            }
        }
    }
}
