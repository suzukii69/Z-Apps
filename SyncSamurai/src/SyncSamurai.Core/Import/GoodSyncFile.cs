using System.Text;

namespace SyncSamurai.Core.Import;

/// <summary>
/// One object from a GoodSync settings/export file (.tix): a tag name plus "key = value" pairs.
/// A value is a string, another <see cref="GsObject"/>, or a list (List&lt;object&gt;) of values.
/// </summary>
public sealed class GsObject
{
    public string Tag { get; }
    public Dictionary<string, object> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    public GsObject(string tag) { Tag = tag; }

    public string? Str(string key) => Values.TryGetValue(key, out var v) ? v as string : null;
    public GsObject? Obj(string key) => Values.TryGetValue(key, out var v) ? v as GsObject : null;
    public List<object>? List(string key) => Values.TryGetValue(key, out var v) ? v as List<object> : null;

    public int? Int(string key) => int.TryParse(Str(key), out int n) ? n : null;

    /// <summary>GoodSync writes booleans as Yes/No and leaves out settings that are at their default.</summary>
    public bool Bool(string key, bool whenMissing)
    {
        string? s = Str(key);
        if (s is null) return whenMissing;
        return s.Equals("Yes", StringComparison.OrdinalIgnoreCase) || s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    public IEnumerable<GsObject> Objects(string key) => List(key)?.OfType<GsObject>() ?? Enumerable.Empty<GsObject>();
    public IEnumerable<string> Strings(string key) => List(key)?.OfType<string>() ?? Enumerable.Empty<string>();
}

/// <summary>Reads the text format GoodSync uses for "Tools → Export All Jobs / Export Selected Jobs" (.tix).</summary>
public static class GoodSyncFile
{
    public static GsObject Parse(string text)
    {
        var p = new Parser(text);
        var t = p.Next();
        while (t.Kind != TokKind.Eof && t.Kind != TokKind.Open) t = p.Next();
        if (t.Kind != TokKind.Open)
            throw new FormatException("This isn't a GoodSync job file (no <GoodSyncSettings> found).");
        var root = p.ParseObject(t.Text);
        if (!root.Tag.Equals("GoodSyncSettings", StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"This isn't a GoodSync job file (it starts with <{root.Tag}>).");
        return root;
    }

    private enum TokKind { Eof, Str, Word, Open, Close, Eq, LParen, RParen, LBrace, RBrace, Bar }

    private readonly record struct Tok(TokKind Kind, string Text);

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;
        private Tok? _peeked;

        public Parser(string s) { _s = s; }

        public Tok Peek() => _peeked ??= Read();

        public Tok Next()
        {
            if (_peeked is { } t) { _peeked = null; return t; }
            return Read();
        }

        private Tok Read()
        {
            while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
            if (_i >= _s.Length) return new Tok(TokKind.Eof, "");
            char c = _s[_i];
            switch (c)
            {
                case '=': _i++; return new Tok(TokKind.Eq, "=");
                case '(': _i++; return new Tok(TokKind.LParen, "(");
                case ')': _i++; return new Tok(TokKind.RParen, ")");
                case '{': _i++; return new Tok(TokKind.LBrace, "{");
                case '}': _i++; return new Tok(TokKind.RBrace, "}");
                case '|': _i++; return new Tok(TokKind.Bar, "|");
                case '"':
                {
                    _i++;
                    var sb = new StringBuilder();
                    while (_i < _s.Length && _s[_i] != '"')
                    {
                        if (_s[_i] == '\\' && _i + 1 < _s.Length) { sb.Append(_s[_i + 1]); _i += 2; }
                        else sb.Append(_s[_i++]);
                    }
                    _i++; // closing quote
                    return new Tok(TokKind.Str, sb.ToString());
                }
                case '<':
                {
                    int end = _s.IndexOf('>', _i);
                    if (end < 0) end = _s.Length - 1;
                    string inner = _s[(_i + 1)..end].Trim();
                    _i = end + 1;
                    return inner.StartsWith('/') ? new Tok(TokKind.Close, inner[1..].Trim()) : new Tok(TokKind.Open, inner);
                }
                default:
                {
                    int start = _i;
                    while (_i < _s.Length && !char.IsWhiteSpace(_s[_i]) && "=(){}|<\"".IndexOf(_s[_i]) < 0) _i++;
                    return new Tok(TokKind.Word, _s[start.._i]);
                }
            }
        }

        public GsObject ParseObject(string tag)
        {
            var obj = new GsObject(tag);
            while (true)
            {
                var t = Next();
                if (t.Kind is TokKind.Eof or TokKind.Close) return obj; // lenient about which tag closes
                if (t.Kind is not (TokKind.Word or TokKind.Str)) continue;
                if (Peek().Kind != TokKind.Eq) continue;
                Next();
                obj.Values[t.Text] = ParseValue();
            }
        }

        private object ParseValue()
        {
            var t = Next();
            return t.Kind switch
            {
                TokKind.Str or TokKind.Word => t.Text,
                TokKind.Open => ParseObject(t.Text),
                TokKind.LParen => ParseList(TokKind.RParen),
                TokKind.LBrace => ParseList(TokKind.RBrace),
                _ => "",
            };
        }

        private List<object> ParseList(TokKind end)
        {
            var list = new List<object>();
            while (true)
            {
                var t = Peek();
                if (t.Kind == TokKind.Eof) return list;
                if (t.Kind == end) { Next(); return list; }
                if (t.Kind == TokKind.Bar || t.Kind == TokKind.Close || t.Kind == TokKind.Eq) { Next(); continue; }
                list.Add(ParseValue());
            }
        }
    }
}
