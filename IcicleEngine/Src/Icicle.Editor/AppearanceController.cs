using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Protocol;
using Icicle.Editor.Themes;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor;

public sealed record AppearanceOptions(
    Func<string, string, JsonNode?, PreferenceFile, Task<bool>> Save,
    Action<EditorToast> Toast,
    Action Changed,
    IUserPreferenceStore? Preferences = null,
    AppearancePatch? Overrides = null,
    string? SessionLocale = null,
    IReadOnlyList<string>? SystemLanguages = null);

/// <summary>
/// Manages Editor theme catalog, active theme fallback/diagnostics, density, UI scale,
/// reduceMotion, locale preference, persistence, and all <c>view.*</c> appearance commands.
/// </summary>
public sealed class AppearanceController
{
    private static readonly ThemeDefinition Glacier = UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!;
    private static readonly ImmutableArray<string> LanguageChoices = [EditorLocales.System, .. EditorLocales.Published];

    private readonly AppearanceOptions _options;
    private readonly string _systemLocale;
    private AppearanceSettings _current;
    private ImmutableArray<ThemeEntry> _themes;
    private ThemeDefinition _inUse = Glacier;
    private string? _toldTheme;
    private JsonObject? _stored;
    private string? _sessionLocale;

    public AppearanceSettings Current => _current;
    public string Locale => _sessionLocale ?? (_current.Language == EditorLocales.System ? _systemLocale : _current.Language);
    public ThemeDefinition Theme => _inUse;
    public ImmutableArray<ThemeEntry> Themes => _themes;

    public AppearanceController(AppearanceOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        var ov = options.Overrides;
        _current = new AppearanceSettings(
            Language: ov?.Language ?? EditorPreferences.DefaultAppearance.Language,
            Theme: ov?.Theme ?? EditorPreferences.DefaultAppearance.Theme,
            Density: ov?.Density ?? EditorPreferences.DefaultAppearance.Density,
            UiScale: ov?.UiScale ?? EditorPreferences.DefaultAppearance.UiScale,
            ReduceMotion: ov?.ReduceMotion ?? EditorPreferences.DefaultAppearance.ReduceMotion);
        _themes = UserThemeCodec.ResolveThemeCatalog([]);
        _sessionLocale = options.SessionLocale;
        _systemLocale = LocaleResolver.MatchLocale(options.SystemLanguages ?? []);
    }

    public ThemeEntry? Find(string id)
    {
        foreach (var entry in _themes)
        {
            if (string.Equals(entry.Id, id, StringComparison.Ordinal))
                return entry;
        }
        return null;
    }

    public IReadOnlyList<MenuCommand> Languages() =>
        LanguageChoices.Select(lang => new MenuCommand(
            Command: "view.language",
            Args: new JsonObject { ["language"] = lang },
            Key: lang,
            Label: LanguageLabel(lang),
            Checked: () => string.Equals(_current.Language, lang, StringComparison.Ordinal))).ToArray();

    public Func<MessageCatalog, string>? NewThemeReason(string id)
    {
        if (ValidateNewThemeId(id) is not null)
            return static m => m.Get(I18nKeys.CommandsThemeIdInvalid);
        if (Find(id) is not null)
            return m => m.Format(I18nKeys.CommandsThemeExists, ("id", id));
        return null;
    }

    public async Task LoadAsync(JsonObject? settings = null)
    {
        await ReadThemesAsync();
        var patch = new AppearancePatch();
        if (settings is not null)
        {
            var first = _stored is null;
            var before = _stored ?? new JsonObject();
            var table = EditorPreferences.GetAppearanceTable(settings);
            var valid = EditorPreferences.ReadStoredAppearance(settings);
            _stored = (JsonObject)table.DeepClone();
            var ov = _options.Overrides;

            bool ChangedKey(string key, bool hasOverride) =>
                !JsonNode.DeepEquals(table[key], before[key]) && !(first && hasOverride);

            string? nextLang = null;
            if (ChangedKey("language", ov?.Language is not null))
            {
                if (!first) _sessionLocale = null;
                var rawLang = table["language"];
                if (rawLang is not null && valid.Language is null)
                {
                    var text = JsonNodeHelpers.TryGetString(rawLang, out var ls) ? ls : JsonUtil.ToCompactJson(rawLang);
                    _options.Toast(new EditorToast(
                        ToastKind.Warning,
                        m => m.Format(I18nKeys.SettingsUnknownLanguage, ("value", text))));
                }
                nextLang = valid.Language ?? EditorPreferences.DefaultAppearance.Language;
            }

            patch = new AppearancePatch(
                Language: nextLang,
                Theme: ChangedKey("theme", ov?.Theme is not null)
                    ? valid.Theme ?? EditorPreferences.DefaultAppearance.Theme
                    : null,
                Density: ChangedKey("density", ov?.Density is not null)
                    ? valid.Density ?? EditorPreferences.DefaultAppearance.Density
                    : null,
                UiScale: ChangedKey("uiScale", ov?.UiScale is not null)
                    ? valid.UiScale ?? EditorPreferences.DefaultAppearance.UiScale
                    : null,
                ReduceMotion: ChangedKey("reduceMotion", ov?.ReduceMotion is not null)
                    ? valid.ReduceMotion ?? EditorPreferences.DefaultAppearance.ReduceMotion
                    : null);
        }
        Apply(patch);
    }

    public (EditorLocaleState Locale, EditorThemeState Theme) State() => (
        new EditorLocaleState(Locale, _current.Language, EditorLocales.Published),
        new EditorThemeState(
            Active: _inUse.Id,
            Density: _current.Density == Density.Compact ? "compact" : "default",
            UiScale: _current.UiScale,
            ReduceMotion: _current.ReduceMotion,
            Available: [.. _themes.Select(EditorThemes.AvailableTheme)]));

    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);

        commands.Register(new EditorCommand(
            Id: "view.theme",
            Title: static m => m.Get(I18nKeys.CommandsViewTheme),
            Run: async (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var theme = obj["theme"]!.GetValue<string>();
                var persist = !JsonNodeHelpers.TryGetBool(obj["persist"], out var p) || p;
                var name = Find(theme)?.Name ?? theme;
                ctx.Status(m => m.Format(I18nKeys.CommandsThemeReceipt, ("name", name)));
                await SetAsync(new AppearancePatch(Theme: theme), persist);
                return null;
            })
        {
            Icon = IconName.Theme,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["theme"] = JsonSchemaValidator.StringSchema(),
                    ["persist"] = JsonSchemaValidator.BoolSchema(),
                },
                required: ["theme"]),
            CustomArgsValidator = CommandArgs.CheckedProperty("theme", NotUsableReason),
            Ask = async ctx =>
            {
                var before = _current.Theme;
                var items = _themes.Select(entry =>
                {
                    var err = entry.Definition is null ? EditorThemes.FirstError(entry) : null;
                    return new QuickPickItem<string>(
                        Id: entry.Id,
                        Value: entry.Id,
                        Label: _ => entry.Name,
                        DisabledReason: entry.Definition is null ? static m => m.Get(I18nKeys.CommandsThemeUnusable) : null,
                        Tooltip: err);
                }).ToArray();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsSearchThemes),
                    Items: items,
                    ActiveId: _current.Theme,
                    OnActive: id => EditorAsync.Track(SetAsync(new AppearancePatch(Theme: id), persist: false), "appearance.preview_theme"),
                    OnCancel: () => EditorAsync.Track(SetAsync(new AppearancePatch(Theme: before), persist: false), "appearance.cancel_theme")));
                return picked && value is not null
                    ? (true, new JsonObject { ["theme"] = value })
                    : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "view.new-theme",
            Title: static m => m.Get(I18nKeys.CommandsViewNewTheme),
            Run: async (_, args) =>
            {
                var obj = (JsonObject)args!;
                var id = obj["id"]!.GetValue<string>();
                var from = JsonNodeHelpers.TryGetString(obj["from"], out var f) ? f : null;
                if (Find(id) is not null)
                    throw new InvalidOperationException($"The Theme \"{id}\" already exists; view.save-theme changes it.");
                var source = Find(from ?? _inUse.Id)?.Definition ?? _inUse;
                var path = await WriteThemeAsync(id, UserThemeCodec.ThemeFileText(source with { Name = id }));
                await SetAsync(new AppearancePatch(Theme: id));
                return new JsonObject { ["path"] = path };
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["id"] = JsonSchemaValidator.StringSchema(),
                    ["from"] = JsonSchemaValidator.StringSchema(),
                },
                required: ["id"]),
            CustomArgsValidator = args =>
                CommandArgs.CheckedProperty("id", ValidateNewThemeId)(args) ??
                CommandArgs.CheckedProperty("from", NotUsableReason, optional: true)(args),
            Ask = async ctx =>
            {
                var id = await ctx.InputBoxAsync(new InputBoxSpec(
                    Placeholder: static m => m.Get(I18nKeys.CommandsNewThemeId),
                    Validate: NewThemeReason));
                return id is not null ? (true, new JsonObject { ["id"] = id }) : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "view.save-theme",
            Title: static m => m.Get(I18nKeys.CommandsViewSaveTheme),
            Run: async (_, args) =>
            {
                var obj = (JsonObject)args!;
                var id = obj["id"]!.GetValue<string>();
                var store = RequireStore();
                var existing = (await store.ListThemesAsync()).FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.Ordinal));
                var doc = new JsonObject();
                if (existing is not null)
                {
                    try { doc = TomlCodec.Parse(existing.Text); }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException($"{existing.Path} does not parse, so it is left as it is: {ex.Message}", ex);
                    }
                }
                foreach (var (key, val) in obj)
                {
                    if (key == "id") continue;
                    if (val is not null) doc[key] = val.DeepClone();
                }
                if (doc["colors"] is JsonObject colors && colors.Count == 0)
                    doc.Remove("colors");
                var path = await WriteThemeAsync(id, TomlCodec.Emit(doc));
                var saved = Find(id);
                var diagsArr = new JsonArray();
                if (saved is not null)
                {
                    foreach (var d in EditorThemes.ProjectDiagnostics(saved.Diagnostics))
                        diagsArr.Add((JsonNode)d.ToJson());
                }
                var statusStr = saved?.Status switch
                {
                    ThemeEntryStatus.Ok => "ok",
                    ThemeEntryStatus.Warnings => "warnings",
                    _ => "broken",
                };
                return new JsonObject
                {
                    ["path"] = path,
                    ["status"] = statusStr,
                    ["diagnostics"] = diagsArr,
                };
            })
        {
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["id"] = JsonSchemaValidator.StringSchema(),
                    ["name"] = JsonSchemaValidator.StringSchema(),
                    ["mode"] = JsonSchemaValidator.EnumSchema("dark", "light"),
                    ["base"] = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                    {
                        ["hue"] = JsonSchemaValidator.NumberSchema(),
                        ["chroma"] = JsonSchemaValidator.NumberSchema(),
                    }),
                    ["accent"] = JsonSchemaValidator.StringSchema(),
                    ["highlight"] = JsonSchemaValidator.StringSchema(),
                    ["contrast"] = JsonSchemaValidator.NumberSchema(),
                    ["colors"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = JsonSchemaValidator.StringSchema() },
                },
                required: ["id"]),
            CustomArgsValidator = CommandArgs.CheckedProperty("id", ValidateNewThemeId),
        });

        commands.Register(new EditorCommand(
            Id: "view.edit-theme",
            Title: static m => m.Get(I18nKeys.CommandsViewEditTheme),
            Run: async (_, args) =>
            {
                if (args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["theme"], out var theme) &&
                    !string.Equals(theme, _inUse.Id, StringComparison.Ordinal))
                {
                    await SetAsync(new AppearancePatch(Theme: theme));
                }
                var opened = await commands.RunAsync("panel.focus.theme-editor", null, CommandSource.Button, interactive: false);
                if (!opened.Ok) throw new InvalidOperationException(opened.Message);
                return null;
            })
        {
            Icon = IconName.ThemeEditor,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["theme"] = JsonSchemaValidator.StringSchema(),
            }),
            CustomArgsValidator = CommandArgs.CheckedProperty("theme", NotUsableReason, optional: true),
        });

        commands.Register(new EditorCommand(
            Id: "view.delete-theme",
            Title: static m => m.Get(I18nKeys.CommandsViewDeleteTheme),
            Run: async (_, args) =>
            {
                var id = ((JsonObject)args!)["id"]!.GetValue<string>();
                if (string.Equals(_current.Theme, id, StringComparison.Ordinal))
                    await SetAsync(new AppearancePatch(Theme: UiThemes.DefaultThemeId));
                await RequireStore().DeleteThemeAsync(id);
                await ReadThemesAsync();
                Apply(new AppearancePatch());
                return null;
            })
        {
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject> { ["id"] = JsonSchemaValidator.StringSchema() },
                required: ["id"]),
            CustomArgsValidator = CommandArgs.CheckedProperty("id", UserThemeReason),
        });

        commands.Register(new EditorCommand(
            Id: "view.language",
            Title: static m => m.Get(I18nKeys.CommandsViewLanguage),
            Run: async (_, args) =>
            {
                var obj = (JsonObject)args!;
                var lang = obj["language"]!.GetValue<string>();
                var persist = !JsonNodeHelpers.TryGetBool(obj["persist"], out var p) || p;
                _sessionLocale = null;
                await SetAsync(new AppearancePatch(Language: lang), persist);
                return null;
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["language"] = JsonSchemaValidator.EnumSchema([.. LanguageChoices]),
                    ["persist"] = JsonSchemaValidator.BoolSchema(),
                },
                required: ["language"]),
            Ask = async ctx =>
            {
                var items = LanguageChoices.Select(lang => new QuickPickItem<string>(
                    Id: lang,
                    Value: lang,
                    Label: LanguageLabel(lang))).ToArray();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsSearchLanguages),
                    Items: items,
                    ActiveId: _current.Language));
                return picked && value is not null
                    ? (true, new JsonObject { ["language"] = value })
                    : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "view.density",
            Title: static m => m.Get(I18nKeys.CommandsViewDensity),
            Run: async (_, args) =>
            {
                Density next;
                if (args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["density"], out var d))
                    next = d == "compact" ? Density.Compact : Density.Default;
                else
                    next = _current.Density == Density.Default ? Density.Compact : Density.Default;
                await SetAsync(new AppearancePatch(Density: next));
                return null;
            })
        {
            Checked = _ => _current.Density == Density.Compact,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["density"] = JsonSchemaValidator.EnumSchema("default", "compact"),
            }),
        });

        var scaleEnum = new JsonArray();
        foreach (var s in EditorPreferences.UiScales) scaleEnum.Add((JsonNode?)JsonValue.Create(s));
        commands.Register(new EditorCommand(
            Id: "view.ui-scale",
            Title: static m => m.Get(I18nKeys.CommandsViewUiScale),
            Run: async (_, args) =>
            {
                JsonNodeHelpers.TryGetDouble(((JsonObject)args!)["scale"], out var scale);
                await SetAsync(new AppearancePatch(UiScale: scale));
                return null;
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject> { ["scale"] = new() { ["enum"] = scaleEnum } },
                required: ["scale"]),
            Ask = async ctx =>
            {
                var items = EditorPreferences.UiScales.Select(s => new QuickPickItem<double>(
                    Id: s.ToString(CultureInfo.InvariantCulture),
                    Value: s,
                    Label: m => m.Format(I18nKeys.ShellUiScale, ("ratio", s)))).ToArray();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<double>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsSearchUiScales),
                    Items: items,
                    ActiveId: _current.UiScale.ToString(CultureInfo.InvariantCulture)));
                return picked ? (true, new JsonObject { ["scale"] = value }) : (false, null);
            },
        });

        void RegisterZoom(string id, string titleKey, Func<double?> next, string reasonKey) =>
            commands.Register(new EditorCommand(
                Id: id,
                Title: m => m.Get("commands", titleKey),
                Run: async (_, _) =>
                {
                    if (next() is { } target) await SetAsync(new AppearancePatch(UiScale: target));
                    return null;
                })
            {
                Enabled = _ => next() is null ? m => m.Get("commands", reasonKey) : null,
            });

        RegisterZoom(
            "view.zoom-in",
            "viewZoomIn",
            () =>
            {
                foreach (var s in EditorPreferences.UiScales)
                {
                    if (s > _current.UiScale) return s;
                }
                return null;
            },
            "requiresSmallerUi");

        RegisterZoom(
            "view.zoom-out",
            "viewZoomOut",
            () =>
            {
                for (var i = EditorPreferences.UiScales.Length - 1; i >= 0; i--)
                {
                    if (EditorPreferences.UiScales[i] < _current.UiScale) return EditorPreferences.UiScales[i];
                }
                return null;
            },
            "requiresLargerUi");

        commands.Register(new EditorCommand(
            Id: "view.zoom-reset",
            Title: static m => m.Get(I18nKeys.CommandsViewZoomReset),
            Run: async (_, _) =>
            {
                await SetAsync(new AppearancePatch(UiScale: 1.0));
                return null;
            }));

        commands.Register(new EditorCommand(
            Id: "view.reduce-motion",
            Title: static m => m.Get(I18nKeys.CommandsViewReduceMotion),
            Run: async (_, args) =>
            {
                var next = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["enabled"], out var en)
                    ? en
                    : !_current.ReduceMotion;
                await SetAsync(new AppearancePatch(ReduceMotion: next));
                return null;
            })
        {
            Checked = _ => _current.ReduceMotion,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["enabled"] = JsonSchemaValidator.BoolSchema(),
            }),
        });
    }

    private void PickTheme()
    {
        var wanted = _current.Theme;
        var entry = Find(wanted);
        if (entry?.Definition is { } def)
        {
            _inUse = def;
            _toldTheme = null;
            return;
        }
        if (entry is null && string.Equals(_inUse.Id, wanted, StringComparison.Ordinal))
            _inUse = Glacier;
        if (string.Equals(_toldTheme, wanted, StringComparison.Ordinal))
            return;
        _toldTheme = wanted;
        _options.Toast(EditorThemes.ThemeToast(wanted, entry, entry is not null && string.Equals(_inUse.Id, wanted, StringComparison.Ordinal)));
    }

    private void Apply(AppearancePatch change)
    {
        _current = new AppearanceSettings(
            Language: change.Language ?? _current.Language,
            Theme: change.Theme ?? _current.Theme,
            Density: change.Density ?? _current.Density,
            UiScale: change.UiScale ?? _current.UiScale,
            ReduceMotion: change.ReduceMotion ?? _current.ReduceMotion);
        PickTheme();
        _options.Changed();
    }

    private async Task SetAsync(AppearancePatch change, bool persist = true)
    {
        Apply(change);
        if (!persist) return;
        _stored ??= new JsonObject();
        async Task Write(string key, JsonNode val)
        {
            if (await _options.Save("appearance", key, val, PreferenceFile.Settings))
                _stored[key] = val.DeepClone();
        }
        if (change.Language is not null) await Write("language", JsonValue.Create(change.Language)!);
        if (change.Theme is not null) await Write("theme", JsonValue.Create(change.Theme)!);
        if (change.Density is { } d) await Write("density", JsonValue.Create(d == Density.Compact ? "compact" : "default")!);
        if (change.UiScale is { } s) await Write("uiScale", JsonValue.Create(s)!);
        if (change.ReduceMotion is { } rm) await Write("reduceMotion", JsonValue.Create(rm)!);
    }

    private async Task ReadThemesAsync()
    {
        IReadOnlyList<UserThemeFile> userFiles;
        try
        {
            userFiles = _options.Preferences is not null
                ? await _options.Preferences.ListThemesAsync()
                : [];
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpectedParseOrIo("appearance.list_themes", ex);
            userFiles = [];
        }
        _themes = UserThemeCodec.ResolveThemeCatalog(userFiles);
    }

    private async Task<string> WriteThemeAsync(string id, string text)
    {
        var path = await RequireStore().WriteThemeAsync(id, text);
        await ReadThemesAsync();
        Apply(new AppearancePatch());
        return path;
    }

    private IUserPreferenceStore RequireStore() =>
        _options.Preferences ?? throw new InvalidOperationException("This Editor has no user config directory to keep Themes in.");

    private static string? ValidateNewThemeId(string id) =>
        UserThemeCodec.IsValidThemeId(id) && UiThemes.BuiltinTheme(id) is null
            ? null
            : $"must be lowercase letters, digits and hyphens, and not a built-in Theme id, not \"{id}\"";

    private string? NotUsableReason(string id)
    {
        var entry = Find(id);
        if (entry?.Definition is not null) return null;
        var error = entry?.Diagnostics.FirstOrDefault(static d => d.Severity == ThemeDiagnosticSeverity.Error);
        if (error is null) return $"must be a Theme id that editor.state lists, not \"{id}\"";
        var at = error.Path.Length == 0 ? string.Empty : $"{error.Path}: ";
        return $"is the Theme \"{id}\", which does not load: {at}{error.Message}";
    }

    private string? UserThemeReason(string id) =>
        _themes.Any(e => e.Source == ThemeSource.User && string.Equals(e.Id, id, StringComparison.Ordinal))
            ? null
            : $"must be the id of a user Theme, not \"{id}\"";

    private Func<MessageCatalog, string> LanguageLabel(string language)
    {
        var sysName = EditorLocales.LanguageNames.TryGetValue(_systemLocale, out var n) ? n : _systemLocale;
        return language == EditorLocales.System
            ? m => m.Format(I18nKeys.SettingsLanguageSystem, ("name", sysName))
            : _ => EditorLocales.LanguageNames.TryGetValue(language, out var ln) ? ln : language;
    }
}
