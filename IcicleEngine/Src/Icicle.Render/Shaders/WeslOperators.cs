namespace Icicle.Render.Shaders;

/// <summary>
/// Refuses an expression that WGSL wants parentheses in, such as <c>a &lt;&lt; 2u | b</c>. The compiler of a desktop build takes it
/// and the one of a browser does not, so without this a shader draws on the desktop and nothing on the Web.
/// </summary>
internal static class WeslOperators
{
    private enum Kind : byte { Bits, Shift, Compare, Logic, Math }

    /// <summary>The operators of one expression so far, without what stands in parentheses inside it.</summary>
    private struct Expression
    {
        public bool Attribute;
        public string? Bits;
        public string? Other;
        public string? Logic;
        public string? Compare;
        public string? Shift;
        public string? Math;
    }

    public static void Check(WeslToken[] tokens, string source, string modulePath, int[] lineStarts)
    {
        var angles = TemplateAngles(tokens);
        var outer = new Stack<Expression>();
        var now = new Expression();
        var afterOperand = false;
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            switch (token.Kind)
            {
                case TokenKind.Ident when token.Text is "return" or "if" or "else" or "while" or "for" or "switch" or "case" or "let" or "var" or "const":
                    (now, afterOperand) = (new Expression { Attribute = now.Attribute }, false);
                    continue;
                case TokenKind.Ident or TokenKind.Number or TokenKind.String:
                    afterOperand = true;
                    continue;
                case TokenKind.LParen or TokenKind.LBracket or TokenKind.LBrace:
                    outer.Push(now);
                    // Conditions of the linker, as in @if(a && b), are not WGSL.
                    (now, afterOperand) = (new Expression { Attribute = now.Attribute || (i > 1 && tokens[i - 2].Kind == TokenKind.At) }, false);
                    continue;
                case TokenKind.RParen or TokenKind.RBracket:
                    (now, afterOperand) = (outer.Count > 0 ? outer.Pop() : default, true);
                    continue;
                case TokenKind.RBrace:
                    if (outer.Count > 0) outer.Pop();
                    (now, afterOperand) = (default, false);
                    continue;
                case TokenKind.Dot or TokenKind.ColonColon:
                    continue;
                case TokenKind.LAngle or TokenKind.RAngle when angles.Contains(i):
                    afterOperand = token.Kind == TokenKind.RAngle;
                    continue;
            }
            var text = Operator(tokens, i, source);
            i += text.Length - (token.End - token.Start);
            var kind = KindOf(text);
            if (kind is null)
            {
                // A separator or an assignment: a new expression begins.
                if (text is not ("!" or "~")) now = new Expression { Attribute = now.Attribute };
                afterOperand = false;
                continue;
            }
            if (!afterOperand) continue; // One operand: -a, &a, *a.
            afterOperand = false;
            if (now.Attribute) continue;
            if (Conflict(ref now, kind.Value, text) is { } with)
            {
                var (line, _) = WeslLexer.LocateOffset(lineStarts, token.Start);
                throw new InvalidOperationException($"Module '{modulePath}' line {line} mixes '{with}' and '{text}' without parentheses, which a browser refuses: {source.AsSpan(lineStarts[line - 1]).Trim().ToString().Split('\n')[0].Trim()}");
            }
        }
    }

    /// <summary>The operator before <paramref name="text"/> that it may not follow, or null once it is noted.</summary>
    private static string? Conflict(ref Expression now, Kind kind, string text)
    {
        if (kind == Kind.Bits)
        {
            if (now.Other is not null || (now.Bits is not null && now.Bits != text)) return now.Other ?? now.Bits;
            now.Bits = text;
            return null;
        }
        if (now.Bits is not null) return now.Bits;
        now.Other = text;
        switch (kind)
        {
            case Kind.Logic:
                if (now.Logic is not null && now.Logic != text) return now.Logic;
                (now.Logic, now.Compare, now.Shift, now.Math) = (text, null, null, null);
                return null;
            case Kind.Compare:
                if (now.Compare is not null) return now.Compare;
                (now.Compare, now.Shift, now.Math) = (text, null, null);
                return null;
            case Kind.Shift:
                if ((now.Shift ?? now.Math) is { } before) return before;
                now.Shift = text;
                return null;
            default:
                now.Math = text;
                return now.Shift;
        }
    }

    private static Kind? KindOf(string text) => text switch
    {
        "|" or "&" or "^" => Kind.Bits,
        "<<" or ">>" => Kind.Shift,
        "<" or ">" or "<=" or ">=" or "==" or "!=" => Kind.Compare,
        "&&" or "||" => Kind.Logic,
        "+" or "-" or "*" or "/" or "%" => Kind.Math,
        _ => null,
    };

    /// <summary>The operator that starts at token <paramref name="i"/>, whose characters the lexer keeps apart.</summary>
    private static string Operator(WeslToken[] tokens, int i, string source)
    {
        var token = tokens[i];
        var end = token.End;
        for (var next = i + 1; next < tokens.Length && next < i + 3 && tokens[next].Start == end && tokens[next].Kind is TokenKind.LAngle or TokenKind.RAngle or TokenKind.Equals; next++)
        {
            var longer = source[token.Start..tokens[next].End];
            if (longer is not ("<<" or ">>" or "<=" or ">=" or "==" or "!=" or "<<=" or ">>=" or "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" or "^=")) break;
            end = tokens[next].End;
        }
        return source[token.Start..end];
    }

    /// <summary>The angle tokens that enclose the parameters of a type, as in <c>array&lt;vec4&lt;f32&gt;, 4&gt;</c>, found the way WGSL says.</summary>
    private static HashSet<int> TemplateAngles(WeslToken[] tokens)
    {
        var found = new HashSet<int>();
        var pending = new Stack<(int Token, int Depth)>();
        var depth = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            bool Next(TokenKind kind) => i + 1 < tokens.Length && tokens[i + 1].Kind == kind && tokens[i + 1].Start == tokens[i].End;
            switch (tokens[i].Kind)
            {
                case TokenKind.Ident when i + 1 < tokens.Length && tokens[i + 1].Kind == TokenKind.LAngle:
                    i++;
                    if (Next(TokenKind.LAngle) || Next(TokenKind.Equals)) i++;
                    else pending.Push((i, depth));
                    break;
                case TokenKind.RAngle when pending.TryPeek(out var open) && open.Depth == depth:
                    pending.Pop();
                    found.Add(open.Token);
                    found.Add(i);
                    break;
                case TokenKind.LParen or TokenKind.LBracket:
                    depth++;
                    break;
                case TokenKind.RParen or TokenKind.RBracket:
                    while (pending.TryPeek(out var inside) && inside.Depth >= depth) pending.Pop();
                    depth = Math.Max(0, depth - 1);
                    break;
                case TokenKind.AmpAmp or TokenKind.PipePipe:
                    while (pending.TryPeek(out var side) && side.Depth >= depth) pending.Pop();
                    break;
                case TokenKind.Bang when Next(TokenKind.Equals):
                    i++;
                    break;
                case TokenKind.Equals when Next(TokenKind.Equals):
                    i++;
                    break;
                case TokenKind.Semicolon or TokenKind.LBrace or TokenKind.Colon or TokenKind.Equals:
                    pending.Clear();
                    depth = 0;
                    break;
            }
        }
        return found;
    }
}
