using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.UI;

namespace Icicle.Editor.Controls;

public sealed record PanelFilterOptions(
    string Panel,
    string Key,
    Func<MessageCatalog, string> Name,
    Func<UiSurface?> Surface,
    Action Rebuild,
    Action FocusList,
    Action? Clear = null);

/// <summary>Stateful search filter bar for a panel with focus promotion and Escape reset.</summary>
public sealed class PanelFilter
{
    private readonly PanelFilterOptions _options;
    private bool _awaited;

    public string Text { get; set; } = string.Empty;

    public PanelFilter(PanelFilterOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public UiNode Node(BuildContext ctx, UiStyle? style = null) =>
        EditorControls.FilterBox(ctx, new FilterBoxSpec(
            Key: _options.Key,
            Name: _options.Name(ctx.Messages),
            Value: Text,
            Style: style,
            AutoFocus: _awaited,
            OnFocus: () => _awaited = false,
            OnChange: value =>
            {
                Text = value;
                _options.Rebuild();
            },
            OnEscape: () =>
            {
                Text = string.Empty;
                _options.Clear?.Invoke();
                _options.Rebuild();
                _options.FocusList();
            }));

    /// <summary>Brings the owning panel forward and puts keyboard focus inside the filter input.</summary>
    public async Task FocusAsync(EditorCommandRegistry registry, CommandSource source)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var surf = _options.Surface();
        var focusedId = surf?.State.FocusedId;
        var focusedKey = focusedId is null ? null : surf?.Tree.FindLayout(focusedId)?.Node.Key;
        if (!string.Equals(focusedKey, _options.Key, StringComparison.Ordinal))
        {
            await registry.RunAsync($"panel.focus.{_options.Panel}", null, source, interactive: false);
            var after = _options.Surface();
            var box = after?.Tree.FindKey(_options.Key);
            if (box is not null) after!.Focus(box.Id);
            else _awaited = true;
        }
        _options.Rebuild();
    }
}
