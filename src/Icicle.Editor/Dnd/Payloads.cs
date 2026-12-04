using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.UI;

namespace Icicle.Editor.Dnd;

public sealed record EntitiesDragData(ImmutableArray<string> SceneIds);
public sealed record AssetsDragData(ImmutableArray<string> Paths, ImmutableArray<string> Kinds);
public sealed record TabDragData(string Panel);
public sealed record FilesDragData(ImmutableArray<string> Paths);

/// <summary>Constructors and typed extractors for the 4 canonical Editor <see cref="UiDragPayload"/> kinds.</summary>
public static class DragPayloads
{
    public static UiDragPayload Entities(IEnumerable<string> sceneIds, string label) =>
        new(DragPayloadKinds.Entities, new JsonObject { ["sceneIds"] = JsonUtil.StringArray(sceneIds) }, label);

    public static UiDragPayload Assets(IEnumerable<string> paths, IEnumerable<string> kinds, string label) =>
        new(
            DragPayloadKinds.Assets,
            new JsonObject
            {
                ["paths"] = JsonUtil.StringArray(paths),
                ["kinds"] = JsonUtil.StringArray(kinds),
            },
            label);

    public static UiDragPayload Tab(string panel, string label) =>
        new(DragPayloadKinds.Tab, new JsonObject { ["panel"] = panel }, label);

    public static UiDragPayload Files(IEnumerable<string> paths, string label) =>
        new(DragPayloadKinds.Files, new JsonObject { ["paths"] = JsonUtil.StringArray(paths) }, label);

    public static EntitiesDragData? EntitiesOf(UiDragPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Kind != DragPayloadKinds.Entities || payload.Data is not JsonObject obj) return null;
        return TryReadStrings(obj["sceneIds"], out var ids) ? new EntitiesDragData(ids) : null;
    }

    public static AssetsDragData? AssetsOf(UiDragPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Kind != DragPayloadKinds.Assets || payload.Data is not JsonObject obj) return null;
        return TryReadStrings(obj["paths"], out var paths) &&
            TryReadStrings(obj["kinds"], out var kinds) &&
            paths.Length == kinds.Length
            ? new AssetsDragData(paths, kinds)
            : null;
    }

    public static TabDragData? TabOf(UiDragPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Kind != DragPayloadKinds.Tab || payload.Data is not JsonObject obj) return null;
        return JsonNodeHelpers.TryGetString(obj["panel"], out var panel) ? new TabDragData(panel) : null;
    }

    public static FilesDragData? FilesOf(UiDragPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Kind != DragPayloadKinds.Files || payload.Data is not JsonObject obj) return null;
        return TryReadStrings(obj["paths"], out var paths) ? new FilesDragData(paths) : null;
    }

    public static int CountOf(UiDragPayload payload) =>
        EntitiesOf(payload)?.SceneIds.Length ??
        AssetsOf(payload)?.Paths.Length ??
        FilesOf(payload)?.Paths.Length ??
        1;

    private static bool TryReadStrings(JsonNode? node, out ImmutableArray<string> values)
    {
        if (node is not JsonArray arr)
        {
            values = default;
            return false;
        }
        var builder = ImmutableArray.CreateBuilder<string>(arr.Count);
        foreach (var item in arr)
        {
            if (!JsonNodeHelpers.TryGetString(item, out var s))
            {
                values = default;
                return false;
            }
            builder.Add(s);
        }
        values = builder.MoveToImmutable();
        return true;
    }
}
