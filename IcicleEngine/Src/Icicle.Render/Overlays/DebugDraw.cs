using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render;

public readonly record struct DebugVertexRange(int First, int Count);
public sealed record DebugLayerRange(HashSet<string>? Windows, DebugVertexRange Lines, DebugVertexRange Triangles);

/// <summary>
/// Non-World render-side debug line/arc/mesh overlay (<c>icicle.debug_draw</c>) and <c>render.debug_draw</c> RPC.
/// Vertices are packed at 48 bytes (12 <c>f32</c>: <c>p</c>, <c>q</c>, <c>color</c>, <c>depthTest</c>, <c>offset</c>).
/// </summary>
public static class DebugDrawFeature
{
    public const string FeatureId = "icicle.debug_draw";
    private const int SegmentsPerTurn = 64;
    private const int FloatsPerVertex = 12;

    private sealed record Layer(IReadOnlyList<DebugShape> Shapes, HashSet<string>? Windows);

    private sealed class State
    {
        public readonly Dictionary<string, Layer> Layers = new(StringComparer.Ordinal);
        public int Version;
    }

    private sealed class SessionCache : IDisposable
    {
        public int Version = -1;
        public IGpuBuffer? Buffer;
        public DebugLayerRange[] Ranges = [];

        public void Dispose()
        {
            Buffer?.Dispose();
            Buffer = null;
        }
    }

    private static readonly ConditionalWeakTable<World, State> StateByWorld = new();

    private static readonly ShaderSource Shader = ShaderSource.RawShader(
        FeatureId,
        """
struct View { clip_from_world: mat4x4f, viewport: vec4f, jitter: vec4f }

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var scene_depth: texture_depth_2d;

struct Out {
  @builtin(position) position: vec4f,
  @location(0) color: vec4f,
  @location(1) @interpolate(flat) depth_test: f32,
}

@vertex fn vs(
  @location(0) p: vec3f,
  @location(1) q: vec3f,
  @location(2) color: vec4f,
  @location(3) depth_test: f32,
  @location(4) offset: f32,
) -> Out {
  var clip = view.clip_from_world * vec4f(p, 1.0);
  if (offset != 0.0) {
    var other = view.clip_from_world * vec4f(q, 1.0);
    let near = 1e-5;
    if (clip.w < near && other.w < near) {
      return Out(vec4f(0.0, 0.0, -1.0, 1.0), color, depth_test);
    }
    if (clip.w < near) { clip = mix(clip, other, (near - clip.w) / (other.w - clip.w)); }
    if (other.w < near) { other = mix(other, clip, (near - other.w) / (clip.w - other.w)); }
    let half_size = view.viewport.zw * 0.5;
    let d = other.xy / other.w * half_size - clip.xy / clip.w * half_size;
    let dir = select(vec2f(1.0, 0.0), normalize(d), dot(d, d) > 1e-12);
    let shift = vec2f(-dir.y, dir.x) * offset - dir * abs(offset);
    clip = vec4f(clip.xy + shift / half_size * clip.w, clip.zw);
  }
  return Out(clip, color, depth_test);
}

@fragment fn fs(in: Out) -> @location(0) vec4f {
  let depth_dims = vec2f(textureDimensions(scene_depth));
  let uv = (in.position.xy - view.viewport.xy) / max(view.viewport.zw, vec2f(1.0));
  let texel = clamp(vec2i(floor(uv * depth_dims + view.jitter.xy)), vec2i(0), vec2i(depth_dims) - vec2i(1));
  if (in.depth_test > 0.5 && in.position.z < textureLoad(scene_depth, texel, 0)) { discard; }
  return in.color;
}
""");

    private static void PushVertex(List<float> dst, float[] p, float[] q, float[] color, float depthTest, float offset)
    {
        dst.Add(p[0]); dst.Add(p[1]); dst.Add(p[2]);
        dst.Add(q[0]); dst.Add(q[1]); dst.Add(q[2]);
        dst.Add(color[0]); dst.Add(color[1]); dst.Add(color[2]); dst.Add(color[3]);
        dst.Add(depthTest);
        dst.Add(offset);
    }

    private static float[][] SampleCurvePoints(DebugShape shape)
    {
        if (shape is DebugPolyline poly)
        {
            if (poly.Closed && poly.Points.Count > 0)
            {
                var pts = new float[poly.Points.Count + 1][];
                for (var i = 0; i < poly.Points.Count; i++) pts[i] = poly.Points[i];
                pts[^1] = poly.Points[0];
                return pts;
            }
            return [.. poly.Points];
        }
        var arc = (DebugArc)shape;
        var span = arc.End - arc.Start;
        var n = Math.Max(1, (int)Math.Ceiling(Math.Abs(span) / (2.0 * Math.PI) * SegmentsPerTurn));
        var res = new float[n + 1][];
        for (var i = 0; i <= n; i++)
        {
            var t = arc.Start + span * i / n;
            var ct = (float)Math.Cos(t);
            var st = (float)Math.Sin(t);
            res[i] =
            [
                arc.Center[0] + ct * arc.X[0] + st * arc.Y[0],
                arc.Center[1] + ct * arc.X[1] + st * arc.Y[1],
                arc.Center[2] + ct * arc.X[2] + st * arc.Y[2],
            ];
        }
        return res;
    }

    private static (float[] Data, DebugLayerRange[] Ranges) BuildGeometry(Dictionary<string, Layer> layers)
    {
        var lines = new List<float>();
        var triangles = new List<float>();
        var rawRanges = new List<(HashSet<string>? Windows, DebugVertexRange Lines, DebugVertexRange Tris)>(layers.Count);

        foreach (var layer in layers.Values)
        {
            var line0 = lines.Count / FloatsPerVertex;
            var tri0 = triangles.Count / FloatsPerVertex;
            foreach (var shape in layer.Shapes)
            {
                var dt = shape.DepthTest ? 1f : 0f;
                if (shape is DebugMesh mesh)
                {
                    if (mesh.Indices is { Count: > 0 } idx)
                    {
                        foreach (var i in idx)
                        {
                            var p = mesh.Positions[i];
                            PushVertex(triangles, p, p, mesh.Color, dt, 0f);
                        }
                    }
                    else
                    {
                        foreach (var p in mesh.Positions)
                            PushVertex(triangles, p, p, mesh.Color, dt, 0f);
                    }
                    continue;
                }

                var pts = SampleCurvePoints(shape);
                var width = shape is DebugPolyline pl ? pl.Width : ((DebugArc)shape).Width;
                var h = width * 0.5f;
                for (var i = 1; i < pts.Length; i++)
                {
                    var a = pts[i - 1];
                    var b = pts[i];
                    if (h <= 0.5f)
                    {
                        PushVertex(lines, a, a, shape.Color, dt, 0f);
                        PushVertex(lines, b, b, shape.Color, dt, 0f);
                        continue;
                    }
                    PushVertex(triangles, a, b, shape.Color, dt, h);
                    PushVertex(triangles, a, b, shape.Color, dt, -h);
                    PushVertex(triangles, b, a, shape.Color, dt, -h);
                    PushVertex(triangles, b, a, shape.Color, dt, -h);
                    PushVertex(triangles, a, b, shape.Color, dt, -h);
                    PushVertex(triangles, b, a, shape.Color, dt, h);
                }
            }
            rawRanges.Add((
                layer.Windows,
                new DebugVertexRange(line0, lines.Count / FloatsPerVertex - line0),
                new DebugVertexRange(tri0, triangles.Count / FloatsPerVertex - tri0)));
        }

        var lineVerts = lines.Count / FloatsPerVertex;
        var data = new float[lines.Count + triangles.Count];
        lines.CopyTo(data, 0);
        triangles.CopyTo(data, lines.Count);
        var ranges = new DebugLayerRange[rawRanges.Count];
        for (var i = 0; i < rawRanges.Count; i++)
        {
            var r = rawRanges[i];
            ranges[i] = new DebugLayerRange(r.Windows, r.Lines, new DebugVertexRange(lineVerts + r.Tris.First, r.Tris.Count));
        }
        return (data, ranges);
    }

    public static void SetLayer(World world, string layer, IReadOnlyList<DebugShape>? shapes, IEnumerable<string>? windows = null)
    {
        var state = StateByWorld.GetValue(world, static _ => new State());
        if (shapes is null)
            state.Layers.Remove(layer);
        else
            state.Layers[layer] = new Layer(shapes, windows is null ? null : new HashSet<string>(windows, StringComparer.Ordinal));
        state.Version++;
    }

    public static RenderFeatureEntry Entry { get; } = RenderFeatureEntry.Define(
        FeatureId,
        static ctx =>
        {
            var cache = new SessionCache();
            return new DelegateViewFeature(
                FeatureId,
                point: ScenePoint.AfterTonemap,
                setup: (graph, context) =>
                {
                    var state = StateByWorld.GetValue(ctx.World, static _ => new State());
                    if (cache.Version != state.Version)
                    {
                        cache.Buffer?.Dispose();
                        cache.Buffer = null;
                        var (vData, ranges) = BuildGeometry(state.Layers);
                        if (vData.Length > 0)
                        {
                            var bytes = MemoryMarshal.AsBytes(vData.AsSpan());
                            cache.Buffer = ctx.Session.CreateBuffer(new GpuBufferDescriptor
                            {
                                Label = "debugDraw",
                                Size = (ulong)bytes.Length,
                                Usage = GpuBufferUsage.Vertex | GpuBufferUsage.CopyDst,
                            });
                            ctx.Session.Device.Queue.WriteBuffer(cache.Buffer, 0, bytes);
                        }
                        cache.Ranges = ranges;
                        cache.Version = state.Version;
                    }

                    if (cache.Buffer is null) return;
                    var view = CameraView.FromContext(context);
                    var overlaid = ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource)?.TakesOverlays(view) == true;
                    var drawn = cache.Ranges
                        .Where(r => r.Lines.Count + r.Triangles.Count > 0 && (r.Windows is null || (overlaid && r.Windows.Contains(view.Window!))))
                        .ToArray();
                    if (drawn.Length == 0) return;

                    var format = view.Target.Format;
                    var depth = CameraComponents.DepthOrFar(graph);
                    CachedPipeline<IGpuRenderPipeline> MakePipe(GpuPrimitiveTopology topo) =>
                        ctx.Session.Pipelines.Render(
                            $"icicle.debug_draw/{format}/{topo}",
                            new RenderPipelineRequest(
                                static () => Shader,
                                new RenderPipelineState
                                {
                                    Label = $"icicle.debug_draw.{topo}",
                                    Layout = null,
                                    Primitive = new GpuPrimitiveState { Topology = topo },
                                    Vertex = new VertexStageState
                                    {
                                        EntryPoint = "vs",
                                        Buffers =
                                        [
                                            new GpuVertexBufferLayout
                                            {
                                                ArrayStride = 4ul * FloatsPerVertex,
                                                Attributes =
                                                [
                                                    new GpuVertexAttribute { Format = GpuVertexFormat.Float32x3, Offset = 0, ShaderLocation = 0 },
                                                    new GpuVertexAttribute { Format = GpuVertexFormat.Float32x3, Offset = 12, ShaderLocation = 1 },
                                                    new GpuVertexAttribute { Format = GpuVertexFormat.Float32x4, Offset = 24, ShaderLocation = 2 },
                                                    new GpuVertexAttribute { Format = GpuVertexFormat.Float32, Offset = 40, ShaderLocation = 3 },
                                                    new GpuVertexAttribute { Format = GpuVertexFormat.Float32, Offset = 44, ShaderLocation = 4 },
                                                ],
                                            },
                                        ],
                                    },
                                    Fragment = new FragmentStageState
                                    {
                                        EntryPoint = "fs",
                                        Targets =
                                        [
                                            new GpuColorTargetState
                                            {
                                                Format = format,
                                                Blend = new GpuBlendState
                                                {
                                                    Color = new(GpuBlendOperation.Add, GpuBlendFactor.SrcAlpha, GpuBlendFactor.OneMinusSrcAlpha),
                                                    Alpha = new(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha),
                                                },
                                            },
                                        ],
                                    },
                                }));

                    var linePipe = MakePipe(GpuPrimitiveTopology.LineList);
                    var triPipe = MakePipe(GpuPrimitiveTopology.TriangleList);
                    Span<float> uData = stackalloc float[24];
                    CameraComponents.ClipFromWorld(view).CopyTo(uData);
                    uData[16] = view.Viewport.X; uData[17] = view.Viewport.Y; uData[18] = view.Viewport.Width; uData[19] = view.Viewport.Height;
                    uData[20] = view.JitterPx?.X ?? 0f; uData[21] = view.JitterPx?.Y ?? 0f;
                    var uniform = graph.UploadBuffer<float>("debugDrawView", uData);
                    var vertices = graph.ImportBuffer("debugDraw", cache.Buffer);

                    graph.RasterPass(
                        "debugDraw",
                        new RasterPassDeclaration
                        {
                            Color = [context.Target],
                            Reads =
                            [
                                GraphAccess.Read(vertices, GraphBufferUsage.Vertex),
                                GraphAccess.Read(uniform, GraphBufferUsage.Uniform),
                                GraphAccess.Read(depth, GraphTextureUsage.Sampled),
                            ],
                        },
                        (pass, r) =>
                        {
                            pass.SetViewport(view.Viewport.X, view.Viewport.Y, view.Viewport.Width, view.Viewport.Height, 0f, 1f);
                            pass.SetVertexBuffer(0, r.Buffer(vertices));
                            void DrawKind(IGpuRenderPipeline? pipe, bool isLines)
                            {
                                if (pipe is null) return;
                                pass.SetPipeline(pipe);
                                pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                                {
                                    Layout = pipe.GetBindGroupLayout(0),
                                    Entries =
                                    [
                                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(uniform)),
                                        GpuBindGroupEntry.FromTextureView(1, r.Texture(depth).CreateView()),
                                    ],
                                })));
                                foreach (var dr in drawn)
                                {
                                    var rng = isLines ? dr.Lines : dr.Triangles;
                                    if (rng.Count > 0) pass.Draw((uint)rng.Count, 1, (uint)rng.First);
                                }
                            }
                            DrawKind(linePipe.Pipeline, isLines: true);
                            DrawKind(triPipe.Pipeline, isLines: false);
                        });
                });
        },
        runsIn: RenderPathKind.Scene3D);

    private static DebugShape ParseShape(JsonFields shape)
    {
        var color = shape.Floats("color", 4);
        var depthTest = shape.Bool("depthTest");
        switch (shape.String("kind"))
        {
            case "polyline":
                return new DebugPolyline(shape.FloatRows("points", 3), color, shape.Bool("closed"), shape.Float("width"), depthTest);
            case "arc":
                return new DebugArc(
                    shape.Floats("center", 3), shape.Floats("x", 3), shape.Floats("y", 3), color,
                    shape.Float("start"), shape.Float("end"), shape.Float("width"), depthTest);
            default:
                var positions = shape.FloatRows("positions", 3);
                var indices = shape.NumbersOrNull("indices");
                if ((indices?.Length ?? positions.Length) % 3 != 0)
                    throw shape.Invalid(indices is null ? "positions" : "indices", "must hold three per triangle");
                for (var i = 0; i < indices?.Length; i++)
                {
                    if (!double.IsInteger(indices[i]) || indices[i] < 0 || indices[i] >= positions.Length)
                        throw shape.Invalid($"indices[{i}]", $"must index one of the {positions.Length} positions");
                }
                return new DebugMesh(positions, color, indices is null ? null : Array.ConvertAll(indices, static at => (int)at), depthTest);
        }
    }

    private static readonly JsonObject ShapeSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["kind"] = JsonSchemaValidator.EnumSchema("polyline", "arc", "mesh"),
            ["color"] = new() { ["type"] = "array" },
            ["depthTest"] = JsonSchemaValidator.BoolSchema().WithDefault(true),
            ["points"] = new() { ["type"] = "array" },
            ["closed"] = JsonSchemaValidator.BoolSchema().WithDefault(false),
            ["width"] = new() { ["type"] = "number", ["exclusiveMinimum"] = 0, ["default"] = 1 },
            ["center"] = new() { ["type"] = "array" },
            ["x"] = new() { ["type"] = "array" },
            ["y"] = new() { ["type"] = "array" },
            ["start"] = JsonSchemaValidator.NumberSchema().WithDefault(0),
            ["end"] = JsonSchemaValidator.NumberSchema().WithDefault(2 * Math.PI),
            ["positions"] = new() { ["type"] = "array" },
            ["indices"] = new() { ["type"] = "array" },
        },
        ["kind", "color"]);

    public static InspectionMethodDefinition DebugDrawMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.debug_draw",
        "Sets the shapes of one Debug Draw layer (polylines, arcs, filled meshes), or clears it with null. Does not mutate the World.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("layer", "shapes"),
            ["properties"] = new JsonObject
            {
                ["layer"] = new JsonObject { ["type"] = "string" },
                ["shapes"] = new JsonObject { ["type"] = RenderJson.Strings("array", "null"), ["items"] = ShapeSchema.DeepClone() },
                ["windows"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var views = RenderViewsPlugin.ViewsOf(ctx.App);
            var windows = args.StringsOrNull("windows");
            foreach (var window in windows ?? []) views.KnownWindow(window);
            SetLayer(ctx.App.World, args.String("layer"), args.ObjectsOrNull("shapes")?.Select(ParseShape).ToArray(), windows);
            return new JsonObject();
        });
}
