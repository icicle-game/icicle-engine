using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Icicle.Editor.I18n;

/// <summary>
/// Bilingual Editor message catalog (<c>en-US</c>, <c>zh-CN</c>, and pseudo-localized <c>en-XA</c>)
/// loaded from embedded JSON resources with zero reflection.
/// </summary>
public sealed partial class MessageCatalog
{
    private const string EnUsResource = "Icicle.Editor.I18n.en-US.json";
    private const string ZhCnResource = "Icicle.Editor.I18n.zh-CN.json";

    private sealed class CompiledTemplate(
        string raw,
        string[] literals,
        string[] placeholders,
        ImmutableArray<string> uniquePlaceholders)
    {
        public string Raw { get; } = raw;
        public string[] Literals { get; } = literals;
        public string[] Placeholders { get; } = placeholders;
        public ImmutableArray<string> UniquePlaceholders { get; } = uniquePlaceholders;
        public bool HasPlaceholders => Placeholders.Length > 0;
    }

    private enum ArgKind : byte
    {
        None,
        Double,
        Int,
        String,
    }

    private readonly struct TypedArg
    {
        public readonly string Name;
        public readonly ArgKind Kind;
        public readonly double DoubleValue;
        public readonly int IntValue;
        public readonly string? StringValue;

        public TypedArg(string name, double value)
        {
            Name = name;
            Kind = ArgKind.Double;
            DoubleValue = value;
        }

        public TypedArg(string name, int value)
        {
            Name = name;
            Kind = ArgKind.Int;
            IntValue = value;
        }

        public TypedArg(string name, string value)
        {
            Name = name;
            Kind = ArgKind.String;
            StringValue = value;
        }

        public double AsNumber() => Kind switch
        {
            ArgKind.Double => DoubleValue,
            ArgKind.Int => IntValue,
            ArgKind.String when StringValue is not null &&
                double.TryParse(StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0.0,
        };

        public string AsString() => Kind switch
        {
            ArgKind.String => StringValue ?? string.Empty,
            ArgKind.Int => IntValue.ToString(CultureInfo.InvariantCulture),
            ArgKind.Double => DoubleValue.ToString(CultureInfo.InvariantCulture),
            _ => string.Empty,
        };

        public void AppendTo(ref DefaultInterpolatedStringHandler handler)
        {
            switch (Kind)
            {
                case ArgKind.String:
                    handler.AppendLiteral(StringValue ?? string.Empty);
                    break;
                case ArgKind.Int:
                    handler.AppendFormatted(IntValue);
                    break;
                case ArgKind.Double:
                    handler.AppendFormatted(DoubleValue);
                    break;
            }
        }
    }

    private readonly ref struct FormatArgs
    {
        private readonly byte _typedCount;
        private readonly TypedArg _arg0;
        private readonly TypedArg _arg1;
        private readonly ReadOnlySpan<(string Key, object? Value)> _span;
        private readonly IReadOnlyDictionary<string, object?>? _dict;

        public bool IsPresent { get; }
        public bool HasArgs { get; }

        public FormatArgs(TypedArg arg0)
        {
            _typedCount = 1;
            _arg0 = arg0;
            IsPresent = true;
            HasArgs = true;
        }

        public FormatArgs(TypedArg arg0, TypedArg arg1)
        {
            _typedCount = 2;
            _arg0 = arg0;
            _arg1 = arg1;
            IsPresent = true;
            HasArgs = true;
        }

        public FormatArgs(ReadOnlySpan<(string Key, object? Value)> span)
        {
            _span = span;
            IsPresent = !span.IsEmpty;
            HasArgs = !span.IsEmpty;
        }

        public FormatArgs(IReadOnlyDictionary<string, object?>? dict)
        {
            _dict = dict;
            IsPresent = dict is not null;
            HasArgs = dict is not null && dict.Count > 0;
        }

        public double Num(string key)
        {
            if (_typedCount >= 2 && string.Equals(_arg1.Name, key, StringComparison.Ordinal))
                return _arg1.AsNumber();
            if (_typedCount >= 1 && string.Equals(_arg0.Name, key, StringComparison.Ordinal))
                return _arg0.AsNumber();
            if (!_span.IsEmpty)
            {
                for (var i = _span.Length - 1; i >= 0; i--)
                {
                    if (string.Equals(_span[i].Key, key, StringComparison.Ordinal))
                        return ObjectToNumber(_span[i].Value);
                }
                return 0.0;
            }
            return _dict is not null && _dict.TryGetValue(key, out var val) ? ObjectToNumber(val) : 0.0;
        }

        public string Str(string key)
        {
            if (_typedCount >= 2 && string.Equals(_arg1.Name, key, StringComparison.Ordinal))
                return _arg1.AsString();
            if (_typedCount >= 1 && string.Equals(_arg0.Name, key, StringComparison.Ordinal))
                return _arg0.AsString();
            if (!_span.IsEmpty)
            {
                for (var i = _span.Length - 1; i >= 0; i--)
                {
                    if (string.Equals(_span[i].Key, key, StringComparison.Ordinal))
                        return ValueToString(_span[i].Value);
                }
                return string.Empty;
            }
            return _dict is not null && _dict.TryGetValue(key, out var val) ? ValueToString(val) : string.Empty;
        }

        public bool TryAppendTo(ref DefaultInterpolatedStringHandler handler, string key)
        {
            if (_typedCount >= 2 && string.Equals(_arg1.Name, key, StringComparison.Ordinal))
            {
                _arg1.AppendTo(ref handler);
                return true;
            }
            if (_typedCount >= 1 && string.Equals(_arg0.Name, key, StringComparison.Ordinal))
            {
                _arg0.AppendTo(ref handler);
                return true;
            }
            if (!_span.IsEmpty)
            {
                for (var i = _span.Length - 1; i >= 0; i--)
                {
                    if (string.Equals(_span[i].Key, key, StringComparison.Ordinal))
                    {
                        AppendObject(ref handler, _span[i].Value);
                        return true;
                    }
                }
                return false;
            }
            if (_dict is not null && _dict.TryGetValue(key, out var val))
            {
                AppendObject(ref handler, val);
                return true;
            }
            return false;
        }

        private static void AppendObject(ref DefaultInterpolatedStringHandler handler, object? value)
        {
            switch (value)
            {
                case null:
                    break;
                case string s:
                    handler.AppendLiteral(s);
                    break;
                case bool b:
                    handler.AppendLiteral(b ? "true" : "false");
                    break;
                case int i:
                    handler.AppendFormatted(i);
                    break;
                case double d:
                    handler.AppendFormatted(d);
                    break;
                case IFormattable formattable:
                    handler.AppendLiteral(formattable.ToString(null, CultureInfo.InvariantCulture));
                    break;
                default:
                    handler.AppendLiteral(value.ToString() ?? string.Empty);
                    break;
            }
        }
    }

    private sealed record FlatTemplate(string Section, string Key, CompiledTemplate Template);

    private readonly FrozenDictionary<string, FrozenDictionary<string, CompiledTemplate>> _templates;
    private readonly FrozenDictionary<string, string> _flat;
    private readonly FrozenDictionary<string, FlatTemplate> _flatTemplates;
    private readonly FrozenDictionary<string, ImmutableArray<string>> _keyOrder;
    private readonly MessageCatalog? _pseudoSource;
    private readonly bool _isZh;

    public string Locale { get; }
    public LocaleFormatters Formatters { get; }
    public ImmutableArray<string> SectionOrder { get; }
    public FrozenDictionary<string, FrozenDictionary<string, string>> Sections { get; }
    public int TotalCount { get; }

    private MessageCatalog(
        string locale,
        ImmutableArray<string> sectionOrder,
        FrozenDictionary<string, FrozenDictionary<string, string>> sections,
        FrozenDictionary<string, FrozenDictionary<string, CompiledTemplate>> templates,
        FrozenDictionary<string, ImmutableArray<string>> keyOrder,
        int totalCount,
        MessageCatalog? pseudoSource = null)
    {
        Locale = locale;
        Formatters = LocaleFormatters.For(locale);
        SectionOrder = sectionOrder;
        Sections = sections;
        _templates = templates;
        var flat = new Dictionary<string, string>(totalCount, StringComparer.Ordinal);
        var flatTemplates = new Dictionary<string, FlatTemplate>(totalCount, StringComparer.Ordinal);
        foreach (var sec in sectionOrder)
        {
            var secEntries = sections[sec];
            var secTemplates = templates[sec];
            foreach (var key in keyOrder[sec])
            {
                var fullKey = $"{sec}.{key}";
                flat[fullKey] = secEntries[key];
                flatTemplates[fullKey] = new FlatTemplate(sec, key, secTemplates[key]);
            }
        }
        _flat = flat.ToFrozenDictionary(StringComparer.Ordinal);
        _flatTemplates = flatTemplates.ToFrozenDictionary(StringComparer.Ordinal);
        _keyOrder = keyOrder;
        TotalCount = totalCount;
        _pseudoSource = pseudoSource;
        _isZh = string.Equals(locale, EditorLocales.ZhCn, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly FrozenDictionary<string, string> ZhTomlTypes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["string"] = "字符串",
            ["number"] = "数字",
            ["table"] = "表",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly Lazy<MessageCatalog> EnUsLazy = new(() => LoadEmbedded(EditorLocales.EnUs, EnUsResource));
    private static readonly Lazy<MessageCatalog> ZhCnLazy = new(() => LoadEmbedded(EditorLocales.ZhCn, ZhCnResource));
    private static readonly Lazy<MessageCatalog> EnXaLazy = new(() => CreatePseudo(EnUs));

    [GeneratedRegex(MessagePlaceholders.Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    private static bool IsZeroArgFunctionKey(string section, string key) =>
        section == "themeDiagnostics" && key is "invalid-id" or "missing-mode" or "invalid-mode";

    public static MessageCatalog EnUs => EnUsLazy.Value;
    public static MessageCatalog ZhCn => ZhCnLazy.Value;
    public static MessageCatalog EnXa => EnXaLazy.Value;

    public static MessageCatalog ForLocale(string locale) => locale switch
    {
        EditorLocales.EnUs => EnUs,
        EditorLocales.ZhCn => ZhCn,
        EditorLocales.EnXa => EnXa,
        _ => string.Equals(locale, EditorLocales.ZhCn, StringComparison.OrdinalIgnoreCase) ? ZhCn
            : string.Equals(locale, EditorLocales.EnXa, StringComparison.OrdinalIgnoreCase) ? EnXa
            : EnUs,
    };

    public ImmutableArray<string> KeyOrder(string section) => _keyOrder[section];

    public bool TryGet(string fullKey, out string value)
    {
        if (_flat.TryGetValue(fullKey, out var found))
        {
            value = found;
            return true;
        }
        value = string.Empty;
        return false;
    }

    public string Get(string fullKey)
    {
        if (_flat.TryGetValue(fullKey, out var value)) return value;
        throw new KeyNotFoundException($"Missing message key \"{fullKey}\" in locale \"{Locale}\".");
    }

    public bool TryGet(string section, string key, out string value)
    {
        if (Sections.TryGetValue(section, out var entries) && entries.TryGetValue(key, out var found))
        {
            value = found;
            return true;
        }
        value = string.Empty;
        return false;
    }

    public string Get(string section, string key)
    {
        if (TryGet(section, key, out var value)) return value;
        throw new KeyNotFoundException($"Missing message key \"{section}.{key}\" in locale \"{Locale}\".");
    }

    private FlatTemplate GetFlatTemplate(string fullKey)
    {
        if (_flatTemplates.TryGetValue(fullKey, out var found))
            return found;
        throw new KeyNotFoundException($"Missing message key \"{fullKey}\" in locale \"{Locale}\".");
    }

    private CompiledTemplate GetTemplate(string section, string key)
    {
        if (_templates.TryGetValue(section, out var entries) && entries.TryGetValue(key, out var found))
            return found;
        throw new KeyNotFoundException($"Missing message key \"{section}.{key}\" in locale \"{Locale}\".");
    }

    private static string SinglePlaceholder(string section, string key, CompiledTemplate template)
    {
        var unique = template.UniquePlaceholders;
        if (unique.Length != 1)
            throw new InvalidOperationException($"Message key \"{section}.{key}\" expects {unique.Length} placeholder(s), not 1.");
        return unique[0];
    }

    private string SinglePlaceholder(string section, string key) =>
        SinglePlaceholder(section, key, (_pseudoSource ?? this).GetTemplate(section, key));

    /// <summary>Whether <paramref name="section"/>.<paramref name="key"/> is a callable/parameterized entry.</summary>
    public bool IsParameterized(string section, string key)
    {
        if (IsZeroArgFunctionKey(section, key)) return true;
        return (_pseudoSource ?? this).GetTemplate(section, key).HasPlaceholders;
    }

    /// <summary>Sorted unique placeholder variable names inside <paramref name="template"/>.</summary>
    public static ImmutableArray<string> ExtractPlaceholders(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return [.. MessagePlaceholders.Names(PlaceholderRegex().Matches(template))];
    }

    public ImmutableArray<string> GetPlaceholders(string section, string key) =>
        (_pseudoSource ?? this).GetTemplate(section, key).UniquePlaceholders;

    public string Format(string fullKey, double value)
    {
        var entry = GetFlatTemplate(fullKey);
        return FormatCore(entry.Section, entry.Key, new FormatArgs(new TypedArg(SinglePlaceholder(entry.Section, entry.Key, entry.Template), value)), entry.Template);
    }

    public string Format(string fullKey, int value)
    {
        var entry = GetFlatTemplate(fullKey);
        return FormatCore(entry.Section, entry.Key, new FormatArgs(new TypedArg(SinglePlaceholder(entry.Section, entry.Key, entry.Template), value)), entry.Template);
    }

    public string Format(string fullKey, string arg1Name, double arg1Value, string arg2Name, double arg2Value)
    {
        var entry = GetFlatTemplate(fullKey);
        return FormatCore(entry.Section, entry.Key, new FormatArgs(new TypedArg(arg1Name, arg1Value), new TypedArg(arg2Name, arg2Value)), entry.Template);
    }

    public string Format(string fullKey, params (string Key, object? Value)[] args)
    {
        var entry = GetFlatTemplate(fullKey);
        return FormatCore(entry.Section, entry.Key, new FormatArgs(args.AsSpan()), entry.Template);
    }

    public string Format(string fullKey, IReadOnlyDictionary<string, object?>? args)
    {
        var entry = GetFlatTemplate(fullKey);
        return FormatCore(entry.Section, entry.Key, new FormatArgs(args), entry.Template);
    }

    public string Format(string section, string key, double value) =>
        FormatCore(section, key, new FormatArgs(new TypedArg(SinglePlaceholder(section, key), value)));

    public string Format(string section, string key, int value) =>
        FormatCore(section, key, new FormatArgs(new TypedArg(SinglePlaceholder(section, key), value)));

    public string Format(string section, string key, string value) =>
        FormatCore(section, key, new FormatArgs(new TypedArg(SinglePlaceholder(section, key), value)));

    public string Format(string section, string key, string argName, double value) =>
        FormatCore(section, key, new FormatArgs(new TypedArg(argName, value)));

    public string Format(string section, string key, string argName, int value) =>
        FormatCore(section, key, new FormatArgs(new TypedArg(argName, value)));

    public string Format(string section, string key, string argName, string value) =>
        FormatCore(section, key, new FormatArgs(new TypedArg(argName, value)));

    public string Format(string section, string key, string arg1Name, double arg1Value, string arg2Name, double arg2Value) =>
        FormatCore(section, key, new FormatArgs(new TypedArg(arg1Name, arg1Value), new TypedArg(arg2Name, arg2Value)));

    public string Format(string section, string key, params (string Key, object? Value)[] args) =>
        FormatCore(section, key, new FormatArgs(args.AsSpan()));

    public string Format(string section, string key, IReadOnlyDictionary<string, object?>? args) =>
        FormatCore(section, key, new FormatArgs(args));

    private string FormatCore(string section, string key, in FormatArgs args, CompiledTemplate? resolvedTemplate = null)
    {
        if (_pseudoSource is not null)
        {
            var rendered = _pseudoSource.FormatCore(section, key, in args, resolvedTemplate);
            return _pseudoSource.IsParameterized(section, key)
                ? PseudoLocalizer.Wrap(rendered)
                : PseudoLocalizer.LocalizeString(rendered);
        }

        if (args.IsPresent)
        {
            var special = TryFormatSpecial(section, key, in args);
            if (special is not null) return special;
        }

        var template = resolvedTemplate ?? GetTemplate(section, key);
        if (!template.HasPlaceholders || !args.HasArgs) return template.Raw;

        var handler = new DefaultInterpolatedStringHandler(template.Raw.Length, template.Placeholders.Length, CultureInfo.InvariantCulture);
        for (var i = 0; i < template.Placeholders.Length; i++)
        {
            handler.AppendLiteral(template.Literals[i]);
            var name = template.Placeholders[i];
            if (!args.TryAppendTo(ref handler, name))
            {
                handler.AppendLiteral("{");
                handler.AppendLiteral(name);
                handler.AppendLiteral("}");
            }
        }
        handler.AppendLiteral(template.Literals[^1]);
        return handler.ToStringAndClear();
    }

    private string? TryFormatSpecial(string section, string key, in FormatArgs args)
    {
        var f = Formatters;
        return (section, key) switch
        {
            ("shell", "playing") => _isZh
                ? $"运行中 · {f.Clock(args.Num("seconds"))}"
                : $"Playing · {f.Clock(args.Num("seconds"))}",
            ("shell", "paused") => _isZh
                ? $"已暂停 · 第 {f.Integer(args.Num("frame"))} 帧"
                : $"Paused · frame {f.Integer(args.Num("frame"))}",
            ("shell", "count") => f.Integer(args.Num("n")),
            ("shell", "importing") => _isZh
                ? $"正在导入 {f.Integer(args.Num("done"))} / {f.Integer(args.Num("total"))}"
                : $"Importing {f.Integer(args.Num("done"))} of {f.Integer(args.Num("total"))}",
            ("shell", "entities") => FormatEntities(f, args.Num("selected"), args.Num("entities")),
            ("shell", "frame") => $"{f.Quantity(args.Num("fps"), LocaleUnits.Fps)} · {f.Quantity(args.Num("ms"), LocaleUnits.Milliseconds, 1)}",
            ("shell", "upscaling") => $"{args.Str("name")} {f.Percent(args.Num("ratio"))}",
            ("shell", "uiScale") => f.Percent(args.Num("ratio")),
            ("commands", "copiedEntities") => _isZh
                ? $"已复制 {f.Plural(args.Num("n"), new PluralForms("# 个实体"))}"
                : $"Copied {f.Plural(args.Num("n"), new PluralForms("# entities", One: "# entity"))}",
            ("commands", "failed") => FormatCommandFailed(args.Str("title")),
            ("settings", "themeBroken") => _isZh
                ? $"“{args.Str("name")}”有 {f.Integer(args.Num("errors"))} 处错误。修复主题文件后即可使用。"
                : $"“{args.Str("name")}” has {f.Plural(args.Num("errors"), new PluralForms("# errors", One: "# error"))}. Fix the theme file to use it.",
            ("settings", "themeKept") => _isZh
                ? $"“{args.Str("name")}”有 {f.Integer(args.Num("errors"))} 处错误。修复主题文件前保留它上次的颜色。"
                : $"“{args.Str("name")}” has {f.Plural(args.Num("errors"), new PluralForms("# errors", One: "# error"))}. Keeping its last colors until the theme file is fixed.",
            ("projectSettings", "usedBy") => _isZh
                ? f.Plural(args.Num("count"), new PluralForms("# 个文件在用"))
                : f.Plural(args.Num("count"), new PluralForms("Used by # files", One: "Used by # file")),
            ("themeDiagnostics", "wrong-type") => FormatWrongType(args.Str("expected")),
            ("console", "repeated") => $"×{f.Integer(args.Num("count"))}",
            ("console", "copied") => _isZh
                ? f.Plural(args.Num("count"), new PluralForms("已复制 # 条消息"))
                : f.Plural(args.Num("count"), new PluralForms("Copied # messages", One: "Copied # message")),
            ("viewport", "meters") => FormatMeters(f, args.Num("value")),
            ("viewport", "degrees") => f.Quantity(args.Num("value"), LocaleUnits.Degrees),
            ("viewport", "cellCount") => _isZh
                ? f.Plural(args.Num("count"), new PluralForms("# 格"))
                : f.Plural(args.Num("count"), new PluralForms("# cells", One: "# cell")),
            ("viewport", "statsFrame") => $"{f.Quantity(args.Num("fps"), LocaleUnits.Fps)} · {f.Quantity(args.Num("ms"), LocaleUnits.Milliseconds, 1)}",
            ("viewport", "statsCpu") => $"CPU {f.Quantity(args.Num("ms"), LocaleUnits.Milliseconds, 1)}",
            ("viewport", "statsGpu") => $"GPU {f.Quantity(args.Num("ms"), LocaleUnits.Milliseconds, 1)}",
            ("themeEditor", "allPass") => _isZh
                ? $"{f.Integer(args.Num("count"))} 组配对全部达标"
                : f.Plural(args.Num("count"), new PluralForms("All # pairs pass", One: "The # pair passes")),
            ("themeEditor", "failing") => _isZh
                ? $"{f.Integer(args.Num("count"))} 组配对未达标"
                : f.Plural(args.Num("count"), new PluralForms("# pairs fail", One: "# pair fails")),
            ("dnd", "more") => $"+{f.Integer(args.Num("n"))}",
            ("dnd", "imported") => _isZh
                ? $"已导入 {f.Plural(args.Num("n"), new PluralForms("# 个文件"))}"
                : $"Imported {f.Plural(args.Num("n"), new PluralForms("# files", One: "# file"))}",
            ("inspector", "selected") => _isZh
                ? f.Plural(args.Num("count"), new PluralForms("# 个实体"))
                : f.Plural(args.Num("count"), new PluralForms("# entities", One: "# entity")),
            ("inspector", "noSuchAsset") => FormatNoSuchAsset(args.Str("type")),
            ("assets", "more") => _isZh
                ? $"和另外 {f.Integer(args.Num("n"))} 项"
                : $" and {f.Integer(args.Num("n"))} more",
            ("assets", "deleted") => _isZh
                ? $"已删除 {f.Integer(args.Num("n"))} 个资产"
                : $"Deleted {f.Plural(args.Num("n"), new PluralForms("# assets", One: "# asset"))}",
            _ => null,
        };
    }

    private string FormatEntities(LocaleFormatters f, double selected, double entities)
    {
        if (_isZh)
        {
            var count = f.Plural(entities, new PluralForms("# 个实体"));
            return selected > 0 ? $"已选 {f.Integer(selected)} 个 · {count}" : count;
        }
        var enCount = f.Plural(entities, new PluralForms("# entities", One: "# entity"));
        return selected > 0 ? $"{f.Integer(selected)} selected · {enCount}" : enCount;
    }

    private string FormatCommandFailed(string title)
    {
        var stripped = title.EndsWith('…') ? title[..^1] : title;
        return _isZh ? $"无法执行“{stripped}”。" : $"Couldn't run {stripped}.";
    }

    private string FormatWrongType(string expected)
    {
        if (!_isZh) return $"Must be a {expected}.";
        var mapped = ZhTomlTypes.TryGetValue(expected, out var zh) ? zh : $" {expected} 类型";
        return $"必须是{mapped}。";
    }

    private static string FormatMeters(LocaleFormatters f, double value)
    {
        var digits = IsWhole(value) ? 0 : IsWhole(value * 10.0) ? 1 : 2;
        return f.Quantity(value, LocaleUnits.Meters, digits);
    }

    private string FormatNoSuchAsset(string type)
    {
        if (_isZh) return $"项目中没有这样的资产：{type}";
        var article = type.Length > 0 && type[0] is 'A' or 'E' or 'I' or 'O' or 'U' ? "an" : "a";
        return $"That isn't {article} {type} of this project";
    }

    private static bool IsWhole(double v) => double.IsFinite(v) && Math.Truncate(v) == v;

    private static double ObjectToNumber(object? val) => val switch
    {
        double d => d,
        float f => f,
        int i => i,
        long l => l,
        uint u => u,
        ulong ul => ul,
        decimal m => (double)m,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => 0.0,
    };

    private static string ValueToString(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        bool b => b ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static CompiledTemplate CompileTemplate(string raw)
    {
        var matches = PlaceholderRegex().Matches(raw);
        if (matches.Count == 0)
            return new CompiledTemplate(raw, [raw], [], []);

        var literals = new string[matches.Count + 1];
        var placeholders = new string[matches.Count];
        var unique = new SortedSet<string>(StringComparer.Ordinal);
        var pos = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            literals[i] = raw.Substring(pos, m.Index - pos);
            var name = m.Groups[1].Value;
            placeholders[i] = name;
            unique.Add(name);
            pos = m.Index + m.Length;
        }
        literals[^1] = raw.Substring(pos);
        return new CompiledTemplate(raw, literals, placeholders, [.. unique]);
    }

    private static MessageCatalog LoadEmbedded(string locale, string resourceName)
    {
        using var stream = typeof(MessageCatalog).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded message catalog \"{resourceName}\" was not found.");
        using var doc = JsonDocument.Parse(stream);
        var sectionOrder = ImmutableArray.CreateBuilder<string>();
        var sections = new Dictionary<string, FrozenDictionary<string, string>>(StringComparer.Ordinal);
        var templates = new Dictionary<string, FrozenDictionary<string, CompiledTemplate>>(StringComparer.Ordinal);
        var keyOrder = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);
        var total = 0;

        foreach (var sectionProp in doc.RootElement.EnumerateObject())
        {
            var secName = sectionProp.Name;
            sectionOrder.Add(secName);
            var keys = ImmutableArray.CreateBuilder<string>();
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            var compiledEntries = new Dictionary<string, CompiledTemplate>(StringComparer.Ordinal);
            foreach (var entryProp in sectionProp.Value.EnumerateObject())
            {
                keys.Add(entryProp.Name);
                var raw = entryProp.Value.GetString()
                    ?? throw new InvalidDataException($"Catalog entry \"{secName}.{entryProp.Name}\" must be a string.");
                entries[entryProp.Name] = raw;
                compiledEntries[entryProp.Name] = CompileTemplate(raw);
                total++;
            }
            keyOrder[secName] = keys.ToImmutable();
            sections[secName] = entries.ToFrozenDictionary(StringComparer.Ordinal);
            templates[secName] = compiledEntries.ToFrozenDictionary(StringComparer.Ordinal);
        }

        return new MessageCatalog(
            locale,
            sectionOrder.ToImmutable(),
            sections.ToFrozenDictionary(StringComparer.Ordinal),
            templates.ToFrozenDictionary(StringComparer.Ordinal),
            keyOrder.ToFrozenDictionary(StringComparer.Ordinal),
            total);
    }

    private static MessageCatalog CreatePseudo(MessageCatalog source)
    {
        var sections = new Dictionary<string, FrozenDictionary<string, string>>(source.Sections.Count, StringComparer.Ordinal);
        foreach (var sec in source.SectionOrder)
        {
            var srcEntries = source.Sections[sec];
            var dst = new Dictionary<string, string>(srcEntries.Count, StringComparer.Ordinal);
            foreach (var key in source.KeyOrder(sec))
            {
                var value = srcEntries[key];
                dst[key] = source.IsParameterized(sec, key)
                    ? PseudoLocalizer.Wrap(value)
                    : PseudoLocalizer.LocalizeString(value);
            }
            sections[sec] = dst.ToFrozenDictionary(StringComparer.Ordinal);
        }

        return new MessageCatalog(
            EditorLocales.EnXa,
            source.SectionOrder,
            sections.ToFrozenDictionary(StringComparer.Ordinal),
            source._templates,
            source._keyOrder,
            source.TotalCount,
            pseudoSource: source);
    }
}
