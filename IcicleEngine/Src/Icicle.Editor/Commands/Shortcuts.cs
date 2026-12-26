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
    Action<EditorToast>? Toast = null,
    Action<Func<MessageCatalog, string>>? Warn = null,
    Action? Rebuild = null,
    Func<EditorContextSnapshot>? ContextSnapshot = null);

/// <summary>
/// Effective keyboard shortcuts backed by <see cref="ShortcutManager"/>, bridging <see cref="UiSurface"/>
/// <see cref="UiKeyRouting"/>.
/// </summary>
public sealed class Shortcuts
{
    private readonly ShortcutManager _manager;

    public Shortcuts(ShortcutsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _manager = new ShortcutManager(
            options.Registry,
            options.ContextKeys,
            options.Preferences,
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
}
