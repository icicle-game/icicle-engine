using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core;

/// <summary>Thrown when TOML text contains a syntax error, carrying 1-based <see cref="Line"/> and <see cref="Column"/>.</summary>
public sealed class TomlSyntaxError : FormatException
{
    public int Line { get; }
    public int Column { get; }

    public TomlSyntaxError(int line, int column, string message)
        : base($"line {line}, column {column}: {message}")
    {
        Line = line;
        Column = column;
    }
}

/// <summary>Thrown when a JSON value has no canonical TOML representation at <see cref="Path"/>.</summary>
public sealed class TomlValueError : ArgumentOutOfRangeException
{
    public string Path { get; }

    public TomlValueError(string path, string message)
        : base(path, $"{path}: {message}")
    {
        Path = path;
    }
}

/// <summary>Optional JSON Schema wrapper guiding canonical TOML key ordering, number typing, and table arrays.</summary>
public sealed record TomlEmitSchema(JsonObject Schema)
{
    [return: NotNullIfNotNull(nameof(schema))]
    public static implicit operator TomlEmitSchema?(JsonObject? schema) =>
        schema is null ? null : new TomlEmitSchema(schema);
}

/// <summary>Zero-dependency TOML 1.0 (plus TOML 1.1 multi-line inline tables / <c>\e</c> / <c>\xHH</c>) codec.</summary>
public static class TomlCodec
{
    public const int MaxDepth = 64;

    public static JsonObject Parse(string text) => TomlParser.Parse(text);

    public static string Emit(JsonObject doc, TomlEmitSchema? schema = null) =>
        TomlEmitter.Emit(doc, schema?.Schema);
}

/// <summary>Zero-dependency TOML parser returning <see cref="JsonObject"/> trees.</summary>
public static class TomlParser
{
    public static JsonObject Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var state = new Parser(text);
        return state.ParseDocument();
    }

    private enum TableState
    {
        Implicit,
        Explicit,
        Dotted,
        Inline,
    }

    private sealed class Parser
    {
        private readonly string _src;
        private int _pos;
        private int _line = 1;
        private int _col = 1;
        private int _depth;
        private readonly Dictionary<JsonObject, TableState> _tableStates = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<JsonArray> _arrayTables = new(ReferenceEqualityComparer.Instance);

        public Parser(string src)
        {
            _src = src;
            if (_src.Length > 0 && _src[0] == '\uFEFF')
            {
                _pos = 1;
            }
        }

        private bool Eof => _pos >= _src.Length;
        private char Peek(int offset = 0) => _pos + offset < _src.Length ? _src[_pos + offset] : '\0';

        private char Advance()
        {
            var c = _src[_pos++];
            if (c == '\n')
            {
                _line++;
                _col = 1;
            }
            else
            {
                _col++;
            }
            return c;
        }

        private TomlSyntaxError Fail(string message) => new(_line, _col, message);

        private TomlSyntaxError FailAt(int line, int col, string message) => new(line, col, message);

        private void SkipWs()
        {
            while (!Eof && Peek() is ' ' or '\t') Advance();
        }

        private void SkipComment()
        {
            if (!Eof && Peek() == '#')
            {
                Advance();
                while (!Eof)
                {
                    var c = Peek();
                    if (c == '\n') break;
                    if (c == '\r')
                    {
                        if (Peek(1) == '\n') break;
                        throw Fail("bare CR is not allowed in comment");
                    }
                    if ((c < 0x20 && c != '\t') || c == 0x7F)
                        throw Fail("control character is not allowed in comment");
                    Advance();
                }
            }
        }

        private void SkipWsAndNewlines()
        {
            while (!Eof)
            {
                var c = Peek();
                if (c is ' ' or '\t' or '\n')
                {
                    Advance();
                }
                else if (c == '\r')
                {
                    if (Peek(1) != '\n') throw Fail("bare CR is not allowed");
                    Advance();
                    Advance();
                }
                else if (c == '#')
                {
                    SkipComment();
                }
                else
                {
                    break;
                }
            }
        }

        private void ExpectLineEnd()
        {
            SkipWs();
            SkipComment();
            if (Eof) return;
            var c = Peek();
            if (c == '\n')
            {
                Advance();
                return;
            }
            if (c == '\r' && Peek(1) == '\n')
            {
                Advance();
                Advance();
                return;
            }
            throw Fail($"unexpected character '{c}', expected end of line");
        }

        public JsonObject ParseDocument()
        {
            var root = new JsonObject();
            _tableStates[root] = TableState.Implicit;
            var current = root;

            while (true)
            {
                SkipWsAndNewlines();
                if (Eof) break;

                if (Peek() == '[')
                {
                    if (Peek(1) == '[')
                    {
                        Advance();
                        Advance();
                        SkipWs();
                        var keyPath = ParseKeyPath();
                        SkipWs();
                        if (Peek() != ']' || Peek(1) != ']')
                            throw Fail("expected ']]' to close array-of-tables header");
                        Advance();
                        Advance();
                        ExpectLineEnd();
                        current = OpenArrayTable(root, keyPath);
                    }
                    else
                    {
                        Advance();
                        SkipWs();
                        var keyPath = ParseKeyPath();
                        SkipWs();
                        if (Peek() != ']')
                            throw Fail("expected ']' to close table header");
                        Advance();
                        ExpectLineEnd();
                        current = OpenStandardTable(root, keyPath);
                    }
                }
                else
                {
                    ParseKeyValue(current, isInline: false);
                    ExpectLineEnd();
                }
            }

            return root;
        }

        private List<string> ParseKeyPath()
        {
            var parts = new List<string>(2) { ParseSimpleKey() };
            while (true)
            {
                SkipWs();
                if (Peek() != '.') break;
                Advance();
                SkipWs();
                if (parts.Count >= TomlCodec.MaxDepth)
                    throw Fail($"maximum nesting depth ({TomlCodec.MaxDepth}) exceeded");
                parts.Add(ParseSimpleKey());
            }
            return parts;
        }

        private string ParseSimpleKey()
        {
            if (Eof) throw Fail("expected key");
            var c = Peek();
            if (c == '"')
            {
                if (Peek(1) == '"' && Peek(2) == '"')
                    throw Fail("multi-line basic string cannot be used as a key");
                return ParseBasicString();
            }
            if (c == '\'')
            {
                if (Peek(1) == '\'' && Peek(2) == '\'')
                    throw Fail("multi-line literal string cannot be used as a key");
                return ParseLiteralString();
            }
            var start = _pos;
            while (!Eof && IsBareKeyChar(Peek())) Advance();
            if (_pos == start) throw Fail($"invalid key character '{c}'");
            return _src[start.._pos];
        }

        private static bool IsBareKeyChar(char c) =>
            (c >= 'A' && c <= 'Z') ||
            (c >= 'a' && c <= 'z') ||
            (c >= '0' && c <= '9') ||
            c == '_' ||
            c == '-';

        private JsonObject OpenStandardTable(JsonObject root, List<string> path)
        {
            var cur = root;
            for (var i = 0; i < path.Count; i++)
            {
                var segment = path[i];
                var isLast = i == path.Count - 1;
                if (!cur.TryGetPropertyValue(segment, out var existing))
                {
                    var next = new JsonObject();
                    _tableStates[next] = isLast ? TableState.Explicit : TableState.Implicit;
                    cur[segment] = next;
                    cur = next;
                }
                else if (existing is JsonObject obj)
                {
                    var st = _tableStates.GetValueOrDefault(obj, TableState.Explicit);
                    if (isLast)
                    {
                        if (st != TableState.Implicit)
                            throw Fail($"cannot redefine table \"{string.Join('.', path)}\"");
                        _tableStates[obj] = TableState.Explicit;
                    }
                    else if (st == TableState.Inline)
                    {
                        throw Fail($"cannot extend inline table \"{segment}\"");
                    }
                    cur = obj;
                }
                else if (!isLast && existing is JsonArray arr && _arrayTables.Contains(arr) && arr.Count > 0 && arr[^1] is JsonObject lastObj)
                {
                    cur = lastObj;
                }
                else
                {
                    throw Fail($"key \"{segment}\" is already defined as a non-table value");
                }
            }
            return cur;
        }

        private JsonObject OpenArrayTable(JsonObject root, List<string> path)
        {
            var cur = root;
            for (var i = 0; i < path.Count - 1; i++)
            {
                var segment = path[i];
                if (!cur.TryGetPropertyValue(segment, out var existing))
                {
                    var next = new JsonObject();
                    _tableStates[next] = TableState.Implicit;
                    cur[segment] = next;
                    cur = next;
                }
                else if (existing is JsonObject obj)
                {
                    if (_tableStates.GetValueOrDefault(obj, TableState.Explicit) == TableState.Inline)
                        throw Fail($"cannot extend inline table \"{segment}\"");
                    cur = obj;
                }
                else if (existing is JsonArray arr && _arrayTables.Contains(arr) && arr.Count > 0 && arr[^1] is JsonObject lastObj)
                {
                    cur = lastObj;
                }
                else
                {
                    throw Fail($"key \"{segment}\" is already defined as a non-table value");
                }
            }

            var leaf = path[^1];
            if (!cur.TryGetPropertyValue(leaf, out var leafExisting))
            {
                var arr = new JsonArray();
                _arrayTables.Add(arr);
                cur[leaf] = arr;
                var item = new JsonObject();
                _tableStates[item] = TableState.Explicit;
                arr.Add((JsonNode?)item);
                return item;
            }
            if (leafExisting is JsonArray existingArr && _arrayTables.Contains(existingArr))
            {
                var item = new JsonObject();
                _tableStates[item] = TableState.Explicit;
                existingArr.Add((JsonNode?)item);
                return item;
            }
            throw Fail($"cannot append array-of-tables to existing key \"{leaf}\"");
        }

        private void ParseKeyValue(JsonObject table, bool isInline)
        {
            var keyPath = ParseKeyPath();
            SkipWs();
            if (Eof || Peek() != '=') throw Fail("expected '=' after key");
            Advance();
            SkipWs();
            var value = ParseValue();

            var cur = table;
            for (var i = 0; i < keyPath.Count - 1; i++)
            {
                var segment = keyPath[i];
                if (!cur.TryGetPropertyValue(segment, out var existing))
                {
                    var sub = new JsonObject();
                    _tableStates[sub] = isInline ? TableState.Inline : TableState.Dotted;
                    cur[segment] = sub;
                    cur = sub;
                }
                else if (existing is JsonObject obj)
                {
                    var st = _tableStates.GetValueOrDefault(obj, TableState.Explicit);
                    if (st == TableState.Explicit)
                        throw Fail($"cannot add dotted key to already defined table \"{segment}\"");
                    if (!isInline && st == TableState.Inline)
                        throw Fail($"cannot extend inline table \"{segment}\"");
                    cur = obj;
                }
                else
                {
                    throw Fail($"key \"{segment}\" is already defined as a non-table value");
                }
            }

            var last = keyPath[^1];
            if (cur.ContainsKey(last))
                throw Fail($"duplicate key \"{string.Join('.', keyPath)}\"");
            cur[last] = value;
        }

        private JsonNode ParseValue()
        {
            if (Eof) throw Fail("expected value");
            var c = Peek();
            if (c == '"')
            {
                var text = (Peek(1) == '"' && Peek(2) == '"') ? ParseMultilineBasicString() : ParseBasicString();
                return JsonValue.Create(text);
            }
            if (c == '\'')
            {
                var text = (Peek(1) == '\'' && Peek(2) == '\'') ? ParseMultilineLiteralString() : ParseLiteralString();
                return JsonValue.Create(text);
            }
            if (c == '[') return ParseArray();
            if (c == '{') return ParseInlineTable();
            return ParseScalar();
        }

        private string ParseBasicString()
        {
            Advance(); // opening "
            var sb = new StringBuilder();
            while (!Eof)
            {
                var c = Advance();
                if (c == '"') return sb.ToString();
                if (c is '\n' or '\r') throw Fail("unterminated basic string");
                if (c == '\\')
                {
                    sb.Append(ParseEscape());
                    continue;
                }
                if ((c < 0x20 && c != '\t') || c == 0x7F)
                    throw Fail("control character is not allowed in basic string");
                if (char.IsHighSurrogate(c))
                {
                    if (Eof || !char.IsLowSurrogate(Peek())) throw Fail("lone UTF-16 surrogate in string");
                    sb.Append(c);
                    sb.Append(Advance());
                }
                else if (char.IsLowSurrogate(c))
                {
                    throw Fail("lone UTF-16 surrogate in string");
                }
                else
                {
                    sb.Append(c);
                }
            }
            throw Fail("unterminated basic string");
        }

        private string ParseMultilineBasicString()
        {
            Advance(); Advance(); Advance(); // """
            if (Peek() == '\n') Advance();
            else if (Peek() == '\r' && Peek(1) == '\n') { Advance(); Advance(); }

            var sb = new StringBuilder();
            while (!Eof)
            {
                var c = Peek();
                if (c == '"')
                {
                    var quotes = 0;
                    while (!Eof && Peek() == '"')
                    {
                        Advance();
                        quotes++;
                    }
                    if (quotes < 3)
                    {
                        sb.Append('"', quotes);
                        continue;
                    }
                    if (quotes > 5) throw Fail("too many consecutive quotes in multi-line basic string");
                    sb.Append('"', quotes - 3);
                    return sb.ToString();
                }
                if (c == '\\')
                {
                    Advance();
                    // Line-ending backslash trims whitespace and newlines.
                    var look = _pos;
                    while (look < _src.Length && _src[look] is ' ' or '\t') look++;
                    if (look < _src.Length && (_src[look] == '\n' || (_src[look] == '\r' && look + 1 < _src.Length && _src[look + 1] == '\n')))
                    {
                        while (!Eof)
                        {
                            var w = Peek();
                            if (w is ' ' or '\t' or '\n') Advance();
                            else if (w == '\r' && Peek(1) == '\n') { Advance(); Advance(); }
                            else break;
                        }
                        continue;
                    }
                    sb.Append(ParseEscape());
                    continue;
                }
                if (c == '\r')
                {
                    if (Peek(1) != '\n') throw Fail("bare CR is not allowed in multi-line string");
                    Advance();
                    Advance();
                    sb.Append('\n');
                    continue;
                }
                if ((c < 0x20 && c is not ('\t' or '\n')) || c == 0x7F)
                    throw Fail("control character is not allowed in multi-line basic string");
                Advance();
                sb.Append(c);
            }
            throw Fail("unterminated multi-line basic string");
        }

        private string ParseEscape()
        {
            if (Eof) throw Fail("unterminated escape sequence");
            var e = Advance();
            return e switch
            {
                'b' => "\b",
                't' => "\t",
                'n' => "\n",
                'f' => "\f",
                'r' => "\r",
                'e' => "\u001B",
                '"' => "\"",
                '\\' => "\\",
                'x' => ParseHexScalar(2),
                'u' => ParseHexScalar(4),
                'U' => ParseHexScalar(8),
                _ => throw Fail($"invalid escape sequence '\\{e}'"),
            };
        }

        private string ParseHexScalar(int digits)
        {
            var startLine = _line;
            var startCol = _col;
            if (_pos + digits > _src.Length) throw FailAt(startLine, startCol, "incomplete unicode escape");
            uint val = 0;
            for (var i = 0; i < digits; i++)
            {
                var ch = Advance();
                var d = ch switch
                {
                    >= '0' and <= '9' => ch - '0',
                    >= 'a' and <= 'f' => ch - 'a' + 10,
                    >= 'A' and <= 'F' => ch - 'A' + 10,
                    _ => -1,
                };
                if (d < 0) throw FailAt(startLine, startCol, $"invalid hex digit '{ch}' in unicode escape");
                val = (val << 4) | (uint)d;
            }
            if (val > 0x10FFFFu || (val >= 0xD800u && val <= 0xDFFFu))
                throw FailAt(startLine, startCol, $"unicode escape U+{val:X4} is not a valid scalar value");
            return char.ConvertFromUtf32((int)val);
        }

        private string ParseLiteralString()
        {
            Advance(); // opening '
            var start = _pos;
            while (!Eof)
            {
                var c = Peek();
                if (c == '\'')
                {
                    var text = _src[start.._pos];
                    Advance();
                    return text;
                }
                if (c is '\n' or '\r') throw Fail("unterminated literal string");
                if ((c < 0x20 && c != '\t') || c == 0x7F)
                    throw Fail("control character is not allowed in literal string");
                Advance();
            }
            throw Fail("unterminated literal string");
        }

        private string ParseMultilineLiteralString()
        {
            Advance(); Advance(); Advance(); // '''
            if (Peek() == '\n') Advance();
            else if (Peek() == '\r' && Peek(1) == '\n') { Advance(); Advance(); }

            var sb = new StringBuilder();
            while (!Eof)
            {
                var c = Peek();
                if (c == '\'')
                {
                    var quotes = 0;
                    while (!Eof && Peek() == '\'')
                    {
                        Advance();
                        quotes++;
                    }
                    if (quotes < 3)
                    {
                        sb.Append('\'', quotes);
                        continue;
                    }
                    if (quotes > 5) throw Fail("too many consecutive quotes in multi-line literal string");
                    sb.Append('\'', quotes - 3);
                    return sb.ToString();
                }
                if (c == '\r')
                {
                    if (Peek(1) != '\n') throw Fail("bare CR is not allowed in multi-line literal string");
                    Advance();
                    Advance();
                    sb.Append('\n');
                    continue;
                }
                if ((c < 0x20 && c is not ('\t' or '\n')) || c == 0x7F)
                    throw Fail("control character is not allowed in multi-line literal string");
                Advance();
                sb.Append(c);
            }
            throw Fail("unterminated multi-line literal string");
        }

        private JsonArray ParseArray()
        {
            if (++_depth > TomlCodec.MaxDepth)
                throw Fail($"maximum nesting depth ({TomlCodec.MaxDepth}) exceeded");
            try
            {
                Advance(); // [
                var arr = new JsonArray();
                while (true)
                {
                    SkipWsAndNewlines();
                    if (Eof) throw Fail("expected comma or end of structure");
                    if (Peek() == ']')
                    {
                        Advance();
                        return arr;
                    }
                    arr.Add(ParseValue());
                    SkipWsAndNewlines();
                    if (Eof) throw Fail("expected comma or end of structure");
                    if (Peek() == ',')
                    {
                        Advance();
                        continue;
                    }
                    if (Peek() == ']')
                    {
                        Advance();
                        return arr;
                    }
                    throw Fail("expected comma or end of structure");
                }
            }
            finally
            {
                _depth--;
            }
        }

        private JsonObject ParseInlineTable()
        {
            if (++_depth > TomlCodec.MaxDepth)
                throw Fail($"maximum nesting depth ({TomlCodec.MaxDepth}) exceeded");
            try
            {
                Advance(); // {
                var obj = new JsonObject();
                _tableStates[obj] = TableState.Inline;
                while (true)
                {
                    SkipWsAndNewlines();
                    if (Eof) throw Fail("expected '}' to close inline table");
                    if (Peek() == '}')
                    {
                        Advance();
                        return obj;
                    }
                    ParseKeyValue(obj, isInline: true);
                    SkipWsAndNewlines();
                    if (Eof) throw Fail("expected comma or end of structure");
                    if (Peek() == ',')
                    {
                        Advance();
                        continue;
                    }
                    if (Peek() == '}')
                    {
                        Advance();
                        return obj;
                    }
                    throw Fail("expected comma or end of structure");
                }
            }
            finally
            {
                _depth--;
            }
        }

        private JsonNode ParseScalar()
        {
            var startLine = _line;
            var startCol = _col;
            var start = _pos;
            while (!Eof)
            {
                var c = Peek();
                if (c is ',' or ']' or '}' or '#' or '\n' or '\r') break;
                if (c is ' ' or '\t')
                {
                    // Allow a single space separating RFC 3339 date and time (e.g. 1979-05-27 07:32:00Z).
                    if (_pos - start == 10 &&
                        _src[start + 4] == '-' &&
                        _src[start + 7] == '-' &&
                        char.IsAsciiDigit(Peek(1)))
                    {
                        Advance();
                        continue;
                    }
                    break;
                }
                Advance();
            }

            var raw = _src[start.._pos];
            if (raw.Length == 0) throw FailAt(startLine, startCol, "expected value");

            return raw switch
            {
                "true" => JsonValue.Create(true),
                "false" => JsonValue.Create(false),
                "inf" or "+inf" => JsonValue.Create(double.PositiveInfinity),
                "-inf" => JsonValue.Create(double.NegativeInfinity),
                "nan" or "+nan" or "-nan" => JsonValue.Create(double.NaN),
                _ => ParseNumberOrDate(raw, startLine, startCol),
            };
        }

        private JsonNode ParseNumberOrDate(string raw, int line, int col)
        {
            if (raw.Length >= 8 && (raw.Contains(':') || (raw.Length >= 10 && raw[4] == '-' && raw[7] == '-')))
            {
                if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _) ||
                    DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                    TimeOnly.TryParse(raw, CultureInfo.InvariantCulture, out _))
                {
                    return JsonValue.Create(raw);
                }
            }

            if (raw.StartsWith("0x", StringComparison.Ordinal))
                return JsonValue.Create(ParseRadix(raw[2..], 16, line, col));
            if (raw.StartsWith("0o", StringComparison.Ordinal))
                return JsonValue.Create(ParseRadix(raw[2..], 8, line, col));
            if (raw.StartsWith("0b", StringComparison.Ordinal))
                return JsonValue.Create(ParseRadix(raw[2..], 2, line, col));

            if (raw.IndexOfAny(['.', 'e', 'E']) >= 0)
            {
                return JsonValue.Create(ParseFloat(raw, line, col));
            }
            return JsonValue.Create(ParseDecimalInt(raw, line, col));
        }

        private long ParseRadix(string digits, int radix, int line, int col)
        {
            if (digits.Length == 0 || digits[0] == '_' || digits[^1] == '_')
                throw FailAt(line, col, $"invalid base-{radix} integer");
            ulong acc = 0;
            var prevUnderscore = false;
            foreach (var ch in digits)
            {
                if (ch == '_')
                {
                    if (prevUnderscore) throw FailAt(line, col, "consecutive underscores in integer");
                    prevUnderscore = true;
                    continue;
                }
                prevUnderscore = false;
                var d = ch switch
                {
                    >= '0' and <= '9' => ch - '0',
                    >= 'a' and <= 'f' => ch - 'a' + 10,
                    >= 'A' and <= 'F' => ch - 'A' + 10,
                    _ => -1,
                };
                if (d < 0 || d >= radix)
                    throw FailAt(line, col, $"invalid digit '{ch}' in base-{radix} integer");
                if (acc > ((ulong)long.MaxValue - (ulong)d) / (ulong)radix)
                    throw FailAt(line, col, $"base-{radix} integer overflows 64-bit signed integer");
                acc = acc * (ulong)radix + (ulong)d;
            }
            return (long)acc;
        }

        private long ParseDecimalInt(string raw, int line, int col)
        {
            var i = 0;
            var neg = false;
            if (raw[0] is '+' or '-')
            {
                neg = raw[0] == '-';
                i = 1;
            }
            if (i >= raw.Length) throw FailAt(line, col, "invalid integer");
            var body = raw[i..];
            if (body[0] == '_' || body[^1] == '_')
                throw FailAt(line, col, "underscore cannot start or end an integer");
            if (body.Length > 1 && body[0] == '0')
                throw FailAt(line, col, "leading zeros are not allowed in TOML integers");

            var clean = StripUnderscores(body, line, col);
            var signed = neg ? "-" + clean : clean;
            if (!long.TryParse(signed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                throw FailAt(line, col, $"invalid 64-bit integer \"{raw}\"");
            return value;
        }

        private double ParseFloat(string raw, int line, int col)
        {
            var i = 0;
            if (raw[0] is '+' or '-') i = 1;
            if (i >= raw.Length) throw FailAt(line, col, "invalid float");

            var dot = raw.IndexOf('.', i);
            var exp = raw.IndexOfAny(['e', 'E'], i);
            if (dot >= 0 && exp >= 0 && dot > exp)
                throw FailAt(line, col, "decimal point cannot appear inside exponent");

            var intEnd = dot >= 0 ? dot : exp;
            var intPart = raw[i..intEnd];
            if (intPart.Length == 0 || intPart[0] == '_' || intPart[^1] == '_')
                throw FailAt(line, col, $"invalid integer part in float \"{raw}\"");
            if (intPart.Length > 1 && intPart[0] == '0')
                throw FailAt(line, col, "leading zeros are not allowed in TOML floats");
            var cleanInt = StripUnderscores(intPart, line, col);

            var sb = new StringBuilder(raw.Length);
            if (raw[0] == '-') sb.Append('-');
            sb.Append(cleanInt);

            if (dot >= 0)
            {
                var fracEnd = exp >= 0 ? exp : raw.Length;
                var fracPart = raw[(dot + 1)..fracEnd];
                if (fracPart.Length == 0 || fracPart[0] == '_' || fracPart[^1] == '_')
                    throw FailAt(line, col, $"invalid fractional part in float \"{raw}\"");
                sb.Append('.');
                sb.Append(StripUnderscores(fracPart, line, col));
            }

            if (exp >= 0)
            {
                var expStart = exp + 1;
                sb.Append('e');
                if (expStart < raw.Length && raw[expStart] is '+' or '-')
                {
                    sb.Append(raw[expStart++]);
                }
                var expPart = raw[expStart..];
                if (expPart.Length == 0 || expPart[0] == '_' || expPart[^1] == '_')
                    throw FailAt(line, col, $"invalid exponent in float \"{raw}\"");
                sb.Append(StripUnderscores(expPart, line, col));
            }

            if (!double.TryParse(sb.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
                throw FailAt(line, col, $"invalid float \"{raw}\"");
            return result;
        }

        private string StripUnderscores(string part, int line, int col)
        {
            var sb = new StringBuilder(part.Length);
            var prevUnderscore = false;
            foreach (var ch in part)
            {
                if (ch == '_')
                {
                    if (prevUnderscore) throw FailAt(line, col, "consecutive underscores in number");
                    prevUnderscore = true;
                    continue;
                }
                if (!char.IsAsciiDigit(ch))
                    throw FailAt(line, col, $"invalid digit '{ch}' in number");
                prevUnderscore = false;
                sb.Append(ch);
            }
            return sb.ToString();
        }
    }
}

/// <summary>Canonical TOML 1.0 emitter guided by an optional JSON Schema.</summary>
public static partial class TomlEmitter
{
    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex BareKeyRegex();

    [GeneratedRegex(@"^-?\d+$")]
    private static partial Regex WholeNumberRegex();

    public static string Emit(JsonObject doc, JsonObject? schema = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var lines = new List<string>();
        EmitTable(lines, doc, schema, string.Empty, string.Empty, header: null, depth: 0);
        return string.Join('\n', lines) + "\n";
    }

    private static JsonObject? OwnObject(JsonNode? node, string key) =>
        node is JsonObject obj && obj.TryGetPropertyValue(key, out var val) ? val as JsonObject : null;

    private static List<string> SchemaTypes(JsonObject? schema)
    {
        var result = new List<string>(2);
        if (schema is null || !schema.TryGetPropertyValue("type", out var t) || t is null) return result;
        if (t is JsonValue sv && sv.TryGetValue<string>(out var single))
        {
            result.Add(single);
        }
        else if (t is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue iv && iv.TryGetValue<string>(out var s)) result.Add(s);
            }
        }
        return result;
    }

    private static string JsonTypeOf(JsonNode? node) => node switch
    {
        null => "null",
        JsonArray => "array",
        JsonObject => "object",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => "number",
            JsonValueKind.Null => "null",
            _ => "string",
        },
        _ => "null",
    };

    private static bool IsWholeNumber(JsonValue val)
    {
        if (val.TryGetValue<long>(out _) || val.TryGetValue<int>(out _) || val.TryGetValue<uint>(out _) || val.TryGetValue<ulong>(out _))
            return true;
        if (val.TryGetValue<double>(out var d))
            return double.IsFinite(d) && Math.Truncate(d) == d;
        if (val.TryGetValue<float>(out var f))
            return float.IsFinite(f) && MathF.Truncate(f) == f;
        if (val.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
            return el.TryGetInt64(out _) || (el.TryGetDouble(out var ed) && double.IsFinite(ed) && Math.Truncate(ed) == ed);
        return false;
    }

    private static JsonObject? PickBranch(JsonObject? schema, JsonNode? value)
    {
        if (schema is null) return null;
        var branches = (schema["anyOf"] ?? schema["oneOf"]) as JsonArray;
        if (branches is null) return schema;
        var t = JsonTypeOf(value);
        foreach (var item in branches)
        {
            if (item is not JsonObject b) continue;
            var bt = SchemaTypes(b);
            if (bt.Contains(t, StringComparer.Ordinal) ||
                (t == "number" && value is JsonValue jv && IsWholeNumber(jv) && bt.Contains("integer", StringComparer.Ordinal)))
            {
                return b;
            }
        }
        return null;
    }

    private static JsonObject? ChildSchema(JsonObject? schema, string key) =>
        OwnObject(schema?["properties"], key) ?? (schema?["additionalProperties"] as JsonObject);

    private static JsonObject? ItemsSchema(JsonObject? schema) => schema?["items"] as JsonObject;

    private static List<string> KeysOf(JsonObject table, JsonObject? schema)
    {
        var declared = new List<string>();
        if (schema?["properties"] is JsonObject props)
        {
            foreach (var (k, _) in props) declared.Add(k);
        }
        var result = new List<string>(table.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in declared)
        {
            if (table.TryGetPropertyValue(k, out var v) && v is not null && seen.Add(k))
                result.Add(k);
        }
        foreach (var (k, v) in table)
        {
            if (v is not null && seen.Add(k))
                result.Add(k);
        }
        return result;
    }

    private static string At(string path, string key) =>
        string.IsNullOrEmpty(path) ? key : $"{path}.{key}";

    private static bool IsOperator(JsonNode? node)
    {
        if (node is not JsonObject obj || obj.Count == 0) return false;
        foreach (var (k, _) in obj)
        {
            if (!k.StartsWith('$')) return false;
        }
        return true;
    }

    private static string FormatString(string s, string path)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                    throw new TomlValueError(path, "a lone surrogate has no TOML form");
                sb.Append(c);
                sb.Append(s[++i]);
                continue;
            }
            if (char.IsLowSurrogate(c))
                throw new TomlValueError(path, "a lone surrogate has no TOML form");
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (c < 0x20 || c == 0x7F)
                        sb.Append($"\\u{(int)c:X4}");
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static string FormatKey(string key, string path) =>
        BareKeyRegex().IsMatch(key) ? key : FormatString(key, path);

    private static string FormatNumber(JsonValue val, JsonObject? schema)
    {
        var types = SchemaTypes(schema);
        var wantsFloat = types.Contains("number", StringComparer.Ordinal);
        var wantsInt = types.Contains("integer", StringComparer.Ordinal) && !wantsFloat;

        if (val.TryGetValue<long>(out var l))
            return wantsFloat ? $"{l.ToString(CultureInfo.InvariantCulture)}.0" : l.ToString(CultureInfo.InvariantCulture);
        if (val.TryGetValue<int>(out var i))
            return wantsFloat ? $"{i.ToString(CultureInfo.InvariantCulture)}.0" : i.ToString(CultureInfo.InvariantCulture);
        if (val.TryGetValue<uint>(out var u))
            return wantsFloat ? $"{u.ToString(CultureInfo.InvariantCulture)}.0" : u.ToString(CultureInfo.InvariantCulture);
        if (val.TryGetValue<ulong>(out var ul))
            return wantsFloat || ul > (ulong)long.MaxValue
                ? $"{ul.ToString(CultureInfo.InvariantCulture)}.0"
                : ul.ToString(CultureInfo.InvariantCulture);

        double d;
        var wasExplicitInt = false;
        if (val.TryGetValue<double>(out var dv))
        {
            d = dv;
        }
        else if (val.TryGetValue<float>(out var fv))
        {
            d = fv;
        }
        else if (val.TryGetValue<decimal>(out var dec))
        {
            d = (double)dec;
        }
        else if (val.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
        {
            var raw = el.GetRawText();
            if (!raw.Contains('.') && !raw.Contains('e') && !raw.Contains('E') && el.TryGetInt64(out var elLong))
            {
                wasExplicitInt = true;
                return wantsFloat
                    ? $"{elLong.ToString(CultureInfo.InvariantCulture)}.0"
                    : elLong.ToString(CultureInfo.InvariantCulture);
            }
            d = el.GetDouble();
        }
        else
        {
            d = 0.0;
        }

        if (double.IsNaN(d)) return "nan";
        if (double.IsPositiveInfinity(d)) return "inf";
        if (double.IsNegativeInfinity(d)) return "-inf";
        if (d == 0.0 && double.IsNegative(d)) return "-0.0";

        var isSafeInt = Math.Truncate(d) == d && Math.Abs(d) <= 9007199254740991.0;
        if ((wantsInt || (wasExplicitInt && !wantsFloat)) && isSafeInt)
            return ((long)d).ToString(CultureInfo.InvariantCulture);

        var text = d.ToString(CultureInfo.InvariantCulture);
        text = text.Replace("E+", "e+", StringComparison.Ordinal).Replace("E-", "e-", StringComparison.Ordinal);

        if (!wantsFloat && isSafeInt && Math.Abs(d) <= 9007199254740991.0 && !val.TryGetValue<double>(out _) && !val.TryGetValue<float>(out _))
            return ((long)d).ToString(CultureInfo.InvariantCulture);

        return WholeNumberRegex().IsMatch(text) ? $"{text}.0" : text;
    }

    private static string FormatInline(JsonNode? value, JsonObject? schema, string path, bool nested, int depth)
    {
        var s = PickBranch(schema, value);
        if (value is null) throw new TomlValueError(path, "null has no TOML form here");
        if (value is JsonValue jv)
        {
            if (jv.TryGetValue<string>(out var str)) return FormatString(str, path);
            if (jv.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (jv.TryGetValue<JsonElement>(out var el))
            {
                if (el.ValueKind == JsonValueKind.String) return FormatString(el.GetString()!, path);
                if (el.ValueKind == JsonValueKind.True) return "true";
                if (el.ValueKind == JsonValueKind.False) return "false";
                if (el.ValueKind == JsonValueKind.Null) throw new TomlValueError(path, "null has no TOML form here");
            }
            return FormatNumber(jv, s);
        }
        var nextDepth = depth + 1;
        if (nextDepth > TomlCodec.MaxDepth)
            throw new FormatException($"TOML maximum nesting depth ({TomlCodec.MaxDepth}) exceeded at \"{path}\".");
        if (value is JsonArray arr)
        {
            var itemsSchema = ItemsSchema(s);
            var formatted = new string[arr.Count];
            var hasNonOpTable = false;
            for (var i = 0; i < arr.Count; i++)
            {
                var item = arr[i];
                var itemSchema = PickBranch(itemsSchema, item);
                var p = $"{path}[{i}]";
                if (item is not null)
                {
                    if (item is JsonObject && !IsOperator(item)) hasNonOpTable = true;
                    formatted[i] = FormatInline(item, itemSchema, p, nested: true, nextDepth);
                }
                else
                {
                    var types = SchemaTypes(itemSchema);
                    if (types.Contains("string", StringComparer.Ordinal) && types.Contains("null", StringComparer.Ordinal))
                        formatted[i] = "\"\"";
                    else
                        throw new TomlValueError(p, "null has no TOML form in this array");
                }
            }
            if (!nested && hasNonOpTable)
            {
                var sb = new StringBuilder("[\n");
                foreach (var item in formatted)
                {
                    sb.Append("  ").Append(item).Append(",\n");
                }
                sb.Append(']');
                return sb.ToString();
            }
            return $"[{string.Join(", ", formatted)}]";
        }
        var tbl = (JsonObject)value;
        var ks = KeysOf(tbl, s);
        if (ks.Count == 0) return "{}";
        var members = new string[ks.Count];
        for (var i = 0; i < ks.Count; i++)
        {
            var k = ks[i];
            var p = At(path, k);
            members[i] = $"{FormatKey(k, p)} = {FormatInline(tbl[k], ChildSchema(s, k), p, nested: true, nextDepth)}";
        }
        return $"{{ {string.Join(", ", members)} }}";
    }

    private static bool IsArrayOfTables(JsonNode? value, JsonObject? childSchema)
    {
        if (value is not JsonArray arr || arr.Count == 0) return false;
        foreach (var item in arr)
        {
            if (item is not JsonObject) return false;
        }
        var items = ItemsSchema(PickBranch(childSchema, arr));
        return items?["type"] is JsonValue tv && tv.TryGetValue<string>(out var ts) && ts == "object";
    }

    private static void EmitTable(
        List<string> lines,
        JsonObject table,
        JsonObject? schema,
        string path,
        string name,
        string? header,
        int depth)
    {
        if (depth > TomlCodec.MaxDepth)
            throw new FormatException($"TOML maximum nesting depth ({TomlCodec.MaxDepth}) exceeded at \"{path}\".");

        var ks = KeysOf(table, schema);
        var plain = new List<string>();
        var plainSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in ks)
        {
            var v = table[k];
            if (v is JsonObject && !IsOperator(v)) continue;
            if (IsArrayOfTables(v, ChildSchema(schema, k))) continue;
            plain.Add(k);
            plainSet.Add(k);
        }

        if (header is not null && (header.StartsWith("[[", StringComparison.Ordinal) || plain.Count > 0 || ks.Count == 0))
        {
            if (lines.Count > 0) lines.Add(string.Empty);
            lines.Add(header);
        }

        foreach (var k in plain)
        {
            var p = At(path, k);
            lines.Add($"{FormatKey(k, p)} = {FormatInline(table[k], ChildSchema(schema, k), p, nested: false, depth)}");
        }

        foreach (var k in ks)
        {
            if (plainSet.Contains(k)) continue;
            var p = At(path, k);
            var n = string.IsNullOrEmpty(name) ? FormatKey(k, p) : $"{name}.{FormatKey(k, p)}";
            var v = table[k];
            var cs = PickBranch(ChildSchema(schema, k), v);
            if (v is JsonArray arr)
            {
                var itemSchema = ItemsSchema(cs);
                for (var i = 0; i < arr.Count; i++)
                {
                    EmitTable(lines, (JsonObject)arr[i]!, itemSchema, $"{p}[{i}]", n, $"[[{n}]]", depth + 1);
                }
            }
            else if (v is JsonObject sub)
            {
                EmitTable(lines, sub, cs, p, n, $"[{n}]", depth + 1);
            }
        }
    }
}
