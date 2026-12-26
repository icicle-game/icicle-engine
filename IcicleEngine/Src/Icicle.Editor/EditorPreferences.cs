using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.I18n;
using Icicle.Editor.Themes;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

/// <summary>User-level preference TOML files stored under <c>&lt;configDir&gt;/editor/</c>.</summary>
public enum PreferenceFile
{
    Settings,
    Keymap,
    History,
    Layouts,
    Recent,
}

public static class PreferenceFileExtensions
{
    public static string ToFileName(this PreferenceFile file) => file switch
    {
        PreferenceFile.Settings => "settings.toml",
        PreferenceFile.Keymap => "keymap.toml",
        PreferenceFile.History => "history.toml",
        PreferenceFile.Layouts => "layouts.toml",
        PreferenceFile.Recent => "recent.toml",
        _ => throw new ArgumentOutOfRangeException(nameof(file), file, null),
    };
}

/// <summary>Persistence abstraction for user-level Editor TOML preference and theme files.</summary>
public interface IUserPreferenceStore
{
    /// <summary>Reads <paramref name="file"/>; an empty object when missing, a thrown parse error when malformed.</summary>
    Task<JsonObject> ReadSettingsAsync(PreferenceFile file = PreferenceFile.Settings);

    /// <summary>
    /// Re-reads <paramref name="file"/>, sets <c>[table].key</c> (or removes it when <paramref name="value"/>
    /// is <see langword="null"/>), and writes back; returns <see langword="false"/> when the file does not parse and
    /// throws when it cannot be written.
    /// </summary>
    Task<bool> WriteSettingAsync(string table, string key, JsonNode? value, PreferenceFile file = PreferenceFile.Settings);

    /// <summary>Replaces <paramref name="file"/>; throws when it cannot be written.</summary>
    Task WriteSettingsAsync(JsonObject doc, PreferenceFile file);
    Task<IReadOnlyList<UserThemeFile>> ListThemesAsync();
    Task<string> WriteThemeAsync(string id, string text);
    Task DeleteThemeAsync(string id);
    Action? Watch(Action listener) => null;
}

/// <summary><paramref name="inner"/> with <paramref name="save"/> in place of its single-setting write.</summary>
internal sealed class SavingPreferenceStore(
    IUserPreferenceStore inner,
    Func<string, string, JsonNode?, PreferenceFile, Task<bool>> save) : IUserPreferenceStore
{
    public Task<JsonObject> ReadSettingsAsync(PreferenceFile file = PreferenceFile.Settings) => inner.ReadSettingsAsync(file);
    public Task<bool> WriteSettingAsync(string table, string key, JsonNode? value, PreferenceFile file = PreferenceFile.Settings) =>
        save(table, key, value, file);
    public Task WriteSettingsAsync(JsonObject doc, PreferenceFile file) => inner.WriteSettingsAsync(doc, file);
    public Task<IReadOnlyList<UserThemeFile>> ListThemesAsync() => inner.ListThemesAsync();
    public Task<string> WriteThemeAsync(string id, string text) => inner.WriteThemeAsync(id, text);
    public Task DeleteThemeAsync(string id) => inner.DeleteThemeAsync(id);
    public Action? Watch(Action listener) => inner.Watch(listener);
}

/// <summary>Effective <c>[appearance]</c> preferences.</summary>
public sealed record AppearanceSettings(
    string Language,
    string Theme,
    Density Density,
    double UiScale,
    bool ReduceMotion);

/// <summary>Validated subset of stored <c>[appearance]</c> entries; invalid entries stay <see langword="null"/>.</summary>
public sealed record AppearancePatch(
    string? Language = null,
    string? Theme = null,
    Density? Density = null,
    double? UiScale = null,
    bool? ReduceMotion = null);

/// <summary>Defaults, validation, TOML editing helpers, and config-dir resolution for Editor preferences.</summary>
public static class EditorPreferences
{
    public static readonly ImmutableArray<Density> Densities = [Density.Default, Density.Compact];

    public static readonly ImmutableArray<double> UiScales = [0.75, 1.0, 1.25, 1.5, 1.75, 2.0];

    public static readonly AppearanceSettings DefaultAppearance = new(
        Language: EditorLocales.System,
        Theme: Icicle.UI.Tokens.Themes.DefaultThemeId,
        Density: Density.Default,
        UiScale: 1.0,
        ReduceMotion: false);

    /// <summary>Returns the <c>[appearance]</c> table of <paramref name="settings"/>, or an empty object.</summary>
    public static JsonObject GetAppearanceTable(JsonObject settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings["appearance"] is JsonObject table ? table : new JsonObject();
    }

    /// <summary>Extracts valid entries from <c>[appearance]</c>; invalid values are omitted.</summary>
    public static AppearancePatch ReadStoredAppearance(JsonObject settings)
    {
        var table = GetAppearanceTable(settings);
        string? language = null;
        if (JsonNodeHelpers.TryGetString(table["language"], out var lang) &&
            (lang == EditorLocales.System || EditorLocales.IsKnown(lang)))
        {
            language = lang;
        }

        string? theme = null;
        if (JsonNodeHelpers.TryGetString(table["theme"], out var themeId) &&
            UserThemeCodec.IsValidThemeId(themeId))
        {
            theme = themeId;
        }

        Density? density = null;
        if (JsonNodeHelpers.TryGetString(table["density"], out var densityText))
        {
            density = densityText switch
            {
                "default" => Density.Default,
                "compact" => Density.Compact,
                _ => null,
            };
        }

        double? uiScale = null;
        if (JsonNodeHelpers.TryGetDouble(table["uiScale"], out var scale) &&
            UiScales.Contains(scale))
        {
            uiScale = scale;
        }

        bool? reduceMotion = null;
        if (JsonNodeHelpers.TryGetBool(table["reduceMotion"], out var rm))
        {
            reduceMotion = rm;
        }

        return new AppearancePatch(language, theme, density, uiScale, reduceMotion);
    }

    /// <summary>Applies valid stored <c>[appearance]</c> overrides onto <see cref="DefaultAppearance"/>.</summary>
    public static AppearanceSettings ResolveAppearance(JsonObject settings)
    {
        var patch = ReadStoredAppearance(settings);
        return new AppearanceSettings(
            Language: patch.Language ?? DefaultAppearance.Language,
            Theme: patch.Theme ?? DefaultAppearance.Theme,
            Density: patch.Density ?? DefaultAppearance.Density,
            UiScale: patch.UiScale ?? DefaultAppearance.UiScale,
            ReduceMotion: patch.ReduceMotion ?? DefaultAppearance.ReduceMotion);
    }

    /// <summary>
    /// Updates <c>[table].key</c> inside existing TOML text (removing the key when <paramref name="value"/>
    /// is <see langword="null"/>). Returns <see langword="null"/> if <paramref name="existingToml"/> fails
    /// to parse so hand-edited files with syntax errors are never overwritten.
    /// </summary>
    public static string? UpdateSettingToml(string? existingToml, string table, string key, JsonNode? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(table);
        ArgumentException.ThrowIfNullOrEmpty(key);
        JsonObject doc;
        if (string.IsNullOrWhiteSpace(existingToml))
        {
            doc = new JsonObject();
        }
        else
        {
            try
            {
                doc = TomlCodec.Parse(existingToml);
            }
            catch (TomlSyntaxError)
            {
                return null;
            }
        }

        if (doc[table] is not JsonObject section)
        {
            if (value is null) return TomlCodec.Emit(doc);
            section = new JsonObject();
            doc[table] = section;
        }

        if (value is null)
        {
            section.Remove(key);
            if (section.Count == 0) doc.Remove(table);
        }
        else
        {
            section[key] = value.DeepClone();
        }

        return TomlCodec.Emit(doc);
    }

    /// <summary>Resolves the root user configuration directory (<c>ICICLE_CONFIG_DIR</c> or OS default).</summary>
    public static string ResolveConfigDirectory(
        Func<string, string?>? getEnvironmentVariable = null,
        string? homeDirectory = null)
    {
        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var overrideDir = env("ICICLE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return overrideDir;

        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var appData = env("APPDATA");
            return !string.IsNullOrWhiteSpace(appData)
                ? Path.Combine(appData, "icicle")
                : Path.Combine(home, "AppData", "Roaming", "icicle");
        }
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(home, "Library", "Application Support", "icicle");
        }
        var xdg = env("XDG_CONFIG_HOME");
        return !string.IsNullOrWhiteSpace(xdg)
            ? Path.Combine(xdg, "icicle")
            : Path.Combine(home, ".config", "icicle");
    }
}
