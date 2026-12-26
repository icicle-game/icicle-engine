using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Extract;

/// <summary>
/// Non-World render-side selection/hover outline overlay (<c>icicle.highlight</c>) and <c>render.set_highlight</c> RPC.
/// Draws a 5×5 neighborhood outline over <c>icicle.sceneId</c> clipped to a tight screen-space scissor box.
/// </summary>
public static class HighlightFeature
{
    public const string FeatureId = "icicle.highlight";
    private const uint SpriteBit = Path2dRenderer.SpritePickBit;
    private static readonly float[] Orange = [1f, 0.5f, 0f, 1f];

    private sealed record Layer(Entity[] Entities, float[] Color, HashSet<string>? Windows, double Order, int Seq);

    private sealed class State
    {
        public readonly Dictionary<string, Layer> Layers = new(StringComparer.Ordinal);
        public int NextSeq;
    }

    private static readonly ConditionalWeakTable<World, State> StateByWorld = new();

    private static readonly ShaderSource Shader = ShaderSource.RawShader(
        FeatureId,
        """
struct Entry { color: vec4f, id: u32, rank: u32 }
struct Highlight { viewport: vec4f, entries: array<Entry> }

@group(0) @binding(0) var<storage, read> highlight: Highlight;
@group(0) @binding(1) var scene_id: texture_2d<u32>;

fn entry(id: u32) -> i32 {
  if (id == 0u) { return -1; }
  for (var i = 0u; i < arrayLength(&highlight.entries); i++) {
    if (highlight.entries[i].id == id) { return i32(i); }
  }
  return -1;
}

@fragment fn fs(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let size = vec2i(textureDimensions(scene_id));
  let uv = (position.xy - highlight.viewport.xy) / highlight.viewport.zw;
  let texel = vec2i(uv * vec2f(size));
  var best = -1;
  for (var y = -2; y <= 2; y++) {
    for (var x = -2; x <= 2; x++) {
      let near = clamp(texel + vec2i(x, y), vec2i(0), size - 1);
      let k = entry(textureLoad(scene_id, near, 0).r);
      if (k >= 0 && (best < 0 || highlight.entries[k].rank > highlight.entries[best].rank)) {
        best = k;
      }
    }
  }
  if (best < 0 || entry(textureLoad(scene_id, texel, 0).r) >= 0) { discard; }
  return highlight.entries[best].color;
}
""" + FullscreenPass.VertexShader);

    private static void AddQuadCorners(List<(float X, float Y, float Z)> dst, ReadOnlySpan<float> m, float[] anchor, float w, float h)
    {
        var ax = anchor.Length > 0 ? anchor[0] : 0f;
        var ay = anchor.Length > 1 ? anchor[1] : 0f;
        for (var k = 0; k < 4; k++)
        {
            var x = ((k & 1) - ax) * w;
            var y = ((k >> 1) - ay) * h;
            dst.Add((
                m[0] * x + m[1] * y + m[3],
                m[4] * x + m[5] * y + m[7],
                m[8] * x + m[9] * y + m[11]));
        }
    }

    public static void AddBoxCorners(
        List<(float X, float Y, float Z)> dst,
        ReadOnlySpan<float> m,
        ReadOnlySpan<float> aabb,
        float grow)
    {
        var cx = 0.5f * (aabb[0] + aabb[3]);
        var cy = 0.5f * (aabb[1] + aabb[4]);
        var cz = 0.5f * (aabb[2] + aabb[5]);
        var hx = 0.5f * MathF.Abs(aabb[3] - aabb[0]);
        var hy = 0.5f * MathF.Abs(aabb[4] - aabb[1]);
        var hz = 0.5f * MathF.Abs(aabb[5] - aabb[2]);
        var g = MathF.Abs(grow);

        var wcx = m[0] * cx + m[1] * cy + m[2] * cz + m[3];
        var wcy = m[4] * cx + m[5] * cy + m[6] * cz + m[7];
        var wcz = m[8] * cx + m[9] * cy + m[10] * cz + m[11];
        var ex = MathF.Abs(m[0]) * hx + MathF.Abs(m[1]) * hy + MathF.Abs(m[2]) * hz + g;
        var ey = MathF.Abs(m[4]) * hx + MathF.Abs(m[5]) * hy + MathF.Abs(m[6]) * hz + g;
        var ez = MathF.Abs(m[8]) * hx + MathF.Abs(m[9]) * hy + MathF.Abs(m[10]) * hz + g;

        for (var c = 0; c < 8; c++)
        {
            dst.Add((
                wcx + ((c & 1) != 0 ? ex : -ex),
                wcy + ((c & 2) != 0 ? ey : -ey),
                wcz + ((c & 4) != 0 ? ez : -ez)));
        }
    }

    private static (int X, int Y, int Width, int Height) ComputeScissor(
        CameraView view,
        List<(float X, float Y, float Z)>? corners,
        float screen)
    {
        var (vx, vy, vw, vh) = view.Viewport;
        if (corners is null) return view.Viewport;
        var clip = CameraComponents.ClipFromWorld(view);
        double left = double.PositiveInfinity, top = double.PositiveInfinity;
        double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        foreach (var (x, y, z) in corners)
        {
            var cx = clip[0] * x + clip[4] * y + clip[8] * z + clip[12];
            var cy = clip[1] * x + clip[5] * y + clip[9] * z + clip[13];
            var cz = clip[2] * x + clip[6] * y + clip[10] * z + clip[14];
            var cw = clip[3] * x + clip[7] * y + clip[11] * z + clip[15];
            if (!(cw > 0f) || cz > cw) return view.Viewport;
            var px = vx + ((cx / cw + 1.0) * vw) * 0.5;
            var py = vy + ((1.0 - cy / cw) * vh) * 0.5;
            if (px < left) left = px;
            if (py < top) top = py;
            if (px > right) right = px;
            if (py > bottom) bottom = py;
        }
        var margin = (int)Math.Ceiling(screen * vh) + 3;
        var x0 = Math.Max(vx, (int)Math.Floor(left) - margin);
        var y0 = Math.Max(vy, (int)Math.Floor(top) - margin);
        var x1 = Math.Min(vx + vw, (int)Math.Ceiling(right) + margin);
        var y1 = Math.Min(vy + vh, (int)Math.Ceiling(bottom) + margin);
        return (x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    public static RenderFeatureEntry Entry { get; } = RenderFeatureEntry.Define(
        FeatureId,
        static ctx => new DelegateViewFeature(
            FeatureId,
            after: ["icicle.tonemap"],
            before: ["icicle.debug_draw"],
            setup: (graph, context) =>
            {
                if (!StateByWorld.TryGetValue(ctx.World, out var state) || state.Layers.Count == 0) return;
                var view = CameraView.FromContext(context);
                var shown = state.Layers.Values
                    .Where(l => l.Windows is null || (view.Window is not null && l.Windows.Contains(view.Window)))
                    .OrderBy(static l => l.Order)
                    .ThenBy(static l => l.Seq)
                    .ToArray();
                if (shown.Length == 0) return;

                var meshes = ctx.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract);
                var sprites = ctx.World.GetObjectResource<SpritePool>(SpritePool.Resource);
                var ranks = new Dictionary<uint, int>();
                List<(float X, float Y, float Z)>? corners = [];
                var screen = 0f;

                for (var rank = 0; rank < shown.Length; rank++)
                {
                    foreach (var e in shown[rank].Entities)
                    {
                        var slots = meshes?.Instances.SlotsOf(e.Raw);
                        if (slots is { Count: > 0 } sr)
                        {
                            for (var s = 1; s <= sr.Count; s++) ranks[(uint)(sr.First + s)] = rank;
                            var gRec = ctx.World.Get(e, CoreComponents.GlobalTransform);
                            var mRec = ctx.World.Get(e, MeshRendererComponents.MeshRenderer);
                            var resolved = mRec is not null
                                ? meshes!.Resolve((uint)mRec["mesh"]!, (uint)mRec["material"]!)
                                : null;
                            if (gRec is null || resolved is null)
                            {
                                corners = null;
                            }
                            else if (corners is not null)
                            {
                                var grow = 0f;
                                var ok = true;
                                foreach (var ms in resolved.Materials)
                                {
                                    var r = meshes!.OutlineReach((int)ms);
                                    if (r is null) { ok = false; break; }
                                    if (r.Value.World > grow) grow = r.Value.World;
                                    if (r.Value.Screen > screen) screen = r.Value.Screen;
                                }
                                if (!ok) corners = null;
                                else AddBoxCorners(corners, TransformMath.CurrentGlobalMatrix(ctx.World, e, (float[])gRec["matrix"]!), resolved.Mesh.Aabb, grow);
                            }
                        }

                        var spriteSlot = sprites?.SlotOf(e);
                        if (spriteSlot is int sp)
                        {
                            ranks[SpriteBit | (uint)(sp + 1)] = rank;
                            var gRec = ctx.World.Get(e, CoreComponents.GlobalTransform);
                            var sRec = ctx.World.Get(e, SpriteComponents.Sprite);
                            if (gRec is null || sRec is null)
                            {
                                corners = null;
                            }
                            else if (corners is not null)
                            {
                                var sz = (float[])sRec["size"]!;
                                var rect = (float[])sRec["rect"]!;
                                var (sw, sh) = SpritePool.ResolveSpriteSize(sz[0], sz[1], (uint)sRec["texture"]!, rect, sprites!.TextureSize);
                                AddQuadCorners(corners, TransformMath.CurrentGlobalMatrix(ctx.World, e, (float[])gRec["matrix"]!), (float[])sRec["anchor"]!, sw, sh);
                            }
                        }
                    }
                }

                if (ranks.Count == 0) return;
                var scissor = ComputeScissor(view, corners, screen);
                if (scissor.Width <= 0 || scissor.Height <= 0) return;
                var sceneId = graph.TryPublished<GraphTexture>(PublishedResources.SceneId);
                if (sceneId is null) return;

                var byteLen = 16 + 32 * ranks.Count;
                Span<byte> bytes = byteLen <= 512 ? stackalloc byte[byteLen] : new byte[byteLen];
                var floats = MemoryMarshal.Cast<byte, float>(bytes);
                var words = MemoryMarshal.Cast<byte, uint>(bytes);
                floats[0] = view.Viewport.X;
                floats[1] = view.Viewport.Y;
                floats[2] = view.Viewport.Width;
                floats[3] = view.Viewport.Height;
                var idx = 0;
                foreach (var (id, rank) in ranks)
                {
                    var col = shown[rank].Color;
                    floats[4 + 8 * idx] = col[0];
                    floats[5 + 8 * idx] = col[1];
                    floats[6 + 8 * idx] = col[2];
                    floats[7 + 8 * idx] = col[3];
                    words[8 + 8 * idx] = id;
                    words[9 + 8 * idx] = (uint)rank;
                    idx++;
                }

                var format = view.Target.Format;
                var buf = graph.UploadBuffer("highlightIds", (ReadOnlySpan<byte>)bytes);
                FullscreenPass.Add(graph, ctx.Session, new FullscreenPassSpec
                {
                    Name = "highlight",
                    Key = $"icicle.highlight/{format}",
                    Shader = static () => Shader,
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
                    Color = [context.Target],
                    Viewport = view.Viewport,
                    Scissor = scissor,
                    Bindings = new Dictionary<uint, FullscreenBinding>
                    {
                        [0] = GraphAccess.Read(buf, GraphBufferUsage.Storage),
                        [1] = GraphAccess.Read(sceneId.Value, GraphTextureUsage.Sampled),
                    },
                });
            }));

    public static void SetLayer(World world, string layer, Entity[] entities, float[]? color = null, IEnumerable<string>? windows = null, double order = 0)
    {
        var state = StateByWorld.GetValue(world, static _ => new State());
        if (entities.Length == 0)
        {
            state.Layers.Remove(layer);
            return;
        }
        state.Layers[layer] = new Layer(
            entities,
            color ?? Orange,
            windows is null ? null : new HashSet<string>(windows, StringComparer.Ordinal),
            order,
            state.NextSeq++);
    }

    public static InspectionMethodDefinition SetHighlightMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_highlight",
        "Sets a layer of the Highlight (`selection` by default) to outline the given Entities without mutating the World.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("entities"),
            ["properties"] = new JsonObject
            {
                ["entities"] = new JsonObject { ["type"] = "array", ["items"] = ValueCodec.EntityRefSchema },
                ["layer"] = new JsonObject { ["type"] = "string" },
                ["order"] = new JsonObject { ["type"] = "number" },
                ["color"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 4, ["maxItems"] = 4 },
                ["windows"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        (args, ctx) =>
        {
            var views = RenderViewsPlugin.ViewsOf(ctx.App);
            List<string>? winList = null;
            if (args?["windows"] is JsonArray wa)
            {
                winList = new List<string>(wa.Count);
                for (var i = 0; i < wa.Count; i++)
                {
                    var w = wa[i]?.GetValue<string>()
                        ?? throw IcicleError.InvalidParams($"windows[{i}]", "must be a string");
                    views.KnownWindow(w);
                    winList.Add(w);
                }
            }

            float[]? color = null;
            if (args?["color"] is JsonArray ca)
            {
                if (ca.Count != 4) throw IcicleError.InvalidParams("color", "must be an array of 4 numbers");
                color = new float[4];
                for (var i = 0; i < 4; i++)
                {
                    if (!RenderJson.TryGetDouble(ca[i], out var d) || !double.IsFinite(d))
                        throw IcicleError.InvalidParams("color", "must be an array of 4 numbers");
                    color[i] = Convert.ToSingle(d, CultureInfo.InvariantCulture);
                }
            }

            var entArr = args?["entities"] as JsonArray
                ?? throw IcicleError.InvalidParams("entities", "must be an array");
            var entities = new Entity[entArr.Count];
            for (var i = 0; i < entArr.Count; i++)
                entities[i] = ValueCodec.ResolveEntity(ctx.App.World, entArr[i], $"entities[{i}]");

            var layer = RenderJson.OptString(args, "layer") ?? "selection";
            var order = RenderJson.OptDouble(args, "order") ?? 0.0;
            SetLayer(ctx.App.World, layer, entities, color, winList, order);
            return new JsonObject();
        });
}
