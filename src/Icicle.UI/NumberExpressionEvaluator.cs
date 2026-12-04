using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Icicle.UI;

public enum NumberExpressionErrorKind : byte
{
    Unexpected,
    UnknownName,
    UnknownUnit,
    UnexpectedEnd,
    NotFinite,
    NoCurrent,
}

/// <summary>Reason an expression failed to evaluate, at a 0-based index in the normalized input.</summary>
public readonly record struct NumberExpressionError(
    NumberExpressionErrorKind Error,
    int At,
    string? Token = null);

/// <summary>Outcome of <see cref="NumberExpressionEvaluator.Evaluate"/>.</summary>
public readonly record struct NumberExpressionResult
{
    public bool IsSuccess => Error is null;
    public double Value { get; }
    public NumberExpressionError? Error { get; }

    private NumberExpressionResult(double value)
    {
        Value = value;
        Error = null;
    }

    private NumberExpressionResult(NumberExpressionError error)
    {
        Value = double.NaN;
        Error = error;
    }

    public static NumberExpressionResult Ok(double value) => new(value);

    public static NumberExpressionResult Fail(NumberExpressionError error) => new(error);
}

/// <summary>
/// Evaluates numeric field expressions: <c>+ - * / % ^</c>, parentheses, <c>pi</c>, <c>tau</c>,
/// <c>sqrt abs min max round floor ceil</c>, leading relative edits (<c>+= -= *= /=</c>),
/// full-width digits/signs, and dimension-checked unit suffixes.
/// </summary>
public static partial class NumberExpressionEvaluator
{
    private enum TokenKind : byte
    {
        Number,
        Name,
        Op,
        End,
    }

    private readonly record struct Token(TokenKind Kind, string Text, int At);

    private sealed class EvalFailure(NumberExpressionError error) : Exception
    {
        public NumberExpressionError Error { get; } = error;
    }

    private static readonly FrozenDictionary<string, double>[] UnitDimensions =
    [
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["m"] = 1.0,
            ["cm"] = 0.01,
            ["mm"] = 0.001,
            ["km"] = 1000.0,
        }.ToFrozenDictionary(StringComparer.Ordinal),
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["°"] = 1.0,
            ["deg"] = 1.0,
            ["rad"] = 180.0 / Math.PI,
        }.ToFrozenDictionary(StringComparer.Ordinal),
    ];

    private static readonly FrozenDictionary<string, double> Constants =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["pi"] = Math.PI,
            ["tau"] = 2.0 * Math.PI,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> Functions =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "sqrt", "abs", "min", "max", "round", "floor", "ceil",
        }.ToFrozenSet(StringComparer.Ordinal);

    [GeneratedRegex(@"^\s*([-+*/])=", RegexOptions.CultureInvariant)]
    private static partial Regex RelativePattern();

    [GeneratedRegex(
        @"\G\s*(?:(\d+\.?\d*(?:[eE][+-]?\d+)?|\.\d+(?:[eE][+-]?\d+)?)|([A-Za-z_]+|°)|([-+*/%^(),]))",
        RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    public static NumberExpressionResult Evaluate(string source, double? current = null, string? unit = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var text = source
            .Normalize(NormalizationForm.FormKC)
            .Replace('−', '-')
            .Replace('×', '*')
            .Replace('÷', '/');

        try
        {
            var relative = RelativePattern().Match(text);
            var tokenSource = relative.Success
                ? text[relative.Length..].PadLeft(text.Length)
                : text;
            var tokens = Tokenize(tokenSource);
            var index = 0;

            Token Peek() => tokens[index];
            Token Next() => tokens[index++];

            double Unexpected(Token t) => throw new EvalFailure(
                t.Kind == TokenKind.End
                    ? new NumberExpressionError(NumberExpressionErrorKind.UnexpectedEnd, t.At)
                    : new NumberExpressionError(NumberExpressionErrorKind.Unexpected, t.At, t.Text));

            void Expect(string op)
            {
                var t = Next();
                if (t.Kind != TokenKind.Op || !string.Equals(t.Text, op, StringComparison.Ordinal))
                {
                    Unexpected(t);
                }
            }

            var fieldDim = FindDimension(unit);

            double? UnitScale(Token t)
            {
                if (t.Kind != TokenKind.Name || Constants.ContainsKey(t.Text) || Functions.Contains(t.Text))
                {
                    return null;
                }
                if (unit is not null && string.Equals(t.Text, unit, StringComparison.Ordinal))
                {
                    return 1.0;
                }
                var dim = FindDimension(t.Text);
                if (dim is null || !ReferenceEquals(dim, fieldDim) || unit is null)
                {
                    throw new EvalFailure(new NumberExpressionError(NumberExpressionErrorKind.UnknownUnit, t.At, t.Text));
                }
                return dim[t.Text] / dim[unit];
            }

            double Primary()
            {
                var t = Next();
                if (t.Kind == TokenKind.Number)
                {
                    return double.Parse(t.Text, CultureInfo.InvariantCulture);
                }
                if (t.Kind == TokenKind.Op && t.Text == "(")
                {
                    var inner = Sum();
                    Expect(")");
                    return inner;
                }
                if (t.Kind == TokenKind.Name)
                {
                    if (Constants.TryGetValue(t.Text, out var constant))
                    {
                        return constant;
                    }
                    if (!Functions.Contains(t.Text))
                    {
                        throw new EvalFailure(new NumberExpressionError(NumberExpressionErrorKind.UnknownName, t.At, t.Text));
                    }
                    Expect("(");
                    var args = new List<double> { Sum() };
                    while (Peek().Kind == TokenKind.Op && Peek().Text == ",")
                    {
                        Next();
                        args.Add(Sum());
                    }
                    Expect(")");
                    return InvokeFunction(t.Text, args);
                }
                return Unexpected(t);
            }

            double Postfix()
            {
                var v = Primary();
                var scale = UnitScale(Peek());
                if (!scale.HasValue)
                {
                    return v;
                }
                Next();
                return v * scale.Value;
            }

            double Power()
            {
                var @base = Postfix();
                if (Peek().Kind != TokenKind.Op || Peek().Text != "^")
                {
                    return @base;
                }
                Next();
                return Math.Pow(@base, Unary());
            }

            double Unary()
            {
                var t = Peek();
                if (t.Kind == TokenKind.Op && t.Text is "-" or "+")
                {
                    Next();
                    var v = Unary();
                    return t.Text == "-" ? -v : v;
                }
                return Power();
            }

            double Product()
            {
                var v = Unary();
                for (var t = Peek(); t.Kind == TokenKind.Op && t.Text is "*" or "/" or "%"; t = Peek())
                {
                    Next();
                    var r = Unary();
                    v = t.Text switch
                    {
                        "*" => v * r,
                        "/" => v / r,
                        _ => v % r,
                    };
                }
                return v;
            }

            double Sum()
            {
                var v = Product();
                for (var t = Peek(); t.Kind == TokenKind.Op && t.Text is "+" or "-"; t = Peek())
                {
                    Next();
                    var r = Product();
                    v = t.Text == "+" ? v + r : v - r;
                }
                return v;
            }

            var value = Sum();
            if (Peek().Kind != TokenKind.End)
            {
                Unexpected(Peek());
            }

            if (relative.Success)
            {
                if (!current.HasValue)
                {
                    return NumberExpressionResult.Fail(new NumberExpressionError(NumberExpressionErrorKind.NoCurrent, relative.Index));
                }
                var cur = current.Value;
                value = relative.Groups[1].Value switch
                {
                    "+" => cur + value,
                    "-" => cur - value,
                    "*" => cur * value,
                    _ => cur / value,
                };
            }

            return double.IsFinite(value)
                ? NumberExpressionResult.Ok(value)
                : NumberExpressionResult.Fail(new NumberExpressionError(NumberExpressionErrorKind.NotFinite, 0));
        }
        catch (EvalFailure failure)
        {
            return NumberExpressionResult.Fail(failure.Error);
        }
    }

    private static FrozenDictionary<string, double>? FindDimension(string? unit)
    {
        if (unit is null)
        {
            return null;
        }
        foreach (var dim in UnitDimensions)
        {
            if (dim.ContainsKey(unit))
            {
                return dim;
            }
        }
        return null;
    }

    private static double InvokeFunction(string name, List<double> args) => name switch
    {
        "sqrt" => Math.Sqrt(args[0]),
        "abs" => Math.Abs(args[0]),
        "round" => double.IsNaN(args[0]) ? double.NaN : Math.Floor(args[0] + 0.5),
        "floor" => Math.Floor(args[0]),
        "ceil" => Math.Ceiling(args[0]),
        "min" => Reduce(args, static (a, b) => double.IsNaN(a) || double.IsNaN(b) ? double.NaN : Math.Min(a, b)),
        "max" => Reduce(args, static (a, b) => double.IsNaN(a) || double.IsNaN(b) ? double.NaN : Math.Max(a, b)),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    private static double Reduce(List<double> args, Func<double, double, double> combine)
    {
        var acc = args[0];
        for (var i = 1; i < args.Count; i++)
        {
            acc = combine(acc, args[i]);
        }
        return acc;
    }

    private static List<Token> Tokenize(string source)
    {
        var tokens = new List<Token>();
        var i = 0;
        var regex = TokenPattern();
        while (true)
        {
            var m = regex.Match(source, i);
            if (!m.Success)
            {
                var rest = source.AsSpan(i);
                var at = i + (rest.Length - rest.TrimStart().Length);
                if (at >= source.Length)
                {
                    break;
                }
                throw new EvalFailure(new NumberExpressionError(NumberExpressionErrorKind.Unexpected, at, source[at].ToString()));
            }
            var kind = m.Groups[1].Success
                ? TokenKind.Number
                : m.Groups[2].Success
                    ? TokenKind.Name
                    : TokenKind.Op;
            var group = kind switch
            {
                TokenKind.Number => m.Groups[1],
                TokenKind.Name => m.Groups[2],
                _ => m.Groups[3],
            };
            tokens.Add(new Token(kind, group.Value, group.Index));
            i = m.Index + m.Length;
        }

        tokens.Add(new Token(TokenKind.End, string.Empty, source.AsSpan().TrimEnd().Length));
        return tokens;
    }
}
