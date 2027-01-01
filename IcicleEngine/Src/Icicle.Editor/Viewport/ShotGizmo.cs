using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Timeline;

namespace Icicle.Editor.Viewport;

/// <summary>Draws from where the shots of a Cutscene look, as the outline of a small camera that shows how much of the World is in the picture.</summary>
internal static class ShotGizmo
{
    /// <summary>How far the picture is from the camera in the outline, in metres.</summary>
    private const double Depth = 0.6;
    /// <summary>The angle of a new Camera, for a shot that takes that of the game's.</summary>
    private const double UsualFovY = Math.PI / 3.0;

    private static readonly double[] Color = [0.86, 0.88, 0.92, 0.5];
    private static readonly double[] ShownColor = [0.86, 0.88, 0.92, 1.0];

    /// <summary>What <see cref="ShapesJson"/> needs of the shots of the Cutscene that is looked at, if any.</summary>
    public static async Task<JsonArray> ReadAsync(AppSession app, CutsceneSession? cutscenes)
    {
        var rows = new JsonArray();
        if (cutscenes?.Data is not { } data) return rows;
        var shown = cutscenes.Shot is { } at && at < data.Shots.Count ? data.Shots[at].View : null;
        foreach (var view in data.Shots.Select(static shot => shot.View).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (cutscenes.Find(view) is not { } entity || await app.PlaceAsync(entity) is not { } place) continue;
            var read = await app.CallAsync("world.get_components", new JsonObject { ["entity"] = entity, ["components"] = JsonUtil.StringArray([CutsceneSession.ShotComponent]) });
            if (read?["components"]?[CutsceneSession.ShotComponent] is not { } shot) continue;
            var row = new JsonObject
            {
                ["matrix"] = new JsonArray([.. place.Select(static number => (JsonNode)(double)number)]),
                ["fovY"] = shot["fovY"]!.DeepClone(),
                ["aspect"] = data.Bars ?? 16.0 / 9.0,
                ["shown"] = view == shown,
            };
            if (ValueCodec.TryDecodeEntityId(shot["lookAt"], out var target) && !target.IsNone && await app.PlaceAsync(target.Raw) is { } to)
                row["target"] = new JsonArray([.. Enumerable.Range(0, 3).Select(i => (JsonNode)(to[i * 4 + 3] + (JsonNodeHelpers.TryGetDouble(shot["lookOffset"]![i], out var off) ? off : 0.0)))]);
            rows.Add((JsonNode)row);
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
            if (VolumeGizmo.BasisOf(matrix) is not { } b) continue;
            var (eye, right, up, back) = (b.Origin, b.Ux, b.Uy, b.Uz);
            if (row["target"] is JsonArray to && eye - new Vec3D(to[0]!.GetValue<double>(), to[1]!.GetValue<double>(), to[2]!.GetValue<double>()) is { Length: > 1e-6 } away)
            {
                back = Vec3D.Normalize(away);
                // Straight up or down leaves no side to speak of, and any will do.
                right = Vec3D.Cross(Vec3D.UnitY, back) is { Length: > 1e-6 } side ? Vec3D.Normalize(side) : Vec3D.UnitX;
                up = Vec3D.Cross(back, right);
            }
            var fovY = row["fovY"]!.GetValue<double>();
            var h = Depth * Math.Tan((fovY > 0.0 ? fovY : UsualFovY) / 2.0);
            var w = h * row["aspect"]!.GetValue<double>();
            Vec3D At(double x, double y) => eye + right * (x * w) + up * (y * h) - back * Depth;
            var color = row["shown"]!.GetValue<bool>() ? ShownColor : Color;
            void Line(bool closed, params Vec3D[] points) => shapes.Add((JsonNode)VolumeGizmo.Polyline(points, closed, 1.0, color, depthTest: true));
            Line(true, At(-1, -1), At(1, -1), At(1, 1), At(-1, 1));
            Line(false, At(-1, -1), eye, At(1, -1));
            Line(false, At(-1, 1), eye, At(1, 1));
            // Which side is up.
            Line(true, At(-0.3, 1.1), At(0.3, 1.1), At(0, 1.45));
        }
        return shapes;
    }
}
