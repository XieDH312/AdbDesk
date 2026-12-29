using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AdbDesk.Core;

public sealed record HttpLogRecord(long LineNumber, string LoggedAt, int Pid, int Tid,
    char Level, string Tag, string Message, string RawHeader);

/// <summary>One logcat -v long stream, with independent raw preview and HTTP projections.</summary>
public sealed class HttpLogStream
{
    private static readonly Regex Header = new(
        @"^\[\s*((?:\d{4}-)?\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d+)\s+(\d+):\s*(\d+)\s+([VDIWEFA])/([^\]]+)\]$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private const int MaxRecord = 1024 * 1024;
    private readonly StringBuilder _line = new(), _message = new();
    private readonly Action<LogCaptureLine> _preview;
    private readonly Action<string> _warn;
    private readonly HttpLogProfile _profile;
    private readonly Action<HttpLogRecord> _accept;
    private readonly Action _complete;
    private HttpLogRecord? _record;
    private bool _matched, _overflow;
    private long _row;

    public HttpLogStream(HttpLogProfile profile, string serial, Action<LogCaptureLine> preview,
        Action<HttpLogExchange> publish, Action<string> warn)
    {
        _profile = profile;
        _preview = preview;
        _warn = warn;
        void Publish(JsonObject json, long line) => publish(new HttpLogExchange(json, line));
        if (profile.ParserType == "legacy-sequence")
        {
            var parser = new LegacyHttpParser(profile, serial, Publish);
            _accept = parser.Accept;
            _complete = parser.Complete;
        }
        else
        {
            var parser = new StructuredHttpParser(profile, serial, Publish);
            _accept = parser.Accept;
            _complete = parser.Complete;
        }
    }

    public void Append(string chunk)
    {
        foreach (var c in chunk)
        {
            if (c == '\n') EndLine();
            else if (c != '\r')
            {
                if (_line.Length == MaxRecord)
                {
                    _overflow = true;
                    Preview(_line.ToString());
                    _line.Clear();
                }
                _line.Append(c);
            }
        }
    }

    public void Complete()
    {
        if (_line.Length != 0) EndLine();
        EndRecord();
        try { _complete(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Warn(ex); }
    }

    private void EndLine()
    {
        var line = _line.ToString();
        _line.Clear();
        if (line.Length == 0) { EndRecord(); return; }
        if (line[0] == '[' && line.Length <= 2048 && Header.Match(line) is { Success: true } header &&
            int.TryParse(header.Groups[2].Value, out var pid) && int.TryParse(header.Groups[3].Value, out var tid))
        {
            EndRecord();
            _record = new(_row + 1, header.Groups[1].Value, pid, tid,
                header.Groups[4].Value[0], header.Groups[5].Value.Trim(), "", line);
            _matched = _profile.Accepts(_record.Tag, _record.Level);
            return;
        }
        Preview(line);
        if (!_matched || _overflow) return;
        if (_message.Length + line.Length + 1 > MaxRecord) { _overflow = true; return; }
        if (_message.Length > 0) _message.Append('\n');
        _message.Append(line);
    }

    private void Preview(string line)
    {
        var record = _record;
        if (record is not null && _row + 1 == record.LineNumber)
            line = $"{record.LoggedAt} {record.Pid,5} {record.Tid,5} {record.Level} {record.Tag}: {line}";
        for (var pos = 0; pos < line.Length;)
        {
            var length = Math.Min(16384, line.Length - pos);
            if (char.IsHighSurrogate(line[pos + length - 1]) && length > 1 && pos + length < line.Length) length--;
            _preview(new(line.Substring(pos, length), record?.Level, record?.Tag ?? "", record?.Pid));
            _row++;
            pos += length;
        }
    }

    private void EndRecord()
    {
        if (_matched && _overflow) _warn("单条接口日志超过解析上限，已保留原始文件。");
        else if (_record is not null && _message.Length > 0)
        {
            // An unsupported or malformed payload must not terminate the raw capture.
            try { _accept(_record with { Message = _message.ToString() }); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Warn(ex); }
        }
        _message.Clear();
        _record = null;
        _matched = _overflow = false;
    }

    private void Warn(Exception error) => _warn($"部分接口解析失败（{error.GetType().Name}），请查看原始日志。");
}
