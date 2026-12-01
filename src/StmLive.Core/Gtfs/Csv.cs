using System.Text;

namespace StmLive.Core.Gtfs;

/// <summary>
/// Streaming RFC 4180 reader for GTFS text files: quoted fields, doubled quotes, UTF-8 BOM.
/// One row at a time so an 8M-row stop_times.txt never sits in memory.
/// </summary>
public sealed class CsvReader : IDisposable
{
    private readonly TextReader _reader;
    private readonly Dictionary<string, int> _columns;
    private readonly List<string> _fields = new();
    private readonly StringBuilder _sb = new();

    public CsvReader(Stream stream)
    {
        _reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16);
        if (!ReadRecord()) throw new InvalidDataException("CSV file is empty");
        _columns = _fields.Select((name, i) => (name: name.Trim(), i)).ToDictionary(x => x.name, x => x.i, StringComparer.Ordinal);
    }

    public bool HasColumn(string name) => _columns.ContainsKey(name);

    public int Column(string name) =>
        _columns.TryGetValue(name, out var i) ? i : throw new InvalidDataException($"Missing column '{name}'");

    public int ColumnOrMinusOne(string name) => _columns.TryGetValue(name, out var i) ? i : -1;

    public bool Read() => ReadRecord();

    public string this[int index] => index >= 0 && index < _fields.Count ? _fields[index] : "";

    public string? Optional(int index) => index < 0 || index >= _fields.Count || _fields[index].Length == 0 ? null : _fields[index];

    private bool ReadRecord()
    {
        _fields.Clear();
        _sb.Clear();
        var inQuotes = false;
        var any = false;
        while (true)
        {
            var c = _reader.Read();
            if (c == -1)
            {
                if (!any && _sb.Length == 0 && _fields.Count == 0) return false;
                _fields.Add(_sb.ToString());
                return true;
            }
            any = true;
            var ch = (char)c;
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (_reader.Peek() == '"') { _reader.Read(); _sb.Append('"'); }
                    else inQuotes = false;
                }
                else _sb.Append(ch);
                continue;
            }
            switch (ch)
            {
                case '"': inQuotes = true; break;
                case ',': _fields.Add(_sb.ToString()); _sb.Clear(); break;
                case '\r': break;
                case '\n':
                    _fields.Add(_sb.ToString());
                    if (_fields.Count == 1 && _fields[0].Length == 0) { _fields.Clear(); _sb.Clear(); any = false; continue; } // blank line
                    return true;
                default: _sb.Append(ch); break;
            }
        }
    }

    public void Dispose() => _reader.Dispose();
}

public static class GtfsTime
{
    /// <summary>Parses GTFS "HH:MM:SS" (hours may exceed 23) into seconds.</summary>
    public static int ParseSeconds(string s)
    {
        var span = s.AsSpan().Trim();
        var a = span.IndexOf(':');
        var b = span.LastIndexOf(':');
        if (a <= 0 || b == a) throw new FormatException($"Bad GTFS time '{s}'");
        return int.Parse(span[..a]) * 3600 + int.Parse(span[(a + 1)..b]) * 60 + int.Parse(span[(b + 1)..]);
    }

    public static DateOnly ParseDate(string s) =>
        DateOnly.ParseExact(s.Trim(), "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    public static readonly TimeZoneInfo Montreal = TimeZoneInfo.FindSystemTimeZoneById("America/Montreal");

    /// <summary>
    /// GTFS service-day time to an instant: "noon minus 12 h" of the service date in local time, plus seconds.
    /// Correct on daylight-saving days, unlike midnight + seconds.
    /// </summary>
    public static DateTimeOffset ToInstant(DateOnly serviceDate, int seconds)
    {
        var noonLocal = serviceDate.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Unspecified);
        var noonUtc = TimeZoneInfo.ConvertTimeToUtc(noonLocal, Montreal);
        return new DateTimeOffset(noonUtc, TimeSpan.Zero).AddHours(-12).AddSeconds(seconds);
    }

    public static DateOnly LocalDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Montreal).DateTime);
}
