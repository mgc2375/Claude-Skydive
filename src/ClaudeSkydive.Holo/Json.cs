using System.Globalization;
using System.Text;

namespace ClaudeSkydive.Holo;

/// <summary>Malformed JSON or a message that breaks docs/holo.md.</summary>
public sealed class HoloFormatException : Exception
{
    public HoloFormatException(string message) : base(message) { }
}

/// <summary>
/// A tiny JSON reader. It exists so the add-in needs no System.Text.Json inside Revit (net48 add-ins
/// that bring their own copy fight over assembly versions). Values are: <see cref="Dictionary{TKey,TValue}"/>
/// (objects), <see cref="List{T}"/> of object (arrays), <see cref="string"/>, <see cref="JsonNumber"/>,
/// <see cref="bool"/> and null.
/// </summary>
internal static class JsonReader
{
    public static object? Parse(string text)
    {
        var i = 0;
        var v = Value(text, ref i, 0);
        Ws(text, ref i);
        if (i != text.Length) throw new HoloFormatException("trailing characters after JSON value");
        return v;
    }

    private static void Ws(string s, ref int i)
    {
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
    }

    private static object? Value(string s, ref int i, int depth)
    {
        if (depth > 32) throw new HoloFormatException("JSON nested too deep");
        Ws(s, ref i);
        if (i >= s.Length) throw new HoloFormatException("unexpected end of JSON");
        var c = s[i];
        switch (c)
        {
            case '{':
            {
                i++;
                var o = new Dictionary<string, object?>(StringComparer.Ordinal);
                Ws(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return o; }
                while (true)
                {
                    Ws(s, ref i);
                    if (i >= s.Length || s[i] != '"') throw new HoloFormatException("expected a property name");
                    var key = Str(s, ref i);
                    Ws(s, ref i);
                    if (i >= s.Length || s[i] != ':') throw new HoloFormatException("expected ':'");
                    i++;
                    o[key] = Value(s, ref i, depth + 1);
                    Ws(s, ref i);
                    if (i >= s.Length) throw new HoloFormatException("unexpected end of JSON");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return o; }
                    throw new HoloFormatException("expected ',' or '}'");
                }
            }
            case '[':
            {
                i++;
                var a = new List<object?>();
                Ws(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return a; }
                while (true)
                {
                    a.Add(Value(s, ref i, depth + 1));
                    Ws(s, ref i);
                    if (i >= s.Length) throw new HoloFormatException("unexpected end of JSON");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return a; }
                    throw new HoloFormatException("expected ',' or ']'");
                }
            }
            case '"':
                return Str(s, ref i);
            case 't': Word(s, ref i, "true"); return true;
            case 'f': Word(s, ref i, "false"); return false;
            case 'n': Word(s, ref i, "null"); return null;
            default:
                if (c == '-' || (c >= '0' && c <= '9')) return Num(s, ref i);
                throw new HoloFormatException($"unexpected character '{c}'");
        }
    }

    private static void Word(string s, ref int i, string w)
    {
        if (string.CompareOrdinal(s, i, w, 0, w.Length) != 0) throw new HoloFormatException($"expected {w}");
        i += w.Length;
    }

    private static JsonNumber Num(string s, ref int i)
    {
        var start = i;
        if (s[i] == '-') i++;
        while (i < s.Length && ((s[i] >= '0' && s[i] <= '9') || s[i] == '.' || s[i] == 'e' || s[i] == 'E' || s[i] == '+' || s[i] == '-')) i++;
        var raw = s.Substring(start, i - start);
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) throw new HoloFormatException($"bad number '{raw}'");
        return new JsonNumber(raw);
    }

    private static string Str(string s, ref int i)
    {
        i++; // opening quote
        var sb = new StringBuilder();
        while (true)
        {
            if (i >= s.Length) throw new HoloFormatException("unterminated string");
            var c = s[i++];
            if (c == '"') return sb.ToString();
            if (c < 0x20) throw new HoloFormatException("control character in string");
            if (c != '\\') { sb.Append(c); continue; }
            if (i >= s.Length) throw new HoloFormatException("unterminated escape");
            var e = s[i++];
            switch (e)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (i + 4 > s.Length || !int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                        throw new HoloFormatException("bad \\u escape");
                    sb.Append((char)code);
                    i += 4;
                    break;
                default: throw new HoloFormatException($"bad escape '\\{e}'");
            }
        }
    }
}

/// <summary>A JSON number, kept as its text so ids parse exactly as integers.</summary>
internal sealed class JsonNumber
{
    public JsonNumber(string raw) => Raw = raw;
    public string Raw { get; }
    public double AsDouble() => double.Parse(Raw, NumberStyles.Float, CultureInfo.InvariantCulture);

    public long AsLong()
    {
        if (long.TryParse(Raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l;
        var d = AsDouble();
        if (d != Math.Floor(d) || d < long.MinValue || d > long.MaxValue) throw new HoloFormatException($"'{Raw}' is not an integer");
        return (long)d;
    }
}

/// <summary>Writes compact JSON: objects only as far as the messages need.</summary>
internal sealed class JsonWriter
{
    private readonly StringBuilder _sb = new();
    private bool _first = true;

    public JsonWriter Begin() { _sb.Append('{'); _first = true; return this; }
    public string End() { _sb.Append('}'); return _sb.ToString(); }

    private void Key(string k)
    {
        if (!_first) _sb.Append(',');
        _first = false;
        WriteString(_sb, k);
        _sb.Append(':');
    }

    public JsonWriter Prop(string k, string v) { Key(k); WriteString(_sb, v); return this; }
    public JsonWriter Prop(string k, bool v) { Key(k); _sb.Append(v ? "true" : "false"); return this; }
    public JsonWriter Prop(string k, long v) { Key(k); _sb.Append(v.ToString(CultureInfo.InvariantCulture)); return this; }

    public JsonWriter Prop(string k, IEnumerable<long> v)
    {
        Key(k);
        _sb.Append('[');
        var first = true;
        foreach (var x in v)
        {
            if (!first) _sb.Append(',');
            first = false;
            _sb.Append(x.ToString(CultureInfo.InvariantCulture));
        }
        _sb.Append(']');
        return this;
    }

    public JsonWriter Prop(string k, IEnumerable<double> v)
    {
        Key(k);
        _sb.Append('[');
        var first = true;
        foreach (var x in v)
        {
            if (!first) _sb.Append(',');
            first = false;
            _sb.Append(Number(x));
        }
        _sb.Append(']');
        return this;
    }

    internal static string Number(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x)) return "0";
        return x.ToString("R", CultureInfo.InvariantCulture);
    }

    internal static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}
