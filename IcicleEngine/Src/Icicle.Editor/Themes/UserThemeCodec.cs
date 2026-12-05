using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Editor.I18n;
using Icicle.UI;
using Icicle.UI.Tokens;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Themes;

/// <summary>All 15 diagnostic codes reported when parsing and resolving user theme TOML files.</summary>
public enum ThemeDiagnosticCode
{
    Syntax,
    InvalidId,
    ReservedId,
    MissingMode,
    UnknownParent,
    BrokenParent,
    ExtendsCycle,
    ExtendsTooDeep,
    InvalidMode,
    WrongType,
    OutOfRange,
    InvalidColor,
    UnknownKey,
    UnknownToken,
    LowContrast,
}

public static class ThemeDiagnosticCodeExtensions
{
    public static readonly ImmutableArray<ThemeDiagnosticCode> All =
    [
        ThemeDiagnosticCode.Syntax,
        ThemeDiagnosticCode.InvalidId,
        ThemeDiagnosticCode.ReservedId,
        ThemeDiagnosticCode.MissingMode,
        ThemeDiagnosticCode.UnknownParent,
        ThemeDiagnosticCode.BrokenParent,
        ThemeDiagnosticCode.ExtendsCycle,
        ThemeDiagnosticCode.ExtendsTooDeep,
        ThemeDiagnosticCode.InvalidMode,
        ThemeDiagnosticCode.WrongType,
        ThemeDiagnosticCode.OutOfRange,
        ThemeDiagnosticCode.InvalidColor,
        ThemeDiagnosticCode.UnknownKey,
        ThemeDiagnosticCode.UnknownToken,
        ThemeDiagnosticCode.LowContrast,
    ];

    private static readonly FrozenDictionary<string, ThemeDiagnosticCode> ByCode =
        All.ToFrozenDictionary(ToCodeString, static c => c, StringComparer.Ordinal);

    public static string ToCodeString(this ThemeDiagnosticCode code) => code switch
    {
        ThemeDiagnosticCode.Syntax => "syntax",
        ThemeDiagnosticCode.InvalidId => "invalid-id",
        ThemeDiagnosticCode.ReservedId => "reserved-id",
        ThemeDiagnosticCode.MissingMode => "missing-mode",
        ThemeDiagnosticCode.UnknownParent => "unknown-parent",
        ThemeDiagnosticCode.BrokenParent => "broken-parent",
        ThemeDiagnosticCode.ExtendsCycle => "extends-cycle",
        ThemeDiagnosticCode.ExtendsTooDeep => "extends-too-deep",
        ThemeDiagnosticCode.InvalidMode => "invalid-mode",
        ThemeDiagnosticCode.WrongType => "wrong-type",
        ThemeDiagnosticCode.OutOfRange => "out-of-range",
        ThemeDiagnosticCode.InvalidColor => "invalid-color",
        ThemeDiagnosticCode.UnknownKey => "unknown-key",
        ThemeDiagnosticCode.UnknownToken => "unknown-token",
        ThemeDiagnosticCode.LowContrast => "low-contrast",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null),
    };

    public static bool TryParseCode(string code, out ThemeDiagnosticCode value) =>
        ByCode.TryGetValue(code, out value);
}

public enum ThemeDiagnosticSeverity
{
    Error,
    Warning,
}

public enum ThemeEntryStatus
{
    Ok,
    Warnings,
    Broken,
}

/// <summary>One problem detected in a user theme file, at a TOML key path (empty for whole-file issues).</summary>
public sealed record ThemeDiagnostic(
    ThemeDiagnosticSeverity Severity,
    ThemeDiagnosticCode Code,
    string Path,
    IReadOnlyDictionary<string, object?> Params,
    string Message);

public sealed record NeutralBasePatch(double? Hue = null, double? Chroma = null);

public sealed record ThemeSeedsPatch(
    ThemeMode? Mode = null,
    NeutralBasePatch? Base = null,
    UiColor? Accent = null,
    UiColor? Highlight = null,
    double? Contrast = null);

public sealed record ThemeFileContent(
    string? Name,
    string? Extends,
    ThemeSeedsPatch Seeds,
    IReadOnlyDictionary<ColorTokenName, UiColor> Overrides);

public sealed record ParsedThemeFile(
    ThemeFileContent? Content,
    ImmutableArray<ThemeDiagnostic> Diagnostics);

/// <summary>Raw user theme file whose <see cref="Id"/> is its file stem without <c>.toml</c>.</summary>
public sealed record UserThemeFile(string Id, string Text, string? Path = null);

/// <summary>Resolved catalog entry; <see cref="Definition"/> is <see langword="null"/> iff <see cref="ThemeEntryStatus.Broken"/>.</summary>
public sealed record ThemeEntry(
    string Id,
    string Name,
    ThemeSource Source,
    string? Path,
    ThemeEntryStatus Status,
    ImmutableArray<ThemeDiagnostic> Diagnostics,
    ThemeDefinition? Definition);

/// <summary>Parses, validates, inherits, and serializes user TOML theme files.</summary>
public static partial class UserThemeCodec
{
    public const int MaxExtends = 4;

    private static readonly FrozenSet<string> TopKeys = new[]
    {
        "name", "extends", "mode", "base", "accent", "highlight", "contrast", "colors",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, object?> EmptyParams =
        FrozenDictionary<string, object?>.Empty;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ThemeIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex BareKeyRegex();

    [GeneratedRegex(@"^line \d+, column \d+: ", RegexOptions.CultureInvariant)]
    private static partial Regex SyntaxPrefixRegex();

    public static bool IsValidThemeId(string id) =>
        id is not null && ThemeIdRegex().IsMatch(id);

    /// <summary>Parses a single user theme TOML file before resolving <c>extends</c>.</summary>
    public static ParsedThemeFile ParseThemeFile(string id, string text)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(text);

        if (!IsValidThemeId(id))
            return new(null, [MakeDiagnostic(ThemeDiagnosticSeverity.Error, ThemeDiagnosticCode.InvalidId, string.Empty, Params(("id", id)))]);
        if (UiThemes.BuiltinTheme(id) is not null)
            return new(null, [MakeDiagnostic(ThemeDiagnosticSeverity.Error, ThemeDiagnosticCode.ReservedId, string.Empty, Params(("id", id)))]);

        JsonObject doc;
        try
        {
            doc = TomlCodec.Parse(text);
        }
        catch (TomlSyntaxError ex)
        {
            var detail = SyntaxPrefixRegex().Replace(ex.Message, string.Empty);
            return new(null, [MakeDiagnostic(
                ThemeDiagnosticSeverity.Error,
                ThemeDiagnosticCode.Syntax,
                string.Empty,
                Params(("line", ex.Line), ("column", ex.Column), ("detail", detail)))]);
        }

        var errors = new List<ThemeDiagnostic>();
        var warnings = new List<ThemeDiagnostic>();

        void AddError(ThemeDiagnosticCode code, string path, IReadOnlyDictionary<string, object?>? p = null) =>
            errors.Add(MakeDiagnostic(ThemeDiagnosticSeverity.Error, code, path, p));

        string? ReadString(string path, JsonObject parent, string key)
        {
            if (!parent.TryGetPropertyValue(key, out var node)) return null;
            if (JsonNodeHelpers.TryGetString(node, out var s)) return s;
            AddError(ThemeDiagnosticCode.WrongType, path, Params(("expected", "string")));
            return null;
        }

        double? ReadNumber(string path, JsonObject parent, string key, double min, double max, bool exclusiveMax = false)
        {
            if (!parent.TryGetPropertyValue(key, out var node)) return null;
            if (!JsonNodeHelpers.TryGetDouble(node, out var num))
            {
                AddError(ThemeDiagnosticCode.WrongType, path, Params(("expected", "number")));
                return null;
            }
            if (num >= min && (exclusiveMax ? num < max : num <= max))
                return num;
            AddError(ThemeDiagnosticCode.OutOfRange, path, Params(("min", min), ("max", max)));
            return null;
        }

        UiColor? ReadColor(string path, JsonObject parent, string key)
        {
            var raw = ReadString(path, parent, key);
            if (raw is null) return null;
            var parsed = ColorMath.ParseColor(raw);
            if (parsed is null)
                AddError(ThemeDiagnosticCode.InvalidColor, path, Params(("value", raw)));
            return parsed;
        }

        foreach (var (key, _) in doc)
        {
            if (!TopKeys.Contains(key))
                warnings.Add(MakeDiagnostic(ThemeDiagnosticSeverity.Warning, ThemeDiagnosticCode.UnknownKey, QuoteKey(key), Params(("key", key))));
        }

        var name = ReadString("name", doc, "name");
        var parentId = ReadString("extends", doc, "extends");

        ThemeMode? mode = null;
        if (doc.TryGetPropertyValue("mode", out var modeNode))
        {
            if (JsonNodeHelpers.TryGetString(modeNode, out var modeStr) && modeStr is "dark" or "light")
                mode = modeStr == "dark" ? ThemeMode.Dark : ThemeMode.Light;
            else
                AddError(ThemeDiagnosticCode.InvalidMode, "mode", Params(("value", JsonNodeHelpers.AsDisplayString(modeNode))));
        }

        var contrast = ReadNumber("contrast", doc, "contrast", 0.0, 1.0);

        NeutralBasePatch? basePatch = null;
        if (doc.TryGetPropertyValue("base", out var baseNode))
        {
            if (baseNode is JsonObject baseTable)
            {
                var hue = ReadNumber("base.hue", baseTable, "hue", 0.0, 360.0, exclusiveMax: true);
                var chroma = ReadNumber("base.chroma", baseTable, "chroma", 0.0, 0.04);
                basePatch = new NeutralBasePatch(hue, chroma);
                foreach (var (key, _) in baseTable)
                {
                    if (key is not ("hue" or "chroma"))
                    {
                        warnings.Add(MakeDiagnostic(
                            ThemeDiagnosticSeverity.Warning,
                            ThemeDiagnosticCode.UnknownKey,
                            $"base.{QuoteKey(key)}",
                            Params(("key", key))));
                    }
                }
            }
            else
            {
                AddError(ThemeDiagnosticCode.WrongType, "base", Params(("expected", "table")));
            }
        }

        var accent = ReadColor("accent", doc, "accent");
        var highlight = ReadColor("highlight", doc, "highlight");

        var overrides = new Dictionary<ColorTokenName, UiColor>();
        if (doc.TryGetPropertyValue("colors", out var colorsNode))
        {
            if (colorsNode is JsonObject colorsTable)
            {
                foreach (var (token, _) in colorsTable)
                {
                    var path = $"colors.{JsonQuote(token)}";
                    if (!ColorTokenNames.TryParse(token, out var tokenName))
                    {
                        warnings.Add(MakeDiagnostic(
                            ThemeDiagnosticSeverity.Warning,
                            ThemeDiagnosticCode.UnknownToken,
                            path,
                            Params(("token", token))));
                        continue;
                    }
                    var color = ReadColor(path, colorsTable, token);
                    if (color is { } c)
                        overrides[tokenName] = c;
                }
            }
            else
            {
                AddError(ThemeDiagnosticCode.WrongType, "colors", Params(("expected", "table")));
            }
        }

        var combined = ImmutableArray.CreateBuilder<ThemeDiagnostic>(errors.Count + warnings.Count);
        combined.AddRange(errors);
        combined.AddRange(warnings);

        var content = new ThemeFileContent(
            name,
            parentId,
            new ThemeSeedsPatch(mode, basePatch, accent, highlight, contrast),
            overrides);
        return new ParsedThemeFile(content, combined.MoveToImmutable());
    }

    /// <summary>Resolves built-in themes followed by user themes sorted ordinally by id.</summary>
    public static ImmutableArray<ThemeEntry> ResolveThemeCatalog(IEnumerable<UserThemeFile> files) =>
        ResolveThemeCatalog(UiThemes.BuiltinThemes, files);

    /// <summary>
    /// Resolves <paramref name="builtins"/> followed by <paramref name="files"/> sorted by id,
    /// chasing <c>extends</c> up to <see cref="MaxExtends"/> user themes and checking contrast floors.
    /// </summary>
    public static ImmutableArray<ThemeEntry> ResolveThemeCatalog(
        IReadOnlyList<ThemeDefinition> builtins,
        IEnumerable<UserThemeFile> files)
    {
        ArgumentNullException.ThrowIfNull(builtins);
        ArgumentNullException.ThrowIfNull(files);

        var fileList = files.ToList();
        var parsedMap = new Dictionary<string, (UserThemeFile File, ParsedThemeFile Parsed)>(StringComparer.Ordinal);
        foreach (var file in fileList)
            parsedMap[file.Id] = (file, ParseThemeFile(file.Id, file.Text));

        var builtinMap = new Dictionary<string, ThemeDefinition>(builtins.Count, StringComparer.Ordinal);
        foreach (var b in builtins)
            builtinMap[b.Id] = b;

        var defaultBuiltin = UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!;
        var resolved = new Dictionary<string, ThemeEntry>(StringComparer.Ordinal);

        ThemeEntry Resolve(string id)
        {
            if (resolved.TryGetValue(id, out var existing)) return existing;
            var (file, parsed) = parsedMap[id];
            var content = parsed.Content;

            ThemeEntry Finish(IEnumerable<ThemeDiagnostic> extra, ThemeDefinition? definition = null)
            {
                var all = parsed.Diagnostics.AddRange(extra);
                var status = definition is null
                    ? ThemeEntryStatus.Broken
                    : all.Length > 0 ? ThemeEntryStatus.Warnings : ThemeEntryStatus.Ok;
                var entry = new ThemeEntry(
                    id,
                    content?.Name ?? id,
                    ThemeSource.User,
                    file.Path,
                    status,
                    all,
                    definition);
                resolved[id] = entry;
                return entry;
            }

            if (content is null) return Finish([]);

            ThemeEntry BrokenExtends(ThemeDiagnosticCode code, IReadOnlyDictionary<string, object?> p) =>
                Finish([MakeDiagnostic(ThemeDiagnosticSeverity.Error, code, "extends", p)]);

            // Walk the extends chain first so cycles and depth errors are found before resolving parents.
            var chain = new List<string> { id };
            for (var next = content.Extends; next is not null;)
            {
                if (chain.Count > MaxExtends)
                    return BrokenExtends(ThemeDiagnosticCode.ExtendsTooDeep, Params(("max", MaxExtends)));
                if (chain.Contains(next, StringComparer.Ordinal))
                {
                    chain.Add(next);
                    return BrokenExtends(ThemeDiagnosticCode.ExtendsCycle, Params(("chain", string.Join(" → ", chain))));
                }
                if (builtinMap.ContainsKey(next)) break;
                chain.Add(next);
                next = parsedMap.TryGetValue(next, out var nextEntry) ? nextEntry.Parsed.Content?.Extends : null;
            }

            ThemeDefinition? parent;
            if (content.Extends is null)
            {
                if (content.Seeds.Mode is null)
                    return Finish([MakeDiagnostic(ThemeDiagnosticSeverity.Error, ThemeDiagnosticCode.MissingMode, "mode")]);
                parent = defaultBuiltin;
            }
            else
            {
                var parentName = content.Extends;
                if (builtinMap.TryGetValue(parentName, out var bParent))
                    parent = bParent;
                else if (parsedMap.ContainsKey(parentName))
                    parent = Resolve(parentName).Definition;
                else
                    parent = null;

                if (parent is null)
                {
                    var code = parsedMap.ContainsKey(parentName)
                        ? ThemeDiagnosticCode.BrokenParent
                        : ThemeDiagnosticCode.UnknownParent;
                    return BrokenExtends(code, Params(("parent", parentName)));
                }
            }

            var seeds = new ThemeSeeds(
                Mode: content.Seeds.Mode ?? parent.Seeds.Mode,
                Base: new NeutralBase(
                    Hue: content.Seeds.Base?.Hue ?? parent.Seeds.Base.Hue,
                    Chroma: content.Seeds.Base?.Chroma ?? parent.Seeds.Base.Chroma),
                Accent: content.Seeds.Accent ?? parent.Seeds.Accent,
                Highlight: content.Seeds.Highlight ?? parent.Seeds.Highlight,
                Contrast: content.Seeds.Contrast ?? parent.Seeds.Contrast);

            var mergedOverrides = new Dictionary<ColorTokenName, UiColor>(parent.Overrides);
            foreach (var (token, color) in content.Overrides)
                mergedOverrides[token] = color;

            var definition = new ThemeDefinition(
                id,
                content.Name ?? id,
                ThemeSource.User,
                seeds,
                mergedOverrides);

            return Finish(ContrastWarnings(definition), definition);
        }

        var result = ImmutableArray.CreateBuilder<ThemeEntry>(builtins.Count + fileList.Count);
        foreach (var b in builtins)
        {
            result.Add(new ThemeEntry(
                b.Id,
                b.Name,
                ThemeSource.Builtin,
                Path: null,
                ThemeEntryStatus.Ok,
                [],
                b));
        }

        fileList.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        foreach (var file in fileList)
            result.Add(Resolve(file.Id));

        return result.MoveToImmutable();
    }

    /// <summary>Emits canonical standalone TOML for <paramref name="definition"/>.</summary>
    public static string ThemeFileText(ThemeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var seeds = definition.Seeds;
        var doc = new JsonObject
        {
            ["name"] = definition.Name,
            ["mode"] = seeds.Mode == ThemeMode.Dark ? "dark" : "light",
            ["contrast"] = seeds.Contrast,
            ["accent"] = ColorMath.OklchText(seeds.Accent),
            ["highlight"] = ColorMath.OklchText(seeds.Highlight),
            ["base"] = new JsonObject
            {
                ["hue"] = seeds.Base.Hue,
                ["chroma"] = seeds.Base.Chroma,
            },
        };

        if (definition.Overrides.Count > 0)
        {
            var colors = new JsonObject();
            foreach (var (token, color) in definition.Overrides)
                colors[token.ToDotPath()] = ColorMath.ColorText(color);
            doc["colors"] = colors;
        }

        return TomlCodec.Emit(doc);
    }

    /// <summary>Formats a diagnostic using the localized <see cref="MessageCatalog"/>.</summary>
    public static string FormatDiagnostic(ThemeDiagnostic diagnostic, MessageCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        ArgumentNullException.ThrowIfNull(catalog);
        var text = catalog.Format("themeDiagnostics", diagnostic.Code.ToCodeString(), diagnostic.Params);
        return diagnostic.Path.Length == 0
            ? text
            : catalog.Format(I18nKeys.SettingsDiagnosticAt, ("path", diagnostic.Path), ("text", text));
    }

    /// <summary>Formats the first error diagnostic of <paramref name="entry"/>, or <see langword="null"/> if none.</summary>
    public static string? FormatFirstError(ThemeEntry entry, MessageCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(entry);
        foreach (var d in entry.Diagnostics)
        {
            if (d.Severity == ThemeDiagnosticSeverity.Error)
                return FormatDiagnostic(d, catalog);
        }
        return null;
    }

    private static List<ThemeDiagnostic> ContrastWarnings(ThemeDefinition definition)
    {
        var derived = ColorTokenDerivation.Derive(definition.Seeds, definition.Overrides);
        var warnings = new List<ThemeDiagnostic>();
        foreach (var check in derived.Contrast)
        {
            if (check.Pass) continue;
            var fgPath = check.Fg.ToDotPath();
            var bgPath = check.Bg.ToDotPath();
            var target = definition.Overrides.ContainsKey(check.Fg) ? fgPath : bgPath;
            var roundedRatio = Math.Round(check.Ratio * 100.0, MidpointRounding.AwayFromZero) / 100.0;
            warnings.Add(MakeDiagnostic(
                ThemeDiagnosticSeverity.Warning,
                ThemeDiagnosticCode.LowContrast,
                $"colors.{JsonQuote(target)}",
                Params(("fg", fgPath), ("bg", bgPath), ("ratio", roundedRatio), ("floor", check.Floor))));
        }
        return warnings;
    }

    private static ThemeDiagnostic MakeDiagnostic(
        ThemeDiagnosticSeverity severity,
        ThemeDiagnosticCode code,
        string path,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var p = parameters ?? EmptyParams;
        var message = EnglishMessage(code, p);
        return new ThemeDiagnostic(severity, code, path, p, message);
    }

    private static string EnglishMessage(ThemeDiagnosticCode code, IReadOnlyDictionary<string, object?> p) => code switch
    {
        ThemeDiagnosticCode.Syntax => $"The file isn't valid TOML at line {Fmt(p, "line")}, column {Fmt(p, "column")}: {Fmt(p, "detail")}",
        ThemeDiagnosticCode.InvalidId => "The file name isn't a theme id. Use lowercase letters, digits and hyphens, starting with a letter or digit.",
        ThemeDiagnosticCode.ReservedId => $"“{Fmt(p, "id")}” is a built-in theme. Rename the file and extend “{Fmt(p, "id")}”.",
        ThemeDiagnosticCode.MissingMode => "Set mode to \"dark\" or \"light\", or extend another theme.",
        ThemeDiagnosticCode.UnknownParent => $"There's no theme “{Fmt(p, "parent")}” to extend.",
        ThemeDiagnosticCode.BrokenParent => $"“{Fmt(p, "parent")}” has errors, so this theme can't extend it.",
        ThemeDiagnosticCode.ExtendsCycle => $"Themes extend each other in a cycle: {Fmt(p, "chain")}.",
        ThemeDiagnosticCode.ExtendsTooDeep => $"The extends chain is longer than {Fmt(p, "max")} themes.",
        ThemeDiagnosticCode.InvalidMode => "Must be \"dark\" or \"light\".",
        ThemeDiagnosticCode.WrongType => $"Must be a {Fmt(p, "expected")}.",
        ThemeDiagnosticCode.OutOfRange => $"Must be a number from {Fmt(p, "min")} to {Fmt(p, "max")}.",
        ThemeDiagnosticCode.InvalidColor => $"“{Fmt(p, "value")}” isn't a color. Use #rgb, #rrggbb, #rrggbbaa or oklch().",
        ThemeDiagnosticCode.UnknownKey => $"Unknown key “{Fmt(p, "key")}”, ignored.",
        ThemeDiagnosticCode.UnknownToken => $"Unknown color token “{Fmt(p, "token")}”, ignored.",
        ThemeDiagnosticCode.LowContrast => $"{Fmt(p, "fg")} on {Fmt(p, "bg")} is {Fmt(p, "ratio")}:1, below {Fmt(p, "floor")}:1.",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null),
    };

    private static string Fmt(IReadOnlyDictionary<string, object?> p, string key) =>
        p.TryGetValue(key, out var val) && val is not null
            ? val is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : val.ToString() ?? string.Empty
            : string.Empty;

    private static FrozenDictionary<string, object?> Params(params (string Key, object? Value)[] items)
    {
        var d = new Dictionary<string, object?>(items.Length, StringComparer.Ordinal);
        foreach (var (k, v) in items) d[k] = v;
        return d.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string QuoteKey(string key) => BareKeyRegex().IsMatch(key) ? key : JsonQuote(key);

    private static string JsonQuote(string text) => JsonUtil.ToCompactJson(JsonValue.Create(text));
}
