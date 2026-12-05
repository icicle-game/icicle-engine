using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.I18n;
using Icicle.Editor.Themes;
using Icicle.UI;

namespace Icicle.Editor.Commands;

/// <summary>Configuration for <see cref="Shortcuts"/>.</summary>
public sealed record ShortcutsOptions(
    EditorCommandRegistry Registry,
    Func<IReadOnlyDictionary<string, ContextValue>> ContextKeys,
    IUserPreferenceStore? Preferences = null,
    Func<string, string, JsonNode?, PreferenceFile, Task<bool>>? Save = null,
    Action<EditorToast>? Toast = null,
    Action<Func<MessageCatalog, string>>? Warn = null,
    Action? Rebuild = null,
    Func<EditorContextSnapshot>? ContextSnapshot = null);

/// <summary>
/// Effective keyboard shortcuts backed by <see cref="ShortcutManager"/>, bridging <see cref="UiSurface"/>
/// <see cref="UiKeyRouting"/> and optional custom save callbacks.
/// </summary>
public sealed class Shortcuts
{
    private readonly ShortcutManager _manager;

    public Shortcuts(ShortcutsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var store = options.Save is not null
            ? new SavingPreferenceStore(options.Preferences, options.Save)
            : options.Preferences;
        _manager = new ShortcutManager(
            options.Registry,
            options.ContextKeys,
            store,
            options.Toast,
            options.Warn,
            options.Rebuild,
            options.ContextSnapshot);
    }

    public ImmutableArray<string> KeysOf(EditorCommand command) => _manager.KeysOf(command);
    public bool IsRebound(string id) => _manager.IsRebound(id);
    public ImmutableArray<KeyBinding> EffectiveBindings() => _manager.EffectiveBindings();
    public Task LoadAsync() => _manager.LoadAsync();
    public void ApplyKeymapDoc(JsonObject doc) => _manager.ApplyKeymapDoc(doc);
    public bool Run(string chord, bool panelStage, bool repeat) => _manager.Run(chord, panelStage, repeat);
    public void Register() => _manager.RegisterCommands();

    /// <summary>Dispatches a raw <see cref="KeyInputEvent"/> through the specified stage.</summary>
    public bool DispatchKey(KeyInputEvent ev, bool panelStage)
    {
        ArgumentNullException.ThrowIfNull(ev);
        if (ev.Phase != KeyPhase.Down) return false;
        var chord = UiSurface.FormatChord(ev.Key, ev.Code, ev.Modifiers);
        var parsed = Keymap.ParseChord(chord);
        return parsed is not null && Run(parsed, panelStage, ev.Repeat);
    }

    /// <summary>Builds a <see cref="UiKeyRouting"/> hook for <see cref="UiSurface.KeyRouting"/>.</summary>
    public UiKeyRouting ToKeyRouting() => new(
        Panel: (_, chord, ev) => Run(chord, panelStage: true, ev.Repeat),
        Global: (chord, ev) => Run(chord, panelStage: false, ev.Repeat));

    private sealed class SavingPreferenceStore(
        IUserPreferenceStore? inner,
        Func<string, string, JsonNode?, PreferenceFile, Task<bool>> save) : IUserPreferenceStore
    {
        public Task<JsonObject> ReadSettingsAsync(PreferenceFile file = PreferenceFile.Settings) =>
            inner is not null ? inner.ReadSettingsAsync(file) : Task.FromResult(new JsonObject());

        public Task<bool> WriteSettingAsync(string table, string key, JsonNode? value, PreferenceFile file = PreferenceFile.Settings) =>
            save(table, key, value, file);

        public Task<bool> WriteSettingsAsync(JsonObject doc, PreferenceFile file) =>
            inner is not null ? inner.WriteSettingsAsync(doc, file) : Task.FromResult(true);

        public Task<IReadOnlyList<UserThemeFile>> ListThemesAsync() =>
            inner is not null ? inner.ListThemesAsync() : Task.FromResult<IReadOnlyList<UserThemeFile>>([]);

        public Task<string> WriteThemeAsync(string id, string text) =>
            inner is not null ? inner.WriteThemeAsync(id, text) : Task.FromResult(string.Empty);

        public Task DeleteThemeAsync(string id) =>
            inner is not null ? inner.DeleteThemeAsync(id) : Task.CompletedTask;
    }
}
