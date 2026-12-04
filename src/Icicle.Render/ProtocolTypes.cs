using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

namespace Icicle.Render;

/// <summary>All 18 debug/render visualization modes in exact shader constant order (<c>0..17</c>).</summary>
public enum ViewMode
{
    Lit = 0,
    Unlit = 1,
    Lighting = 2,
    Wireframe = 3,
    LitWireframe = 4,
    Normals = 5,
    Depth = 6,
    Instances = 7,
    Clusters = 8,
    Lod = 9,
    Triangles = 10,
    GiIrradiance = 11,
    GiProbes = 12,
    GlobalSdf = 13,
    Lightmap = 14,
    LightmapDensity = 15,
    MotionVectors = 16,
    ReactiveMask = 17,
}

public static class ViewModeExtensions
{
    public static readonly string[] WireNames =
    [
        "lit",
        "unlit",
        "lighting",
        "wireframe",
        "litWireframe",
        "normals",
        "depth",
        "instances",
        "clusters",
        "lod",
        "triangles",
        "giIrradiance",
        "giProbes",
        "globalSdf",
        "lightmap",
        "lightmapDensity",
        "motionVectors",
        "reactiveMask",
    ];

    public static string ToWireName(this ViewMode mode) => WireNames[(int)mode];

    public static bool TryParse(string value, out ViewMode mode)
    {
        for (var i = 0; i < WireNames.Length; i++)
        {
            if (string.Equals(WireNames[i], value, StringComparison.Ordinal))
            {
                mode = (ViewMode)i;
                return true;
            }
        }
        mode = ViewMode.Lit;
        return false;
    }

    public static ViewMode Parse(string value) =>
        TryParse(value, out var m)
            ? m
            : throw IcicleError.InvalidParams("mode", $"must be one of {string.Join(", ", WireNames)}");
}

public sealed record ViewOverrideTransform(float[] Translation, float[] Rotation);

public sealed record ViewOverrideProjection(
    string Kind,
    float Near,
    float Far,
    float? FovY = null,
    float? Height = null);

public sealed record ResolvedViewOverride(
    ViewOverrideTransform Transform,
    ViewOverrideProjection Projection,
    Entity? Camera = null);

public sealed record GridSettings(
    string Plane = "xz",
    float Spacing = 1f,
    int Major = 10,
    float Extent = 100f)
{
    public float Cell => Spacing;
    public int Subdivisions => Major;
}

public sealed record UpscalingSettings(
    string Backend = "auto",
    UpscaleQuality Quality = UpscaleQuality.Quality,
    float Sharpness = 0.5f,
    float? RenderScale = null);

public abstract record DebugShape(float[] Color, bool DepthTest = true);

public sealed record DebugPolyline(
    IReadOnlyList<float[]> Points,
    float[] Color,
    bool Closed = false,
    float Width = 1f,
    bool DepthTest = true) : DebugShape(Color, DepthTest);

public sealed record DebugArc(
    float[] Center,
    float[] X,
    float[] Y,
    float[] Color,
    float Start = 0f,
    float End = MathF.Tau,
    float Width = 1f,
    bool DepthTest = true) : DebugShape(Color, DepthTest);

public sealed record DebugMesh(
    IReadOnlyList<float[]> Positions,
    float[] Color,
    IReadOnlyList<int>? Indices = null,
    bool DepthTest = true) : DebugShape(Color, DepthTest);

public sealed record ScreenLayout(
    float? Scale = null,
    float? InsetTop = null,
    float? InsetRight = null,
    float? InsetBottom = null,
    float? InsetLeft = null);

public sealed record AssetPlacementRecord(
    string Asset,
    string Kind,
    string Placement,
    string? Reason = null,
    int? FromSize = null,
    int? ToSize = null);

public sealed record ResidencyReport(
    GeometryPoolStats Geometry,
    IReadOnlyList<TexturePageGroupStats> TexturePages,
    IReadOnlyList<AssetPlacementRecord> Assets);

public sealed record ClusterCullStats(
    uint TotalInstances,
    uint VisibleInstances,
    uint CandidateClusters,
    uint VisibleClusters,
    uint OccludedClusters,
    uint DrawnTriangles);

internal static class RenderJson
{
    public static JsonArray Array(params JsonNode?[] items)
    {
        var arr = new JsonArray();
        foreach (var item in items) arr.Add(item);
        return arr;
    }

    public static JsonArray Strings(params string[] items) => Strings((IEnumerable<string>)items);

    public static JsonArray Strings(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var s in items) arr.Add((JsonNode?)JsonValue.Create(s));
        return arr;
    }

    public static JsonArray Floats(ReadOnlySpan<float> items)
    {
        var arr = new JsonArray();
        for (var i = 0; i < items.Length; i++) arr.Add((JsonNode?)JsonValue.Create((double)items[i]));
        return arr;
    }

    public static JsonArray Doubles(IEnumerable<double> items)
    {
        var arr = new JsonArray();
        foreach (var d in items) arr.Add((JsonNode?)JsonValue.Create(d));
        return arr;
    }

    public static JsonArray Ulongs(IEnumerable<ulong> items)
    {
        var arr = new JsonArray();
        foreach (var u in items) arr.Add((JsonNode?)JsonValue.Create(u));
        return arr;
    }

    public static Entity ResolveEntity(World world, JsonNode? node, string path)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<ulong>(out var raw))
            {
                var e = new Entity(raw);
                if (!world.Alive(e))
                    throw new IcicleError(IcicleErrorCodes.NoEntity, $"Entity {raw} is not alive.", path: path);
                return e;
            }
            if (jv.TryGetValue<long>(out var signed) && signed >= 0)
            {
                var e = new Entity((ulong)signed);
                if (!world.Alive(e))
                    throw new IcicleError(IcicleErrorCodes.NoEntity, $"Entity {signed} is not alive.", path: path);
                return e;
            }
            if (jv.TryGetValue<string>(out var sid))
            {
                var found = world.FindBySceneId(sid);
                if (found is { } e && world.Alive(e)) return e;
                throw new IcicleError(IcicleErrorCodes.NoEntity, $"No live Entity has Scene Id \"{sid}\".", path: path);
            }
        }
        throw IcicleError.InvalidParams(path, "must be an Entity handle or Scene Id");
    }

    public static JsonObject EntityRefSchema() => new()
    {
        ["anyOf"] = Array(
            new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            new JsonObject { ["type"] = "string" }),
    };

    public static bool TryGetString(JsonNode? node, out string value)
    {
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s)) { value = s; return true; }
        value = string.Empty;
        return false;
    }

    public static bool TryGetDouble(JsonNode? node, out double value)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<double>(out var d)) { value = d; return true; }
            if (jv.TryGetValue<float>(out var f)) { value = f; return true; }
            if (jv.TryGetValue<int>(out var i)) { value = i; return true; }
            if (jv.TryGetValue<uint>(out var ui)) { value = ui; return true; }
            if (jv.TryGetValue<long>(out var l)) { value = l; return true; }
            if (jv.TryGetValue<ulong>(out var u)) { value = u; return true; }
            if (jv.TryGetValue<decimal>(out var dec)) { value = (double)dec; return true; }
        }
        value = 0;
        return false;
    }

    public static bool TryGetInt64(JsonNode? node, out long value)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<long>(out var l)) { value = l; return true; }
            if (jv.TryGetValue<int>(out var i)) { value = i; return true; }
            if (jv.TryGetValue<uint>(out var ui)) { value = ui; return true; }
            if (jv.TryGetValue<ulong>(out var ul) && ul <= long.MaxValue) { value = (long)ul; return true; }
            if (jv.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Truncate(d) == d && d >= long.MinValue && d <= long.MaxValue)
            {
                value = (long)d;
                return true;
            }
            if (jv.TryGetValue<float>(out var f) && float.IsFinite(f) && MathF.Truncate(f) == f)
            {
                value = (long)f;
                return true;
            }
        }
        value = 0;
        return false;
    }

    public static string? OptString(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool? OptBool(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static int? OptInt(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var n) && TryGetDouble(n, out var d) ? (int)d : null;

    public static double? OptDouble(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var n) && TryGetDouble(n, out var d) ? d : null;

    public static float? OptFloat(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var n) && TryGetDouble(n, out var d) ? (float)d : null;

    public static float[]? OptFloatArray(JsonObject obj, string key, int expectedLen)
    {
        if (!obj.TryGetPropertyValue(key, out var n) || n is not JsonArray arr || arr.Count < expectedLen)
            return null;
        var res = new float[expectedLen];
        for (var i = 0; i < expectedLen; i++)
        {
            if (TryGetDouble(arr[i], out var d)) res[i] = (float)d;
            else return null;
        }
        return res;
    }
}
