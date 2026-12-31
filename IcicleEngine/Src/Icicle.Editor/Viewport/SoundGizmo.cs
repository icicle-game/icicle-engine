using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Selection;

namespace Icicle.Editor.Viewport;

/// <summary>Draws from where the selected Audio Sources are heard: loud inside the first sphere, and not at all outside the second.</summary>
internal static class SoundGizmo
{
    public const string Source = "icicle.AudioSource";
    private const string Place = "icicle.GlobalTransform";
    private const long Spatial = 2;

    private static readonly double[] LoudColor = [1.0, 0.94, 0.34, 0.9];
    private static readonly double[] EndColor = [1.0, 0.94, 0.34, 0.65];

    /// <summary>What <see cref="ShapesJson"/> needs of those of <paramref name="entities"/> that have a sound.</summary>
    public static async Task<JsonArray> ReadAsync(AppSession app, EntityIndex index, IEnumerable<ulong> entities)
    {
        var rows = new JsonArray();
        foreach (var entity in entities)
        {
            if (!index.ComponentsOf(entity).Contains(Source, StringComparer.Ordinal)) continue;
            var names = index.ComponentsOf(entity).Intersect([Source, Place], StringComparer.Ordinal);
            var read = await app.CallAsync("world.get_components", new JsonObject { ["entity"] = entity, ["components"] = JsonUtil.StringArray(names) });
            var (source, place) = (read!["components"]![Source]!, read["components"]![Place]);
            if (place is null || !JsonNodeHelpers.TryGetInt64(source["flags"], out var flags) || (flags & Spatial) == 0) continue;
            rows.Add((JsonNode)new JsonObject { ["matrix"] = place["matrix"]!.DeepClone(), ["loud"] = source["refDistance"]!.DeepClone(), ["end"] = source["maxDistance"]!.DeepClone() });
        }
        return rows;
    }

    /// <summary>The <c>render.debug_draw</c> shapes of what <see cref="ReadAsync"/> read.</summary>
    public static JsonArray ShapesJson(JsonArray rows)
    {
        var shapes = new JsonArray();
        foreach (var row in rows)
        {
            var matrix = VolumeGizmo.ReadMatrix(row!["matrix"]);
            // Distances to the ears are in metres, whatever the scale of the Entity is.
            var at = new VolumeGizmo.Basis(new Vec3D(matrix[3], matrix[7], matrix[11]), new Vec3D(1, 0, 0), new Vec3D(0, 1, 0), new Vec3D(0, 0, 1), 1, 1, 1);
            foreach (var (distance, color, width) in new[] { ("loud", LoudColor, 2.0), ("end", EndColor, 1.0) })
            {
                if (JsonNodeHelpers.TryGetDouble(row[distance], out var radius))
                    VolumeGizmo.EmitWireShape(shapes, at, new VolumeGizmoInfo(0, "sphere", default, radius, 0, 0, true, false, matrix, []), 0.0, color, width);
            }
        }
        return shapes;
    }
}
