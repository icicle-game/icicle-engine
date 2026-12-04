using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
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

    private static readonly FrozenSet<string> ZeroArgFunctionKeys = new[]
    {
        "themeDiagnostics.invalid-id",
        "themeDiagnostics.missing-mode",
        "themeDiagnostics.invalid-mode",
    }.ToFrozenSet(StringComparer.Ordinal);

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

    [GeneratedRegex(@"\{([A-Za-z0-9_]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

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
        FrozenDictionary<string, ImmutableArray<string>> keyOrder,
        int totalCount,
        MessageCatalog? pseudoSource = null)
    {
        Locale = locale;
        Formatters = LocaleFormatters.For(locale);
        SectionOrder = sectionOrder;
        Sections = sections;
        _keyOrder = keyOrder;
        TotalCount = totalCount;
        _pseudoSource = pseudoSource;
        _isZh = string.Equals(locale, EditorLocales.ZhCn, StringComparison.OrdinalIgnoreCase);
    }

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

    /// <summary>Whether <paramref name="section"/>.<paramref name="key"/> is a callable/parameterized entry.</summary>
    public bool IsParameterized(string section, string key)
    {
        var fullKey = $"{section}.{key}";
        if (ZeroArgFunctionKeys.Contains(fullKey)) return true;
        var source = _pseudoSource ?? this;
        return PlaceholderRegex().IsMatch(source.Get(section, key));
    }

    /// <summary>Sorted unique placeholder variable names inside <paramref name="template"/>.</summary>
    public static ImmutableArray<string> ExtractPlaceholders(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match match in PlaceholderRegex().Matches(template))
            set.Add(match.Groups[1].Value);
        return [.. set];
    }

    public ImmutableArray<string> GetPlaceholders(string section, string key) =>
        ExtractPlaceholders((_pseudoSource ?? this).Get(section, key));

    public string Format(string section, string key, params (string Key, object? Value)[] args)
    {
        if (args.Length == 0)
            return Format(section, key, (IReadOnlyDictionary<string, object?>?)null);
        var dict = new Dictionary<string, object?>(args.Length, StringComparer.Ordinal);
        foreach (var (k, v) in args)
            dict[k] = v;
        return Format(section, key, dict);
    }

    public string Format(string section, string key, IReadOnlyDictionary<string, object?>? args)
    {
        if (_pseudoSource is not null)
        {
            var rendered = _pseudoSource.Format(section, key, args);
            return _pseudoSource.IsParameterized(section, key)
                ? PseudoLocalizer.Wrap(rendered)
                : PseudoLocalizer.LocalizeString(rendered);
        }

        var fullKey = $"{section}.{key}";
        var special = TryFormatSpecial(fullKey, args);
        if (special is not null) return special;

        var template = Get(section, key);
        if (args is null || args.Count == 0) return template;

        return PlaceholderRegex().Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            return args.TryGetValue(name, out var val) ? ValueToString(val) : match.Value;
        });
    }

    private string? TryFormatSpecial(string fullKey, IReadOnlyDictionary<string, object?>? args)
    {
        if (args is null) return null;
        var f = Formatters;
        return fullKey switch
        {
            "shell.playing" => _isZh
                ? $"运行中 · {f.Clock(Num(args, "seconds"))}"
                : $"Playing · {f.Clock(Num(args, "seconds"))}",
            "shell.paused" => _isZh
                ? $"已暂停 · 第 {f.Integer(Num(args, "frame"))} 帧"
                : $"Paused · frame {f.Integer(Num(args, "frame"))}",
            "shell.count" => f.Integer(Num(args, "n")),
            "shell.importing" => _isZh
                ? $"正在导入 {f.Integer(Num(args, "done"))} / {f.Integer(Num(args, "total"))}"
                : $"Importing {f.Integer(Num(args, "done"))} of {f.Integer(Num(args, "total"))}",
            "shell.entities" => FormatEntities(f, Num(args, "selected"), Num(args, "entities")),
            "shell.frame" => $"{f.Quantity(Num(args, "fps"), LocaleUnits.Fps)} · {f.Quantity(Num(args, "ms"), LocaleUnits.Milliseconds, 1)}",
            "shell.upscaling" => $"{Str(args, "name")} {f.Percent(Num(args, "ratio"))}",
            "shell.uiScale" => f.Percent(Num(args, "ratio")),
            "commands.copiedEntities" => _isZh
                ? $"已复制 {f.Plural(Num(args, "n"), new PluralForms("# 个实体"))}"
                : $"Copied {f.Plural(Num(args, "n"), new PluralForms("# entities", One: "# entity"))}",
            "commands.failed" => FormatCommandFailed(Str(args, "title")),
            "settings.themeBroken" => _isZh
                ? $"“{Str(args, "name")}”有 {f.Integer(Num(args, "errors"))} 处错误。修复主题文件后即可使用。"
                : $"“{Str(args, "name")}” has {f.Plural(Num(args, "errors"), new PluralForms("# errors", One: "# error"))}. Fix the theme file to use it.",
            "settings.themeKept" => _isZh
                ? $"“{Str(args, "name")}”有 {f.Integer(Num(args, "errors"))} 处错误。修复主题文件前保留它上次的颜色。"
                : $"“{Str(args, "name")}” has {f.Plural(Num(args, "errors"), new PluralForms("# errors", One: "# error"))}. Keeping its last colors until the theme file is fixed.",
            "themeDiagnostics.wrong-type" => FormatWrongType(Str(args, "expected")),
            "console.repeated" => $"×{f.Integer(Num(args, "count"))}",
            "console.copied" => _isZh
                ? f.Plural(Num(args, "count"), new PluralForms("已复制 # 条消息"))
                : f.Plural(Num(args, "count"), new PluralForms("Copied # messages", One: "Copied # message")),
            "viewport.meters" => FormatMeters(f, Num(args, "value")),
            "viewport.degrees" => f.Quantity(Num(args, "value"), LocaleUnits.Degrees),
            "viewport.cellCount" => _isZh
                ? f.Plural(Num(args, "count"), new PluralForms("# 格"))
                : f.Plural(Num(args, "count"), new PluralForms("# cells", One: "# cell")),
            "viewport.statsFrame" => $"{f.Quantity(Num(args, "fps"), LocaleUnits.Fps)} · {f.Quantity(Num(args, "ms"), LocaleUnits.Milliseconds, 1)}",
            "viewport.statsCpu" => $"CPU {f.Quantity(Num(args, "ms"), LocaleUnits.Milliseconds, 1)}",
            "viewport.statsGpu" => $"GPU {f.Quantity(Num(args, "ms"), LocaleUnits.Milliseconds, 1)}",
            "themeEditor.allPass" => _isZh
                ? $"{f.Integer(Num(args, "count"))} 组配对全部达标"
                : f.Plural(Num(args, "count"), new PluralForms("All # pairs pass", One: "The # pair passes")),
            "themeEditor.failing" => _isZh
                ? $"{f.Integer(Num(args, "count"))} 组配对未达标"
                : f.Plural(Num(args, "count"), new PluralForms("# pairs fail", One: "# pair fails")),
            "dnd.more" => $"+{f.Integer(Num(args, "n"))}",
            "dnd.imported" => _isZh
                ? $"已导入 {f.Plural(Num(args, "n"), new PluralForms("# 个文件"))}"
                : $"Imported {f.Plural(Num(args, "n"), new PluralForms("# files", One: "# file"))}",
            "inspector.selected" => _isZh
                ? f.Plural(Num(args, "count"), new PluralForms("# 个实体"))
                : f.Plural(Num(args, "count"), new PluralForms("# entities", One: "# entity")),
            "inspector.noSuchAsset" => FormatNoSuchAsset(Str(args, "type")),
            "assets.more" => _isZh
                ? $"和另外 {f.Integer(Num(args, "n"))} 项"
                : $" and {f.Integer(Num(args, "n"))} more",
            "assets.deleted" => _isZh
                ? $"已删除 {f.Integer(Num(args, "n"))} 个资产"
                : $"Deleted {f.Plural(Num(args, "n"), new PluralForms("# assets", One: "# asset"))}",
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

    private static string Str(IReadOnlyDictionary<string, object?> args, string key) =>
        args.TryGetValue(key, out var val) ? ValueToString(val) : string.Empty;

    private static double Num(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var val) || val is null) return 0.0;
        return val switch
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
    }

    private static string ValueToString(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        bool b => b ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static MessageCatalog LoadEmbedded(string locale, string resourceName)
    {
        using var stream = typeof(MessageCatalog).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded message catalog \"{resourceName}\" was not found.");
        using var doc = JsonDocument.Parse(stream);
        var sectionOrder = ImmutableArray.CreateBuilder<string>();
        var sections = new Dictionary<string, FrozenDictionary<string, string>>(StringComparer.Ordinal);
        var keyOrder = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);
        var total = 0;

        foreach (var sectionProp in doc.RootElement.EnumerateObject())
        {
            var secName = sectionProp.Name;
            sectionOrder.Add(secName);
            var keys = ImmutableArray.CreateBuilder<string>();
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entryProp in sectionProp.Value.EnumerateObject())
            {
                keys.Add(entryProp.Name);
                entries[entryProp.Name] = entryProp.Value.GetString()
                    ?? throw new InvalidDataException($"Catalog entry \"{secName}.{entryProp.Name}\" must be a string.");
                total++;
            }
            keyOrder[secName] = keys.ToImmutable();
            sections[secName] = entries.ToFrozenDictionary(StringComparer.Ordinal);
        }

        return new MessageCatalog(
            locale,
            sectionOrder.ToImmutable(),
            sections.ToFrozenDictionary(StringComparer.Ordinal),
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
            source._keyOrder,
            source.TotalCount,
            pseudoSource: source);
    }
}
