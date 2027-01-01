using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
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

public static class RenderPathKindExtensions
{
    public static string ToWireName(this RenderPathKind kind) => kind switch
    {
        RenderPathKind.Scene3D => "3d",
        RenderPathKind.Scene2D => "2d",
        _ => "interface",
    };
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
    float Cell = 1f,
    int Subdivisions = 10);

/// <summary>How the 3D picture is drawn smaller and scaled up to the window.</summary>
/// <param name="Backend">The upscaler: <c>none</c>, <c>tsr</c>, <c>wgsl-fsr1</c>, <c>wgsl-fsr</c>, one that needs a certain GPU such
/// as <c>dlss</c>, or <c>auto</c> for that of the GPU where it has one and <c>tsr</c> elsewhere.</param>
/// <param name="Quality">How much smaller it is drawn.</param>
/// <param name="Sharpness">How much the result is sharpened, from 0 to 1.</param>
/// <param name="RenderScale">The share of the width and height that is drawn, from 0.1 to 1, instead of what
/// <paramref name="Quality"/> says; null for that.</param>
public sealed record UpscalingSettings(
    string Backend = "auto",
    UpscaleQuality Quality = UpscaleQuality.Quality,
    float Sharpness = 0f,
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
    (int Resident, int Total)? Pages = null);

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

    /// <summary>A field of a document that draws without it when it is missing or no string.</summary>
    public static string? OptString(JsonObject obj, string key) => JsonSchemaValidator.TryGetString(obj[key], out var text) ? text : null;

    /// <summary>A field of a document that draws without it when it is missing or no whole number.</summary>
    public static int? OptInt(JsonObject? obj, string key) => JsonSchemaValidator.TryGetInt64(obj?[key], out var whole) ? (int)whole : null;
}
