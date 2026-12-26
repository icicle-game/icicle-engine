using System.Collections.Immutable;
using System.Globalization;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Palette;

public enum PalettePrefix
{
    Asset,
    Entity,
}

public interface IPaletteHost
{
    EditorCommandRegistry Registry { get; }
    ImmutableArray<string> KeysOf(EditorCommand command);
    IReadOnlyList<string> Recent();
    void Run(string commandId);
    void Rebuild();
    void Reveal(int index);
    double? WidthOf(string nodeId);
    void Focus(string nodeId);
    IReadOnlyList<QuickPickItem<Action>> Prefixed(PalettePrefix prefix);
}

/// <summary>
/// Unified overlay controller for the Command Palette (ranked via <see cref="CommandPaletteRanker"/>),
/// <see cref="QuickPickSpec{T}"/> pickers, and validated <see cref="InputBoxSpec"/> prompts.
/// </summary>
public sealed class CommandPalette
{
    public const string PaletteList = "shell/palette/box/list";
    public const string PaletteInput = "shell/palette/box/input/field";
    public const int MaxRows = 12;
    public const int PageStep = 11;
    private const double AnchoredMinWidth = 320.0;

    private abstract record OpenMode;
    private sealed record PaletteMode : OpenMode;
    private sealed record QuickPickMode(
        Func<MessageCatalog, string> Placeholder,
        IReadOnlyList<QuickPickItem<object?>> Items,
        string? ActiveId,
        string? Anchor,
        Action<object?>? OnActive,
        Action? OnCancel,
        Func<string, Task<QuickPickItem<object?>?>>? Resolve,
        Action<(bool Picked, object? Value)> Answer) : OpenMode;
    private sealed record InputMode(InputBoxSpec Spec, Action<string?> Answer) : OpenMode;

    private abstract record Row;
    private sealed record GroupRow(string Title) : Row;
    private sealed record SeparatorRow : Row;
    private sealed record ItemRow(
        string Id,
        string Label,
        string Name,
        ImmutableArray<int> Positions,
        IconName? Icon,
        string? Keys,
        string? Disabled,
        string? Tooltip,
        object? Value,
        string? PrefixToken = null) : Row;

    private readonly IPaletteHost _host;
    private OpenMode? _open;
    private IReadOnlyDictionary<string, ContextValue>? _keys;
    private string _query = string.Empty;
    private string? _highlight;
    private Func<MessageCatalog, string>? _error;
    // The item a Quick Pick resolved the query to.
    private QuickPickItem<object?>? _resolved;
    private IReadOnlyList<Row> _shown = [];

    public CommandPalette(IPaletteHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public string? Popup => _open switch
    {
        null => null,
        PaletteMode => "palette",
        _ => "quick-pick",
    };

    public IReadOnlyDictionary<string, ContextValue>? Keys => _keys;
    public string Query => _query;
    public string? Highlight => _highlight;

    public void Open(string query, IReadOnlyDictionary<string, ContextValue> keys)
    {
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        Show(new PaletteMode(), query ?? string.Empty);
    }

    public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var tcs = new TaskCompletionSource<(bool, T?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Show(new QuickPickMode(
            spec.Placeholder,
            [.. spec.Items.Select(static i => i.With<object?>(i.Value))],
            spec.ActiveId,
            spec.Anchor,
            spec.OnActive is null ? null : v => spec.OnActive((T)v!),
            spec.OnCancel,
            spec.Resolve is not { } resolve ? null : async text => await resolve(text) is { } found ? found.With<object?>(found.Value) : null,
            ans => tcs.TrySetResult(ans.Picked ? (true, (T?)ans.Value) : (false, default))), string.Empty);
        return tcs.Task;
    }

    public Task<string?> InputBoxAsync(InputBoxSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Show(new InputMode(spec, v => tcs.TrySetResult(v)), spec.Value ?? string.Empty);
        return tcs.Task;
    }

    public void Dismiss()
    {
        Cancel();
        Close();
    }

    public UiNode? Node(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (_open is null) return null;

        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var current = _open;
        _shown = BuildRows(msg);
        var items = CurrentItems();
        if (!items.Any(i => string.Equals(i.Id, _highlight, StringComparison.Ordinal)))
        {
            var activeId = current is QuickPickMode qp && _query.Length == 0 ? qp.ActiveId : null;
            _highlight = (items.FirstOrDefault(i => string.Equals(i.Id, activeId, StringComparison.Ordinal)) ?? items.FirstOrDefault())?.Id;
        }

        var rowHeight = t.Component.Palette.Row;
        UiNode BuildRow(int index)
        {
            var r = _shown[index];
            if (r is SeparatorRow)
            {
                return new UiNode
                {
                    Key = string.Create(CultureInfo.InvariantCulture, $"separator:{index}"),
                    Role = UiRole.Separator,
                    Style = new UiStyle { JustifyContent = JustifyContent.Center, Padding = Edges.Symmetric(0, t.Space[3]) },
                    Children = [new UiNode { Key = "rule", Style = new UiStyle { Height = t.Stroke.Hairline, Background = t.Color.Border.Subtle } }],
                };
            }
            if (r is GroupRow gr)
            {
                return new UiNode
                {
                    Key = string.Create(CultureInfo.InvariantCulture, $"group:{index}"),
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Padding = Edges.Symmetric(0, t.Space[3]) },
                    Children = [PlainTextNode(t.Type.Caption, gr.Title, t.Color.Text.Tertiary)],
                };
            }

            var item = (ItemRow)r;
            var disabled = item.Disabled is not null;
            var isOn = string.Equals(item.Id, _highlight, StringComparison.Ordinal);
            var right = item.Disabled ?? item.Keys;
            var kids = new List<UiNode>(3)
            {
                new()
                {
                    Key = "icon",
                    Style = new UiStyle { Width = t.Size.Icon, Height = t.Size.Icon, FlexShrink = 0 },
                    Children = item.Icon is { } ic
                        ? [EditorControls.IconNode(null, ic, t.Size.Icon, new UiStyle { Color = disabled ? t.Color.Text.Disabled : t.Color.Text.Secondary })]
                        : null,
                },
                new()
                {
                    Key = "label",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, FlexGrow = 1, FlexShrink = 1, MinWidth = 0, Overflow = OverflowMode.Clip },
                    Children = LabelRuns(t, item, disabled),
                },
            };
            if (right is not null)
            {
                kids.Add(new UiNode
                {
                    Key = "keys",
                    Text = new UiText(right, EditorControls.TextStyleOf(t.Type.Caption), MaxLines: 1, Overflow: TextOverflow.EllipsisMiddle),
                    Style = new UiStyle
                    {
                        Color = t.Color.Text.Tertiary,
                        FlexShrink = 1,
                        MinWidth = 0,
                        MaxWidth = DimensionValue.Percent(60),
                    },
                });
            }

            return new UiNode
            {
                Key = item.Id,
                Role = UiRole.ListItem,
                Name = item.Name,
                Focusable = false,
                States = new UiStates { Selected = isOn, Disabled = disabled ? true : null },
                Tooltip = item.Tooltip is not null ? new UiTooltip(item.Label, Description: item.Tooltip, Reason: item.Disabled) : null,
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = t.Space[2],
                    Margin = Edges.Symmetric(0, t.Space[1]),
                    Padding = Edges.Symmetric(0, t.Space[2]),
                    Radius = t.Radius.Sm,
                    Background = isOn ? t.Color.State.Press : null,
                },
                OnPointerMove = _ => HighlightItem(item, reveal: false),
                OnClick = _ => Pick(item),
                Children = kids,
            };
        }

        var placeholder = current switch
        {
            PaletteMode => msg.Get(I18nKeys.ShellSearchCommands),
            QuickPickMode qp => qp.Placeholder(msg),
            InputMode inp => inp.Spec.Placeholder(msg),
            _ => string.Empty,
        };
        var why = current is InputMode ? _error?.Invoke(msg) : null;
        var divider = new UiBorder(new Sides(t.Stroke.Hairline, 0, 0, 0), t.Color.Border.Subtle);

        var below = new List<UiNode>(1);
        if (why is not null)
        {
            below.Add(new UiNode
            {
                Key = "error",
                Text = new UiText(why, EditorControls.TextStyleOf(t.Type.Caption)),
                Style = new UiStyle
                {
                    Color = t.Color.Status.Danger,
                    Padding = new Edges(0, t.Space[3], t.Space[2], t.Space[3]),
                },
            });
        }
        else if (current is not InputMode && _shown.Count > 0)
        {
            below.Add(UiTree.VirtualList(
                key: "list",
                count: _shown.Count,
                rowHeight: rowHeight,
                row: BuildRow,
                style: new UiStyle
                {
                    MaxHeight = rowHeight * MaxRows + t.Space[2],
                    Padding = Edges.Symmetric(t.Space[1], 0),
                    Border = divider,
                }));
        }
        else if (current is not InputMode)
        {
            var emptyText = msg.Get(current is PaletteMode ? I18nKeys.PaletteNoMatchingCommands : I18nKeys.PaletteNoMatchingItems);
            below.Add(new UiNode
            {
                Key = "empty",
                Text = new UiText(emptyText, EditorControls.TextStyleOf(t.Type.Body)),
                Style = new UiStyle
                {
                    Color = t.Color.Text.Tertiary,
                    Padding = Edges.Symmetric(t.Space[2], t.Space[3]),
                    Border = divider,
                },
            });
        }

        var boxKids = new List<UiNode>(2)
        {
            new()
            {
                Key = "input",
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = t.Space[2],
                    Height = t.Component.Palette.Input,
                    Padding = Edges.Symmetric(0, t.Space[3]),
                    FlexShrink = 0,
                },
                Children =
                [
                    EditorControls.IconNode(null, IconName.Search, t.Size.Icon, new UiStyle { Color = t.Color.Text.Tertiary }),
                    new UiNode
                    {
                        Key = "field",
                        Role = UiRole.Textbox,
                        Name = placeholder,
                        AutoFocus = true,
                        TextInput = new UiTextInput
                        {
                            Value = _query,
                            Placeholder = placeholder,
                            Style = EditorControls.TextStyleOf(t.Type.Heading),
                            SelectionColor = t.Color.Selection.Focused,
                            OnChange = value =>
                            {
                                _query = value;
                                _highlight = null;
                                if (_open is InputMode im) _error = im.Spec.Validate?.Invoke(value);
                                _resolved = null;
                                if (_open is QuickPickMode { Resolve: not null } asked) EditorAsync.Track(ResolveAsync(asked, value), "palette.resolve");
                                _host.Reveal(0);
                                _host.Rebuild();
                            },
                            OnSubmit = Submit,
                        },
                        Style = new UiStyle
                        {
                            FlexGrow = 1,
                            Height = t.Type.Heading.LineHeight,
                            Color = t.Color.Text.Primary,
                        },
                    },
                ],
            },
        };
        boxKids.AddRange(below);

        var anchor = current is QuickPickMode qpMode ? qpMode.Anchor : null;
        var boxStyle = new UiStyle
        {
            Width = anchor is null
                ? DimensionValue.Percent(62)
                : Math.Max(_host.WidthOf(anchor) ?? 0.0, AnchoredMinWidth),
            MaxWidth = anchor is null ? 600.0 : null,
            FlexDirection = FlexDirection.Column,
            Overflow = OverflowMode.Clip,
            Background = t.Color.Surface.Overlay,
            Radius = t.Radius.Lg,
            Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
            Shadows = t.ElevationShadows(ElevationLevel.High),
        };

        var box = new UiNode
        {
            Key = "box",
            Role = UiRole.Dialog,
            Name = placeholder,
            Style = boxStyle,
            OnKeyDown = HandleKeyDown,
            Children = boxKids,
        };

        if (anchor is null)
        {
            return new UiNode
            {
                Key = "palette",
                Portal = new UiPortal(UiLayer.Overlay, OnDismiss: _ => Dismiss()),
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 0,
                    Top = t.Size.Header + t.Space[2],
                    Width = DimensionValue.Percent(100),
                    FlexDirection = FlexDirection.Column,
                    AlignItems = AlignItems.Center,
                },
                Children = [box],
            };
        }

        return new UiNode
        {
            Key = "palette",
            Portal = new UiPortal(
                UiLayer.Overlay,
                Anchor: new UiPortalAnchor(anchor, UiPlacement.BottomStart, Offset: t.Space[1]),
                OnDismiss: _ => Dismiss()),
            Children = [box],
        };
    }

    private void Cancel()
    {
        var was = _open;
        _open = null;
        if (was is QuickPickMode qp)
        {
            qp.OnCancel?.Invoke();
            qp.Answer((false, null));
        }
        else if (was is InputMode im)
        {
            im.Answer(null);
        }
    }

    private void Show(OpenMode next, string typed)
    {
        Cancel();
        _open = next;
        _query = typed;
        _highlight = null;
        _error = null;
        _resolved = null;
        _host.Focus(PaletteInput);
        _host.Rebuild();
    }

    private async Task ResolveAsync(QuickPickMode asked, string typed)
    {
        var found = await asked.Resolve!(typed);
        if (found is null || !ReferenceEquals(_open, asked) || !string.Equals(_query, typed, StringComparison.Ordinal)) return;
        _resolved = found;
        _host.Rebuild();
    }

    private void Close()
    {
        _open = null;
        _keys = null;
        _host.Rebuild();
    }

    private List<ItemRow> CurrentItems()
    {
        var list = new List<ItemRow>();
        foreach (var r in _shown)
        {
            if (r is ItemRow ir) list.Add(ir);
        }
        return list;
    }

    private void HighlightItem(ItemRow item, bool reveal)
    {
        if (string.Equals(item.Id, _highlight, StringComparison.Ordinal)) return;
        _highlight = item.Id;
        if (_open is QuickPickMode qp && item.Disabled is null)
            qp.OnActive?.Invoke(item.Value);
        if (reveal)
        {
            for (var i = 0; i < _shown.Count; i++)
            {
                if (ReferenceEquals(_shown[i], item))
                {
                    _host.Reveal(i);
                    break;
                }
            }
        }
        _host.Rebuild();
    }

    private void Move(int by, bool wrap)
    {
        var list = CurrentItems();
        if (list.Count == 0) return;
        var at = list.FindIndex(i => string.Equals(i.Id, _highlight, StringComparison.Ordinal));
        var next = wrap
            ? ((at + by) % list.Count + list.Count) % list.Count
            : Math.Clamp(at + by, 0, list.Count - 1);
        HighlightItem(list[next], reveal: true);
    }

    private void Pick(ItemRow item)
    {
        if (item.Disabled is not null || _open is null) return;
        var was = _open;
        if (was is PaletteMode && item.PrefixToken is not null)
        {
            _query = item.PrefixToken;
            _highlight = null;
            _host.Rebuild();
            return;
        }
        Close();
        if (was is QuickPickMode qp) qp.Answer((true, item.Value));
        else if (item.Value is Action act) act();
        else _host.Run(item.Id);
    }

    private void Submit(string typed)
    {
        if (_open is InputMode im)
        {
            var why = im.Spec.Validate?.Invoke(typed);
            if (why is not null)
            {
                _error = why;
                _host.Rebuild();
                return;
            }
            Close();
            im.Answer(typed);
            return;
        }
        var found = CurrentItems().FirstOrDefault(i => string.Equals(i.Id, _highlight, StringComparison.Ordinal));
        if (found is not null) Pick(found);
    }

    private void HandleKeyDown(UiKeyEvent e)
    {
        switch (e.Chord)
        {
            case "Up": e.Stop(); Move(-1, wrap: true); break;
            case "Down": e.Stop(); Move(1, wrap: true); break;
            case "PageUp": e.Stop(); Move(-PageStep, wrap: false); break;
            case "PageDown": e.Stop(); Move(PageStep, wrap: false); break;
            case "Ctrl+Home":
                e.Stop();
                if (CurrentItems() is { Count: > 0 } head) HighlightItem(head[0], reveal: true);
                break;
            case "Ctrl+End":
                e.Stop();
                if (CurrentItems() is { Count: > 0 } tail) HighlightItem(tail[^1], reveal: true);
                break;
        }
    }

    private List<Row> BuildRows(MessageCatalog msg)
    {
        if (_open is null or InputMode) return [];
        if (_open is QuickPickMode qp)
        {
            var listed = BuildPickRows(qp.Items, _query, msg);
            return listed.Count == 0 && _resolved is not null ? BuildPickRows([_resolved], string.Empty, msg) : listed;
        }

        if (_query.StartsWith('?'))
        {
            return
            [
                new ItemRow("#", $"# {msg.Get(I18nKeys.PaletteGoToAsset)}", $"# {msg.Get(I18nKeys.PaletteGoToAsset)}", [], null, null, null, null, null, "#"),
                new ItemRow("@", $"@ {msg.Get(I18nKeys.PaletteGoToEntity)}", $"@ {msg.Get(I18nKeys.PaletteGoToEntity)}", [], null, null, null, null, null, "@"),
            ];
        }

        if (_query.StartsWith('#'))
            return BuildPickRows(_host.Prefixed(PalettePrefix.Asset), _query[1..].Trim(), msg);
        if (_query.StartsWith('@'))
            return BuildPickRows(_host.Prefixed(PalettePrefix.Entity), _query[1..].Trim(), msg);

        var maybeId = Paths.FileOf(Paths.RefPath(_query.Trim()));
        if (AssetId.IsValid(maybeId))
            return BuildPickRows(_host.Prefixed(PalettePrefix.Asset), _query, msg);

        var ctx = _host.Registry.CreateContext(CommandSource.Palette, interactive: true);
        var keys = _keys ?? new Dictionary<string, ContextValue>(StringComparer.Ordinal);
        var eligible = _host.Registry.List()
            .Where(c => c.Palette && WhenClause.Holds(c.When, keys))
            .ToArray();
        var byId = eligible.ToDictionary(static c => c.Id, StringComparer.Ordinal);

        string EntryLabel(MessageCatalog m, EditorCommand c)
        {
            var cat = EditorCommandRegistry.GetCategory(c.Id) ?? "help";
            var catText = m.TryGet("categories", cat, out var ct) ? ct : cat;
            return m.Format(I18nKeys.PaletteEntry, ("category", catText), ("title", c.Title(m)));
        }

        var entries = eligible.Select(c => new PaletteEntry(c.Id, EntryLabel(msg, c), EntryLabel(MessageCatalog.EnUs, c))).ToArray();
        var ranked = CommandPaletteRanker.Rank(_query, entries, _host.Recent());

        ItemRow ToItem(RankedCommand rc)
        {
            var cmd = byId[rc.Id];
            var lbl = EntryLabel(msg, cmd);
            var k = _host.KeysOf(cmd);
            return new ItemRow(
                Id: rc.Id,
                Label: lbl,
                Name: lbl,
                Positions: rc.Positions,
                Icon: cmd.Icon,
                Keys: k.Length > 0 ? k[0] : null,
                Disabled: cmd.Enabled?.Invoke(ctx)?.Invoke(msg),
                Tooltip: cmd.Description?.Invoke(msg),
                Value: rc.Id);
        }

        var rows = new List<Row>(ranked.Recent.Length + ranked.Rest.Length + 2);
        if (ranked.Recent.Length == 0)
        {
            foreach (var r in ranked.Rest) rows.Add(ToItem(r));
            return rows;
        }
        rows.Add(new GroupRow(msg.Get(I18nKeys.PaletteRecentlyUsed)));
        foreach (var r in ranked.Recent) rows.Add(ToItem(r));
        if (ranked.Rest.Length > 0)
        {
            rows.Add(new GroupRow(msg.Get(I18nKeys.PaletteOtherCommands)));
            foreach (var r in ranked.Rest) rows.Add(ToItem(r));
        }
        return rows;
    }

    private static List<Row> BuildPickRows<T>(IReadOnlyList<QuickPickItem<T>> entries, string typed, MessageCatalog msg)
    {
        var matched = new List<(ItemRow Row, double Score, string? Group, bool Separator)>();
        var checkEnglish = !string.IsNullOrWhiteSpace(typed) && !ReferenceEquals(msg, MessageCatalog.EnUs);
        foreach (var entry in entries)
        {
            var lbl = entry.Label(msg);
            var keys = entry.Keys?.Invoke(msg);
            var m = FuzzyMatch.Match(typed, lbl);
            FuzzyMatch? enMatch = null;
            FuzzyMatch? keyMatch = null;
            FuzzyMatch? idMatch = null;
            if (m is null)
            {
                if (checkEnglish)
                    enMatch = FuzzyMatch.Match(typed, entry.Label(MessageCatalog.EnUs));
                if (enMatch is null && keys is not null)
                    keyMatch = FuzzyMatch.Match(typed, keys);
                if (enMatch is null && keyMatch is null)
                    idMatch = entry.Matches is null ? FuzzyMatch.Match(typed, entry.Id) : entry.Matches(typed) ? new FuzzyMatch(0.0, []) : null;
            }
            if (m is null && enMatch is null && keyMatch is null && idMatch is null) continue;
            var score = m is not null ? m.Score
                : enMatch is not null ? enMatch.Score - 1.0
                : keyMatch is not null ? keyMatch.Score - 2.0
                : idMatch!.Score - 3.0;
            var row = new ItemRow(
                Id: entry.Id,
                Label: lbl,
                Name: entry.Name?.Invoke(msg) ?? lbl,
                Positions: m?.Positions ?? [],
                Icon: entry.Icon,
                Keys: keys,
                Disabled: entry.DisabledReason?.Invoke(msg),
                Tooltip: entry.Tooltip?.Invoke(msg),
                Value: entry.Value);
            matched.Add((row, score, entry.Group?.Invoke(msg), entry.Separator));
        }

        if (!string.IsNullOrWhiteSpace(typed))
        {
            return matched.OrderByDescending(static m => m.Score).Select(static m => (Row)m.Row).ToList();
        }

        var outRows = new List<Row>(matched.Count);
        string? currentGroup = null;
        foreach (var m in matched)
        {
            if (m.Separator && outRows.Count > 0) outRows.Add(new SeparatorRow());
            else if (m.Group is not null && !string.Equals(m.Group, currentGroup, StringComparison.Ordinal))
                outRows.Add(new GroupRow(m.Group));
            currentGroup = m.Group;
            outRows.Add(m.Row);
        }
        return outRows;
    }

    private static List<UiNode> LabelRuns(DesignTokens t, ItemRow item, bool disabled)
    {
        var runs = new List<UiNode>();
        var hit = new HashSet<int>(item.Positions);
        var label = item.Label;
        var at = 0;
        while (at < label.Length)
        {
            var first = at;
            while (first < label.Length - 1 && label[first] == ' ') first++;
            var strong = hit.Contains(first);
            var end = first + 1;
            while (end < label.Length && hit.Contains(end) == strong) end++;
            while (end < label.Length && end > first + 1 && label[end - 1] == ' ') end--;
            var color = disabled
                ? t.Color.Text.Disabled
                : strong ? t.Color.Text.Primary : t.Color.Text.Secondary;
            runs.Add(PlainTextNode(
                strong ? t.Type.BodyStrong : t.Type.Body,
                label[at..end],
                color,
                key: runs.Count.ToString(CultureInfo.InvariantCulture)));
            at = end;
        }
        return runs;
    }

    private static UiNode PlainTextNode(TypeToken token, string content, UiColor color, string? key = null) =>
        new()
        {
            Key = key,
            Text = new UiText(content, EditorControls.TextStyleOf(token)),
            Style = new UiStyle { Color = color, FlexShrink = 0 },
        };
}
