using System.Collections.Concurrent;
using System.Globalization;

namespace Icicle.Editor.Commands;

/// <summary>
/// Compiled When Clause evaluated against a snapshot of Editor context keys.
/// Supports <c>||</c>, <c>&amp;&amp;</c>, <c>!</c>, parentheses, <c>==</c>/<c>!=</c> with
/// single-quoted strings, <c>&gt;</c>/<c>&gt;=</c>/<c>&lt;</c>/<c>&lt;=</c> with non-negative
/// numbers, and bare boolean identifiers.
/// </summary>
public sealed class WhenClause
{
    private enum TokenKind
    {
        Op,
        Ident,
        String,
        Number,
    }

    private readonly record struct Token(TokenKind Kind, string Text);

    private static readonly ConcurrentDictionary<string, WhenClause> Cache = new(StringComparer.Ordinal);

    private readonly Func<IReadOnlyDictionary<string, ContextValue>, bool> _predicate;

    public string Source { get; }

    private WhenClause(string source, Func<IReadOnlyDictionary<string, ContextValue>, bool> predicate)
    {
        Source = source;
        _predicate = predicate;
    }

    public bool Evaluate(IReadOnlyDictionary<string, ContextValue> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return _predicate(keys);
    }

    public bool Evaluate(EditorContextSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return _predicate(snapshot.ToDictionary());
    }

    /// <summary>Returns whether <paramref name="when"/> holds for <paramref name="keys"/> (null always holds); cached per clause.</summary>
    public static bool Holds(string? when, IReadOnlyDictionary<string, ContextValue> keys)
    {
        if (when is null) return true;
        var compiled = Cache.GetOrAdd(when, static s => Parse(s));
        return compiled.Evaluate(keys);
    }

    /// <summary>Parses <paramref name="source"/>; throws <see cref="FormatException"/> on invalid syntax.</summary>
    public static WhenClause Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var tokens = Tokenize(source);
        var pos = 0;

        FormatException Fail(string why) =>
            new($"When Clause \"{source}\" does not parse: {why}.");

        bool HasNext() => pos < tokens.Count;
        Token Peek() => tokens[pos];

        bool TakeOp(string op)
        {
            if (pos < tokens.Count && tokens[pos].Kind == TokenKind.Op && tokens[pos].Text == op)
            {
                pos++;
                return true;
            }
            return false;
        }

        Func<IReadOnlyDictionary<string, ContextValue>, bool> ParsePrimary()
        {
            if (TakeOp("("))
            {
                var inner = ParseOrImpl();
                if (!TakeOp(")")) throw Fail("a parenthesis is not closed");
                return inner;
            }

            if (!HasNext() || Peek().Kind != TokenKind.Ident)
                throw Fail("expected a Context Key");

            var key = tokens[pos++].Text;
            if (!HasNext() || Peek().Kind != TokenKind.Op ||
                Peek().Text is not ("==" or "!=" or ">" or ">=" or "<" or "<="))
            {
                return keys => keys.TryGetValue(key, out var val) && val.IsTruthy();
            }

            var op = tokens[pos++].Text;
            var hasLiteral = HasNext();
            var literal = hasLiteral ? tokens[pos++] : default;

            if (op is "==" or "!=")
            {
                if (!hasLiteral || literal.Kind != TokenKind.String)
                    throw Fail($"{op} compares with a quoted string");
                var expected = literal.Text;
                var wantEqual = op == "==";
                return keys =>
                {
                    var isEqual = keys.TryGetValue(key, out var val) &&
                        val.TryGetString(out var actual) &&
                        string.Equals(actual, expected, StringComparison.Ordinal);
                    return isEqual == wantEqual;
                };
            }

            if (!hasLiteral || literal.Kind != TokenKind.Number)
                throw Fail($"{op} compares with a number");

            var threshold = double.Parse(literal.Text, NumberStyles.Float, CultureInfo.InvariantCulture);
            return op switch
            {
                ">" => keys => keys.TryGetValue(key, out var v) && v.TryGetNumber(out var n) && n > threshold,
                ">=" => keys => keys.TryGetValue(key, out var v) && v.TryGetNumber(out var n) && n >= threshold,
                "<" => keys => keys.TryGetValue(key, out var v) && v.TryGetNumber(out var n) && n < threshold,
                "<=" => keys => keys.TryGetValue(key, out var v) && v.TryGetNumber(out var n) && n <= threshold,
                _ => throw Fail($"unexpected operator \"{op}\""),
            };
        }

        Func<IReadOnlyDictionary<string, ContextValue>, bool> ParseUnary()
        {
            if (!TakeOp("!")) return ParsePrimary();
            var inner = ParseUnary();
            return keys => !inner(keys);
        }

        Func<IReadOnlyDictionary<string, ContextValue>, bool> ParseAnd()
        {
            var left = ParseUnary();
            while (TakeOp("&&"))
            {
                var a = left;
                var b = ParseUnary();
                left = keys => a(keys) && b(keys);
            }
            return left;
        }

        Func<IReadOnlyDictionary<string, ContextValue>, bool> ParseOrImpl()
        {
            var left = ParseAnd();
            while (TakeOp("||"))
            {
                var a = left;
                var b = ParseAnd();
                left = keys => a(keys) || b(keys);
            }
            return left;
        }

        var root = ParseOrImpl();
        if (HasNext())
            throw Fail($"unexpected \"{Peek().Text}\"");
        return new WhenClause(source, root);
    }

    private static List<Token> Tokenize(string source)
    {
        var tokens = new List<Token>();
        var i = 0;
        var len = source.Length;

        while (i < len)
        {
            while (i < len && char.IsWhiteSpace(source[i])) i++;
            if (i >= len) break;

            var c = source[i];
            var next = i + 1 < len ? source[i + 1] : '\0';

            if ((c == '|' && next == '|') ||
                (c == '&' && next == '&') ||
                (c == '=' && next == '=') ||
                (c == '!' && next == '=') ||
                (c == '>' && next == '=') ||
                (c == '<' && next == '='))
            {
                tokens.Add(new Token(TokenKind.Op, source.Substring(i, 2)));
                i += 2;
                continue;
            }

            if (c is '!' or '(' or ')' or '<' or '>')
            {
                tokens.Add(new Token(TokenKind.Op, source.Substring(i, 1)));
                i++;
                continue;
            }

            if (char.IsAsciiLetter(c) || c == '_')
            {
                var start = i++;
                while (i < len && (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '_')) i++;
                tokens.Add(new Token(TokenKind.Ident, source[start..i]));
                continue;
            }

            if (c == '\'')
            {
                var start = ++i;
                while (i < len && source[i] != '\'') i++;
                if (i >= len)
                    throw new FormatException($"When Clause \"{source}\" has an unexpected character at {start - 1}.");
                tokens.Add(new Token(TokenKind.String, source[start..i]));
                i++;
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                var start = i++;
                while (i < len && char.IsAsciiDigit(source[i])) i++;
                if (i + 1 < len && source[i] == '.' && char.IsAsciiDigit(source[i + 1]))
                {
                    i++;
                    while (i < len && char.IsAsciiDigit(source[i])) i++;
                }
                tokens.Add(new Token(TokenKind.Number, source[start..i]));
                continue;
            }

            throw new FormatException($"When Clause \"{source}\" has an unexpected character at {i}.");
        }

        return tokens;
    }
}
