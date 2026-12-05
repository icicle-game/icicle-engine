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

    private enum ContextField : byte
    {
        Unknown,
        FocusedPanel,
        TextInputFocus,
        ListFocus,
        PopupOpen,
        ModalOpen,
        Gesture,
        ProjectOpen,
        SceneOpen,
        SceneDirty,
        PlayState,
        InputToGame,
        SelectionCount,
        Flying,
        ViewportTool,
        CanUndo,
        CanRedo,
    }

    private enum NumberCmpOp : byte
    {
        Gt,
        Ge,
        Lt,
        Le,
    }

    private abstract class Expr
    {
        public abstract bool Eval(in EditorContextSnapshot snap);
        public abstract bool Eval(IReadOnlyDictionary<string, ContextValue> keys);
    }

    private sealed class AndExpr(Expr left, Expr right) : Expr
    {
        public override bool Eval(in EditorContextSnapshot snap) => left.Eval(in snap) && right.Eval(in snap);
        public override bool Eval(IReadOnlyDictionary<string, ContextValue> keys) => left.Eval(keys) && right.Eval(keys);
    }

    private sealed class OrExpr(Expr left, Expr right) : Expr
    {
        public override bool Eval(in EditorContextSnapshot snap) => left.Eval(in snap) || right.Eval(in snap);
        public override bool Eval(IReadOnlyDictionary<string, ContextValue> keys) => left.Eval(keys) || right.Eval(keys);
    }

    private sealed class NotExpr(Expr inner) : Expr
    {
        public override bool Eval(in EditorContextSnapshot snap) => !inner.Eval(in snap);
        public override bool Eval(IReadOnlyDictionary<string, ContextValue> keys) => !inner.Eval(keys);
    }

    private sealed class TruthyExpr(string key, ContextField field) : Expr
    {
        public override bool Eval(in EditorContextSnapshot snap) => field switch
        {
            ContextField.FocusedPanel => !string.IsNullOrEmpty(snap.FocusedPanel),
            ContextField.TextInputFocus => snap.TextInputFocus,
            ContextField.ListFocus => snap.ListFocus,
            ContextField.PopupOpen => snap.PopupOpen,
            ContextField.ModalOpen => snap.ModalOpen,
            ContextField.Gesture => snap.Gesture,
            ContextField.ProjectOpen => snap.ProjectOpen,
            ContextField.SceneOpen => snap.SceneOpen,
            ContextField.SceneDirty => snap.SceneDirty,
            ContextField.PlayState => !string.IsNullOrEmpty(snap.PlayState),
            ContextField.InputToGame => snap.InputToGame,
            ContextField.SelectionCount => snap.SelectionCount != 0,
            ContextField.Flying => snap.Flying,
            ContextField.ViewportTool => !string.IsNullOrEmpty(snap.ViewportTool),
            ContextField.CanUndo => snap.CanUndo,
            ContextField.CanRedo => snap.CanRedo,
            _ => false,
        };

        public override bool Eval(IReadOnlyDictionary<string, ContextValue> keys) =>
            keys.TryGetValue(key, out var val) && val.IsTruthy();
    }

    private sealed class StringEqExpr(string key, ContextField field, string expected, bool wantEqual) : Expr
    {
        public override bool Eval(in EditorContextSnapshot snap)
        {
            var isEqual = field switch
            {
                ContextField.FocusedPanel => string.Equals(snap.FocusedPanel ?? string.Empty, expected, StringComparison.Ordinal),
                ContextField.PlayState => string.Equals(snap.PlayState ?? string.Empty, expected, StringComparison.Ordinal),
                ContextField.ViewportTool => string.Equals(snap.ViewportTool ?? string.Empty, expected, StringComparison.Ordinal),
                _ => false,
            };
            return isEqual == wantEqual;
        }

        public override bool Eval(IReadOnlyDictionary<string, ContextValue> keys)
        {
            var isEqual = keys.TryGetValue(key, out var val) &&
                val.TryGetString(out var actual) &&
                string.Equals(actual, expected, StringComparison.Ordinal);
            return isEqual == wantEqual;
        }
    }

    private sealed class NumberCmpExpr(string key, ContextField field, NumberCmpOp op, double threshold) : Expr
    {
        public override bool Eval(in EditorContextSnapshot snap) =>
            field == ContextField.SelectionCount && Compare(snap.SelectionCount, op, threshold);

        public override bool Eval(IReadOnlyDictionary<string, ContextValue> keys) =>
            keys.TryGetValue(key, out var val) && val.TryGetNumber(out var n) && Compare(n, op, threshold);

        private static bool Compare(double n, NumberCmpOp op, double threshold) => op switch
        {
            NumberCmpOp.Gt => n > threshold,
            NumberCmpOp.Ge => n >= threshold,
            NumberCmpOp.Lt => n < threshold,
            NumberCmpOp.Le => n <= threshold,
            _ => false,
        };
    }

    private static readonly ConcurrentDictionary<string, WhenClause> Cache = new(StringComparer.Ordinal);

    private readonly Expr _root;

    public string Source { get; }

    private WhenClause(string source, Expr root)
    {
        Source = source;
        _root = root;
    }

    public bool Evaluate(IReadOnlyDictionary<string, ContextValue> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return _root.Eval(keys);
    }

    public bool Evaluate(in EditorContextSnapshot snapshot) => _root.Eval(in snapshot);

    /// <summary>Returns whether <paramref name="when"/> holds for <paramref name="keys"/> (null always holds); cached per clause.</summary>
    public static bool Holds(string? when, IReadOnlyDictionary<string, ContextValue> keys)
    {
        if (when is null) return true;
        return GetOrParse(when).Evaluate(keys);
    }

    /// <summary>Returns whether <paramref name="when"/> holds for <paramref name="snapshot"/> without dictionary allocation (null always holds).</summary>
    public static bool Holds(string? when, in EditorContextSnapshot snapshot)
    {
        if (when is null) return true;
        return GetOrParse(when).Evaluate(in snapshot);
    }

    private static WhenClause GetOrParse(string when) =>
        Cache.TryGetValue(when, out var compiled) ? compiled : Cache.GetOrAdd(when, static s => Parse(s));

    private static ContextField ResolveField(string key) => key switch
    {
        ContextKeyNames.FocusedPanel => ContextField.FocusedPanel,
        ContextKeyNames.TextInputFocus => ContextField.TextInputFocus,
        ContextKeyNames.ListFocus => ContextField.ListFocus,
        ContextKeyNames.PopupOpen => ContextField.PopupOpen,
        ContextKeyNames.ModalOpen => ContextField.ModalOpen,
        ContextKeyNames.Gesture => ContextField.Gesture,
        ContextKeyNames.ProjectOpen => ContextField.ProjectOpen,
        ContextKeyNames.SceneOpen => ContextField.SceneOpen,
        ContextKeyNames.SceneDirty => ContextField.SceneDirty,
        ContextKeyNames.PlayState => ContextField.PlayState,
        ContextKeyNames.InputToGame => ContextField.InputToGame,
        ContextKeyNames.SelectionCount => ContextField.SelectionCount,
        ContextKeyNames.Flying => ContextField.Flying,
        ContextKeyNames.ViewportTool => ContextField.ViewportTool,
        ContextKeyNames.CanUndo => ContextField.CanUndo,
        ContextKeyNames.CanRedo => ContextField.CanRedo,
        _ => ContextField.Unknown,
    };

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

        Expr ParsePrimary()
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
            var field = ResolveField(key);
            if (!HasNext() || Peek().Kind != TokenKind.Op ||
                Peek().Text is not ("==" or "!=" or ">" or ">=" or "<" or "<="))
            {
                return new TruthyExpr(key, field);
            }

            var op = tokens[pos++].Text;
            var hasLiteral = HasNext();
            var literal = hasLiteral ? tokens[pos++] : default;

            if (op is "==" or "!=")
            {
                if (!hasLiteral || literal.Kind != TokenKind.String)
                    throw Fail($"{op} compares with a quoted string");
                return new StringEqExpr(key, field, literal.Text, op == "==");
            }

            if (!hasLiteral || literal.Kind != TokenKind.Number)
                throw Fail($"{op} compares with a number");

            var threshold = double.Parse(literal.Text, NumberStyles.Float, CultureInfo.InvariantCulture);
            var cmpOp = op switch
            {
                ">" => NumberCmpOp.Gt,
                ">=" => NumberCmpOp.Ge,
                "<" => NumberCmpOp.Lt,
                "<=" => NumberCmpOp.Le,
                _ => throw Fail($"unexpected operator \"{op}\""),
            };
            return new NumberCmpExpr(key, field, cmpOp, threshold);
        }

        Expr ParseUnary()
        {
            if (!TakeOp("!")) return ParsePrimary();
            return new NotExpr(ParseUnary());
        }

        Expr ParseAnd()
        {
            var left = ParseUnary();
            while (TakeOp("&&"))
                left = new AndExpr(left, ParseUnary());
            return left;
        }

        Expr ParseOrImpl()
        {
            var left = ParseAnd();
            while (TakeOp("||"))
                left = new OrExpr(left, ParseAnd());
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
