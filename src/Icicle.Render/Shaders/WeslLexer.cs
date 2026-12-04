namespace Icicle.Render.Shaders;

internal enum TokenKind : byte
{
    Ident,
    Number,
    String,
    At,
    ColonColon,
    Colon,
    Semicolon,
    Comma,
    Dot,
    Arrow,
    LBrace,
    RBrace,
    LParen,
    RParen,
    LBracket,
    RBracket,
    LAngle,
    RAngle,
    Equals,
    Bang,
    AmpAmp,
    PipePipe,
    Symbol,
}

internal readonly record struct WeslToken(TokenKind Kind, int Start, int End, string? Text = null)
{
    public bool IsIdent(string value) =>
        Kind == TokenKind.Ident && string.Equals(Text, value, StringComparison.Ordinal);

    public ReadOnlySpan<char> Slice(string source) => source.AsSpan(Start, End - Start);
}

internal static class WeslLexer
{
    public static int[] ComputeLineStarts(string source)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '\n')
                starts.Add(i + 1);
        }
        return [.. starts];
    }

    public static (int Line, int Column) LocateOffset(int[] lineStarts, int offset)
    {
        var clamped = Math.Max(0, offset);
        var idx = Array.BinarySearch(lineStarts, clamped);
        if (idx < 0)
            idx = ~idx - 1;
        if (idx < 0)
            idx = 0;
        return (idx + 1, clamped - lineStarts[idx] + 1);
    }

    public static WeslToken[] Tokenize(string source, string modulePath)
    {
        var tokens = new List<WeslToken>(Math.Max(16, source.Length / 6));
        var len = source.Length;
        var i = 0;

        while (i < len)
        {
            var c = source[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Line comment.
            if (c == '/' && i + 1 < len && source[i + 1] == '/')
            {
                i += 2;
                while (i < len && source[i] != '\n')
                    i++;
                continue;
            }

            // Nestable block comment (WGSL allows nested /* /* ... */ */).
            if (c == '/' && i + 1 < len && source[i + 1] == '*')
            {
                var start = i;
                i += 2;
                var depth = 1;
                while (i < len && depth > 0)
                {
                    if (source[i] == '/' && i + 1 < len && source[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (source[i] == '*' && i + 1 < len && source[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }
                if (depth != 0)
                {
                    throw new InvalidOperationException(
                        $"Unterminated block comment in module '{modulePath}' at offset {start}.");
                }
                continue;
            }

            // Quoted string literal (skipped during constant substitution and identifier rewriting).
            if (c == '"')
            {
                var start = i++;
                while (i < len && source[i] != '"')
                {
                    if (source[i] == '\\' && i + 1 < len)
                        i += 2;
                    else
                        i++;
                }
                if (i >= len)
                {
                    throw new InvalidOperationException(
                        $"Unterminated string literal in module '{modulePath}' at offset {start}.");
                }
                i++;
                tokens.Add(new WeslToken(TokenKind.String, start, i));
                continue;
            }

            // Identifier.
            if (IsIdentStart(c))
            {
                var start = i++;
                while (i < len && IsIdentPart(source[i]))
                    i++;
                tokens.Add(new WeslToken(TokenKind.Ident, start, i, source[start..i]));
                continue;
            }

            // Numeric literal (decimal, hex, float, hex float with optional u/i/f/h suffix).
            if (IsAsciiDigit(c) || (c == '.' && i + 1 < len && IsAsciiDigit(source[i + 1])))
            {
                var start = i;
                i = ScanNumber(source, i);
                tokens.Add(new WeslToken(TokenKind.Number, start, i));
                continue;
            }

            // Multi-char tokens needed by WESL/WGSL syntax.
            if (c == ':' && i + 1 < len && source[i + 1] == ':')
            {
                tokens.Add(new WeslToken(TokenKind.ColonColon, i, i + 2));
                i += 2;
                continue;
            }
            if (c == '-' && i + 1 < len && source[i + 1] == '>')
            {
                tokens.Add(new WeslToken(TokenKind.Arrow, i, i + 2));
                i += 2;
                continue;
            }
            if (c == '&' && i + 1 < len && source[i + 1] == '&')
            {
                tokens.Add(new WeslToken(TokenKind.AmpAmp, i, i + 2));
                i += 2;
                continue;
            }
            if (c == '|' && i + 1 < len && source[i + 1] == '|')
            {
                tokens.Add(new WeslToken(TokenKind.PipePipe, i, i + 2));
                i += 2;
                continue;
            }

            // Single-char punctuation (< and > stay single so nested templates like array<vec4<f32>> balance cleanly).
            var kind = c switch
            {
                '@' => TokenKind.At,
                ':' => TokenKind.Colon,
                ';' => TokenKind.Semicolon,
                ',' => TokenKind.Comma,
                '.' => TokenKind.Dot,
                '{' => TokenKind.LBrace,
                '}' => TokenKind.RBrace,
                '(' => TokenKind.LParen,
                ')' => TokenKind.RParen,
                '[' => TokenKind.LBracket,
                ']' => TokenKind.RBracket,
                '<' => TokenKind.LAngle,
                '>' => TokenKind.RAngle,
                '=' => TokenKind.Equals,
                '!' => TokenKind.Bang,
                _ => TokenKind.Symbol,
            };
            tokens.Add(new WeslToken(kind, i, i + 1));
            i++;
        }

        return [.. tokens];
    }

    private static int ScanNumber(string source, int i)
    {
        var len = source.Length;
        if (source[i] == '0' && i + 1 < len && (source[i + 1] is 'x' or 'X'))
        {
            i += 2;
            while (i < len && IsHexDigit(source[i]))
                i++;
            if (i < len && source[i] == '.')
            {
                i++;
                while (i < len && IsHexDigit(source[i]))
                    i++;
            }
            if (i < len && (source[i] is 'p' or 'P'))
            {
                i++;
                if (i < len && (source[i] is '+' or '-'))
                    i++;
                while (i < len && IsAsciiDigit(source[i]))
                    i++;
            }
        }
        else
        {
            while (i < len && IsAsciiDigit(source[i]))
                i++;
            if (i < len && source[i] == '.')
            {
                i++;
                while (i < len && IsAsciiDigit(source[i]))
                    i++;
            }
            if (i < len && (source[i] is 'e' or 'E'))
            {
                i++;
                if (i < len && (source[i] is '+' or '-'))
                    i++;
                while (i < len && IsAsciiDigit(source[i]))
                    i++;
            }
        }

        if (i < len && source[i] is 'u' or 'i' or 'f' or 'h')
            i++;

        return i;
    }

    private static bool IsAsciiDigit(char c) => (uint)(c - '0') <= 9;

    private static bool IsHexDigit(char c) =>
        (uint)(c - '0') <= 9 || (uint)(c - 'a') <= 5 || (uint)(c - 'A') <= 5;

    private static bool IsIdentStart(char c) =>
        c == '_' || (uint)(c - 'a') <= 25 || (uint)(c - 'A') <= 25 || (c >= 128 && char.IsLetter(c));

    private static bool IsIdentPart(char c) =>
        c == '_' || (uint)(c - 'a') <= 25 || (uint)(c - 'A') <= 25 || (uint)(c - '0') <= 9 ||
        (c >= 128 && char.IsLetterOrDigit(c));
}
