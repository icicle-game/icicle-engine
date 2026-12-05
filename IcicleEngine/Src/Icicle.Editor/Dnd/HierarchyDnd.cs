using System.Text.Json.Nodes;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Dnd;

public delegate Task<CommandOutcome> DropRunCommand(string id, JsonNode? args);
public delegate Task DropRunGroup(UndoLabel label, Func<DropRunCommand, Task> body);

public sealed record HierarchyDndOptions(
    Func<IReadOnlyList<DropRow>> Rows,
    Func<(double X, double Y), DropPointer?> Pointer,
    Func<IReadOnlyList<string>> Selection,
    Action<IReadOnlyList<string>> Select,
    Func<bool> Shift,
    Func<bool> Copy,
    DropRunCommand Run,
    DropRunGroup Group,
    Func<bool>? AcceptAssets = null);

/// <summary>Drag-and-drop controller for the Hierarchy row list (entity move/duplicate + placeable asset drops).</summary>
public sealed class HierarchyDnd
{
    private readonly HierarchyDndOptions _options;

    public UiDrop ListDrop { get; }

    public HierarchyDnd(HierarchyDndOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ListDrop = new UiDrop(Accept, OnDrop);
    }

    public UiDrag? RowDrag(DropRow row, string label)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Derived) return null;
        return new UiDrag(() =>
        {
            var selected = _options.Selection();
            if (selected.Contains(row.Id, StringComparer.Ordinal))
                return DragPayloads.Entities(selected, label);
            _options.Select([row.Id]);
            return DragPayloads.Entities([row.Id], label);
        });
    }

    /// <summary>Builds the 2 px accent insertion line ending from a 6 px ring drawn between Hierarchy rows.</summary>
    public static UiNode InsertionLine(DesignTokens tokens, double x, double y, double width)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        const double ring = 6.0;
        return new UiNode
        {
            Key = "insertion-line",
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = x,
                Top = y - ring / 2.0,
                Width = width,
                Height = ring,
            },
            Children =
            [
                new UiNode
                {
                    Key = "ring",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = 0,
                        Top = 0,
                        Width = ring,
                        Height = ring,
                        Radius = ring / 2.0,
                        Border = new UiBorder(2.0, tokens.Color.Accent.Base),
                    },
                },
                new UiNode
                {
                    Key = "line",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = ring,
                        Right = 0,
                        Top = (ring - 2.0) / 2.0,
                        Height = 2.0,
                        Background = tokens.Color.Accent.Base,
                    },
                },
            ],
        };
    }

    private HierarchyDrop? DropAt(IReadOnlyList<string> dragged, (double X, double Y) at)
    {
        var ptr = _options.Pointer(at);
        return ptr.HasValue ? HierarchyDrop.Compute(_options.Rows(), dragged, ptr.Value) : null;
    }

    private List<string>? PlaceablePaths(UiDragPayload payload)
    {
        if (_options.AcceptAssets?.Invoke() == false) return null;
        var assets = DragPayloads.AssetsOf(payload);
        if (assets is null) return null;
        var list = new List<string>();
        for (var i = 0; i < assets.Paths.Length; i++)
        {
            if (DropRecipes.IsPlaceable(assets.Kinds[i]))
                list.Add(assets.Paths[i]);
        }
        return list;
    }

    private UiDropAcceptance? Accept(UiDragPayload payload, (double X, double Y) at)
    {
        var entities = DragPayloads.EntitiesOf(payload);
        if (entities is not null)
        {
            var drop = DropAt(entities.SceneIds, at);
            return drop is null ? null : new UiDropAcceptance(UiDropEffect.Move, drop.ToJson());
        }
        var placing = PlaceablePaths(payload);
        if (placing is null || placing.Count == 0) return null;
        var assetDrop = DropAt([], at);
        return assetDrop is null ? null : new UiDropAcceptance(UiDropEffect.Copy, assetDrop.ToJson());
    }

    private void OnDrop(UiDragPayload payload, (double X, double Y) at, UiDropEffect effect)
    {
        _ = effect;
        var entities = DragPayloads.EntitiesOf(payload);
        var drop = DropAt(entities is not null ? entities.SceneIds : [], at);
        if (drop is null) return;
        var before = drop.Kind == HierarchyDropKind.Line ? drop.Before : null;
        var parent = drop.Parent;

        if (entities is not null)
        {
            var keepWorld = !_options.Shift();
            Task<CommandOutcome> Move(DropRunCommand run) => run("entity.move-to", new JsonObject
            {
                ["parent"] = parent,
                ["before"] = before,
                ["keepWorldTransform"] = keepWorld,
            });
            if (!_options.Copy())
            {
                EditorAsync.Track(Move(_options.Run), "hierarchy.dnd.move");
                return;
            }
            EditorAsync.Track(_options.Group(static m => m.Get(I18nKeys.CommandsEntityDuplicate), async run =>
            {
                var copied = await run("entity.duplicate", null);
                if (copied.Ok) await Move(run);
            }), "hierarchy.dnd.duplicate");
            return;
        }

        var paths = PlaceablePaths(payload);
        if (paths is null || paths.Count == 0) return;
        EditorAsync.Track(_options.Group(static m => m.Get(I18nKeys.DndPlaceAsset), async run =>
        {
            foreach (var path in paths)
            {
                await run("assets.place", new JsonObject
                {
                    ["path"] = path,
                    ["parent"] = parent,
                    ["before"] = before,
                });
            }
        }), "hierarchy.dnd.place");
    }
}
