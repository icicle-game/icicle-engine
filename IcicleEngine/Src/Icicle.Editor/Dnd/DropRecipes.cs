using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Icicle.Editor.Dnd;

/// <summary>Canonical drag-and-drop payload kind identifiers.</summary>
public static class DragPayloadKinds
{
    public const string Entities = "entities";
    public const string Assets = "assets";
    public const string Tab = "tab";
    public const string Files = "files";
}

/// <summary>Descriptor mapping a placeable Asset kind to its spawned ECS component and reference field.</summary>
public readonly record struct DropRecipeTarget(string Component, string Field);

/// <summary>Asset drag-and-drop placement recipes and unique Scene Id generation.</summary>
public static class DropRecipes
{
    public static readonly FrozenDictionary<string, DropRecipeTarget> ByAssetKind =
        new Dictionary<string, DropRecipeTarget>(3, StringComparer.Ordinal)
        {
            ["icicle.scene"] = new("icicle.SceneInstance", "scene"),
            ["icicle.mesh"] = new("icicle.MeshRenderer", "mesh"),
            ["icicle.vfx"] = new("icicle.ParticleSystem", "effect"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Whether assets of <paramref name="assetKind"/> can be placed via a drop recipe.</summary>
    public static bool IsPlaceable(string assetKind) =>
        assetKind is not null && ByAssetKind.ContainsKey(assetKind);

    /// <summary>
    /// Builds the initial ECS component table for placing an asset of <paramref name="assetKind"/>
    /// at the point <paramref name="at"/> (the origin when left out), or <see langword="null"/> when the kind is not placeable.
    /// </summary>
    public static JsonObject? Build(string assetKind, string assetPath, JsonNode? at)
    {
        ArgumentNullException.ThrowIfNull(assetPath);
        if (!ByAssetKind.TryGetValue(assetKind, out var target))
            return null;

        return new JsonObject
        {
            ["icicle.Transform"] = new JsonObject
            {
                ["translation"] = at?.DeepClone() ?? new JsonArray(0.0, 0.0, 0.0),
            },
            [target.Component] = new JsonObject
            {
                [target.Field] = $"{assetKind}:{assetPath}",
            },
        };
    }

    /// <summary>Generates a unique Scene Id: <c>stem</c>, then <c>stem-2</c>, <c>stem-3</c>, and so on.</summary>
    public static string UniqueSceneId(string stem, Func<string, bool> isTaken)
    {
        ArgumentNullException.ThrowIfNull(stem);
        ArgumentNullException.ThrowIfNull(isTaken);
        var id = stem;
        for (var n = 2; isTaken(id); n++)
            id = string.Create(CultureInfo.InvariantCulture, $"{stem}-{n}");
        return id;
    }

    /// <summary>Async variant of <see cref="UniqueSceneId(string, Func{string, bool})"/>.</summary>
    public static async Task<string> UniqueSceneIdAsync(string stem, Func<string, Task<bool>> isTaken)
    {
        ArgumentNullException.ThrowIfNull(stem);
        ArgumentNullException.ThrowIfNull(isTaken);
        var id = stem;
        for (var n = 2; await isTaken(id); n++)
            id = string.Create(CultureInfo.InvariantCulture, $"{stem}-{n}");
        return id;
    }
}
