using System.IO.Compression;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render;

/// <summary>
/// Drawing outside the Window Frames, in two halves. <see cref="DrawAsync"/> draws between Steps, once the pipelines
/// settled, on a render side checked live: screenshots, picks, <c>render.bake_reflection_probes</c> faces and thumbnails.
/// <see cref="CaptureTarget"/> is the texture such a draw goes into, checked live, read back and freed on the render side
/// that made it. The startup reflection probe bake uses only <see cref="CaptureTarget"/>: it draws its faces itself,
/// inside a Step's post-frame hook. Also PNG screenshot encoding, single-pixel <c>render.pick</c> (with Reversed-Z
/// world unprojection), and box <c>render.pick_rect</c> sorted by descending pixel coverage.
/// </summary>
public static class CaptureService
{
    public const int PreviewMaxSide = 256;
    private const uint SpriteBit = Path2dRenderer.SpritePickBit;

    private sealed record PickRequest((int X, int Y, int Width, int Height) Rect, IReadOnlyList<CameraView> Views);

    private static readonly ShaderSource PickShader = ShaderSource.RawShader(
        "icicle.pick",
        """
struct Region { offset: vec2i, size: vec2u, view: u32 }

@group(0) @binding(0) var<uniform> region: Region;
@group(0) @binding(1) var scene_id: texture_2d<u32>;
@group(0) @binding(2) var scene_depth: texture_depth_2d;

fn texel(position: vec4f, size: vec2u) -> vec2u {
  let pixel = vec2u(vec2i(position.xy) + region.offset);
  return (2u * pixel + 1u) * size / (2u * region.size);
}

fn picked(position: vec4f) -> u32 {
  let id = textureLoad(scene_id, texel(position, textureDimensions(scene_id)), 0).r;
  if (id == 0u) { discard; }
  return id;
}

@fragment fn flat_ids(@builtin(position) position: vec4f) -> @location(0) vec4u {
  return vec4u(picked(position), region.view, 0u, 0u);
}

@fragment fn deep_ids(@builtin(position) position: vec4f) -> @location(0) vec4u {
  let id = picked(position);
  let depth = textureLoad(scene_depth, texel(position, textureDimensions(scene_depth)), 0);
  return vec4u(id, region.view, bitcast<u32>(depth), 0u);
}
""" + FullscreenPass.VertexShader);

    /// <summary>Creates the internal <c>icicle.pick</c> View Feature used by <c>render.pick</c> and <c>render.pick_rect</c>.</summary>
    public static IViewFeature CreatePickFeature(GpuSession session) =>
        new DelegateViewFeature(
            "icicle.pick",
            setup: (graph, ctx) =>
            {
                if (!ctx.Options.TryGetValue("pick", out var raw) || raw is not PickRequest req) return;
                var (x, y, width, height) = req.Rect;
                var format = ctx.View.Target.Format;
                Span<int> regionData = stackalloc int[6];
                for (var i = 0; i < req.Views.Count; i++)
                {
                    var view = req.Views[i];
                    var (vx, vy, vw, vh) = view.Viewport;
                    var x0 = Math.Max(x, vx);
                    var y0 = Math.Max(y, vy);
                    var x1 = Math.Min(x + width, vx + vw);
                    var y1 = Math.Min(y + height, vy + vh);
                    var sceneId = graph.TryPublished<GraphTexture>(PublishedResources.SceneId, view.Id);
                    if (x1 <= x0 || y1 <= y0 || sceneId is null) continue;

                    GraphTexture? depth = format == GpuTextureFormat.Rgba32Uint
                        ? graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth, view.Id)
                        : null;
                    var entryPoint = depth.HasValue ? "deep_ids" : "flat_ids";
                    regionData[0] = x - vx;
                    regionData[1] = y - vy;
                    regionData[2] = vw;
                    regionData[3] = vh;
                    regionData[4] = i;
                    regionData[5] = 0;
                    var regBuf = graph.UploadBuffer<int>($"region {view.Id}", regionData);
                    var bindings = new Dictionary<uint, PassBinding>
                    {
                        [0] = GraphAccess.Read(regBuf, GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(sceneId.Value, GraphTextureUsage.Sampled),
                    };
                    if (depth.HasValue)
                        bindings[2] = GraphAccess.Read(depth.Value, GraphTextureUsage.Sampled);

                    FullscreenPass.Add(graph, session, new FullscreenPassSpec
                    {
                        Name = $"pick {view.Id}",
                        Key = $"icicle.pick/{entryPoint}/{format}",
                        Shader = static () => PickShader,
                        Fragment = new FragmentStageState
                        {
                            EntryPoint = entryPoint,
                            Targets = [new GpuColorTargetState { Format = format }],
                        },
                        Color = [ctx.Target],
                        Scissor = (x0 - x, y0 - y, x1 - x0, y1 - y0),
                        Bindings = bindings,
                    });
                }
            });

    /// <summary>
    /// Whether <paramref name="state"/> is still the live render side of <paramref name="world"/>: not rebuilding or failed,
    /// its device not lost, and not replaced by a rebuild.
    /// </summary>
    internal static bool IsLive(World world, RendererState state) =>
        !state.IsDown &&
        !state.Session.Device.Lost.IsCompleted &&
        world.GetObjectResource<Renderer>(Renderer.Resource) is { } renderer &&
        ReferenceEquals(Renderer.StateOf(renderer), state);

    private static void ThrowIfLost(App app, RendererState state)
    {
        if (!IsLive(app.World, state)) throw state.LostError();
    }

    // Capture code runs inside Inspection calls and resumes after awaits, so it enters the World the way their handlers do.
    private static InspectionContext AsCall(App app) => new(app, InspectionConnection.None);

    /// <summary>
    /// Runs <paramref name="draw"/> between Steps, up to 3 times until every pipeline it used had settled before it began, and
    /// again while it wants pages of Textures that were not there.
    /// Each run throws <see cref="RendererState.LostError"/> unless <paramref name="state"/> is still live before and after the draw,
    /// and BadState once the App's disposal began.
    /// </summary>
    internal static async Task DrawAsync(App app, RendererState state, Action draw)
    {
        var pipelines = state.Session.Pipelines;
        var pageRounds = 0;
        var frame = 0;
        for (var attempt = 0; ; attempt++)
        {
            var settledBefore = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in pipelines.Entries())
            {
                if (kv.Value.Status != PipelineStatus.Pending)
                    settledBefore.Add(kv.Key);
            }
            AsCall(app).BetweenSteps(() =>
            {
                ThrowIfLost(app, state);
                draw();
                frame = state.Pages.Streamer.Frame;
                state.Pages.Streamer.OnSubmitted();
                ThrowIfLost(app, state);
            });
            var needsRetry = false;
            foreach (var kv in pipelines.Entries())
            {
                if (kv.Value.Status == PipelineStatus.Pending || !settledBefore.Contains(kv.Key))
                {
                    needsRetry = true;
                    break;
                }
            }
            if (needsRetry && attempt < 2)
            {
                await pipelines.ReadyAsync().ConfigureAwait(false);
                continue;
            }
            // What a cutout shows depends on its pages, so the next draw can want others; a scene whose Textures keep taking
            // each other's room is left as it is after a few rounds.
            var settled = !await state.Pages.Streamer.SettleAsync(step => AsCall(app).BetweenSteps(step), frame).ConfigureAwait(false);
            if (settled || ++pageRounds == 8) return;
        }
    }

    /// <summary>
    /// Reads <paramref name="texture"/> back, or throws <see cref="RendererState.LostError"/> once <paramref name="state"/> or the texture is gone,
    /// and BadState once the App's disposal began. The check and the start of the read run between Steps.
    /// </summary>
    internal static Task<byte[]> ReadBackAsync(App app, RendererState state, IGpuTexture texture, GpuTextureRegion? region = null) =>
        AsCall(app).BetweenSteps(() =>
        {
            ThrowIfLost(app, state);
            if (!state.Session.IsLive(texture)) throw state.LostError();
            return state.Session.ReadTextureAsync(texture, region);
        });

    /// <summary>
    /// Captures the Views <paramref name="views"/> builds around a fresh <see cref="CaptureTarget"/> made from
    /// <paramref name="target"/> (<see cref="RenderGraph.Capture"/>), reads it back and frees it.
    /// </summary>
    internal static async Task<byte[]> CaptureAsync(
        App app,
        RendererState state,
        GpuTextureDescriptor target,
        Func<IGpuTexture, IReadOnlyList<RenderView>> views)
    {
        CaptureTarget? capture = null;
        try
        {
            await DrawAsync(app, state, () =>
            {
                capture ??= new CaptureTarget(app.World, state, target);
                state.Graph.Capture(views(capture.Texture));
            }).ConfigureAwait(false);
            return await AsCall(app).BetweenSteps(() => capture!.ReadAsync()).ConfigureAwait(false);
        }
        finally
        {
            capture?.Dispose();
        }
    }

    internal static string OwnedPath(string root, string name, string param)
    {
        if (string.IsNullOrEmpty(name) || name.StartsWith('/') || name.StartsWith('\\') || name.Contains("..", StringComparison.Ordinal))
            throw IcicleError.InvalidParams(param, "must be a safe relative path segment");
        return $"{root}/{name}.png";
    }

    private static IGpuTexture LastTarget(RendererState state, RenderWindow window)
    {
        if (state.IsDown) throw state.LostError();
        if (!state.Enabled)
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                "Rendering is disabled.",
                hint: "Call render.set_enabled {\"enabled\": true}, then app.step.");
        }
        if (!window.Enabled)
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                $"Window \"{window.Id}\" is disabled.",
                hint: $"Call render.set_enabled {{\"window\": \"{window.Id}\", \"enabled\": true}}, then app.step.");
        }
        if (window.LastTarget is { } t) return t;
        if (window.Id == "main") throw Renderer.NoFrameYet();
        throw new IcicleError(
            IcicleErrorCodes.BadState,
            $"Window \"{window.Id}\" had no View in the last frame.",
            hint: $"Set a View Override on it with render.set_view_override {{\"window\": \"{window.Id}\", ...}}, then call app.step.");
    }

    // Redraws the Views of window into a CaptureTarget. No Image Target is drawn or copied: the Views sample each image as
    // the last Window Frame left it, and the View named keep, when it draws into an image, draws into a target of its own.
    // read starts its readback between Steps.
    private static async Task<T> CapturedAsync<T>(
        App app,
        RendererState state,
        RenderWindow window,
        Func<CaptureTarget, Task<T>> read,
        (IGpuTexture Into, Func<PickRequest> Pick)? picking = null,
        string? keep = null,
        bool messages = false)
    {
        CaptureTarget? capture = null;
        CaptureTarget? kept = null;
        if (messages && state.ScreenOverlay is not null)
            await state.ScreenOverlay.ReadyAsync().ConfigureAwait(false);

        try
        {
            await DrawAsync(app, state, () =>
            {
                capture?.Dispose();
                kept?.Dispose();
                kept = null;
                var target = LastTarget(state, window);
                var rv = app.World.GetObjectResource<RenderViews>(RenderViews.Resource);
                var views = rv?.Views ?? [];

                capture = new CaptureTarget(app.World, state, new GpuTextureDescriptor
                {
                    Label = "capture",
                    Size = new GpuExtent3D(target.Width, target.Height, 1),
                    Format = GpuTextureFormat.Rgba8Unorm,
                    Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
                });
                var copy = capture.Texture;

                var again = new List<RenderView>();
                var rendered = false;
                foreach (var v in views)
                {
                    if (v.Window is not null && !string.Equals(v.Window, window.Id, StringComparison.Ordinal))
                        continue;
                    if (ReferenceEquals(v.Target, target))
                    {
                        again.Add((v with { Target = copy }).ToRenderView());
                        rendered = true;
                    }
                    else if (string.Equals(v.Id, keep, StringComparison.Ordinal))
                    {
                        kept = new CaptureTarget(app.World, state, new GpuTextureDescriptor
                        {
                            Label = "capture.view",
                            Size = new GpuExtent3D(v.Target.Width, v.Target.Height, 1),
                            Format = v.Target.Format,
                            Usage = v.Target.Usage,
                        });
                        again.Add((v with { Target = kept.Texture }).ToRenderView());
                    }
                    else
                    {
                        again.Add(v.ToRenderView());
                    }
                }

                var toRender = ImageTargets.ForCapture(again, state.Images);
                if (picking is { } pk)
                {
                    var pickPath = new RenderPath(
                        "icicle.pick",
                        ["icicle.pick"],
                        new Dictionary<string, object?>(StringComparer.Ordinal) { ["pick"] = pk.Pick() });
                    toRender.Add(new RenderView("pick", pickPath, pk.Into, new GpuColor(0, 0, 0, 0)));
                }

                state.Graph.Capture(toRender);
                if (messages)
                    state.ScreenOverlay?.Draw([(window, copy, rendered)]);
            }).ConfigureAwait(false);

            return await AsCall(app).BetweenSteps(() => read(capture!)).ConfigureAwait(false);
        }
        finally
        {
            capture?.Dispose();
            kept?.Dispose();
        }
    }

    private static async Task<(byte[] Bytes, IReadOnlyList<CameraView> Views)> PickTexelsAsync(
        App app,
        RendererState state,
        RenderWindow window,
        (int X, int Y, int Width, int Height) rect,
        GpuTextureFormat format,
        string? onlyView = null)
    {
        using var into = new CaptureTarget(app.World, state, new GpuTextureDescriptor
        {
            Label = "pick",
            Size = new GpuExtent3D((uint)rect.Width, (uint)rect.Height, 1),
            Format = format,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });
        IReadOnlyList<CameraView> pickedViews = [];
        PickRequest BuildPick()
        {
            var all = app.World.GetObjectResource<RenderViews>(RenderViews.Resource)?.Views ?? [];
            var filtered = new List<CameraView>();
            foreach (var v in all)
            {
                if (onlyView is null
                    ? string.Equals(v.Window, window.Id, StringComparison.Ordinal)
                    : string.Equals(v.Id, onlyView, StringComparison.Ordinal))
                {
                    filtered.Add(v);
                }
            }
            pickedViews = filtered;
            return new PickRequest(rect, filtered);
        }

        var bytes = await CapturedAsync(
            app,
            state,
            window,
            _ => into.ReadAsync(),
            picking: (into.Texture, BuildPick),
            keep: onlyView).ConfigureAwait(false);
        return (bytes, pickedViews);
    }

    private static CameraView ViewOf(App app, RendererState state, string id)
    {
        if (state.IsDown) throw state.LostError();
        if (!state.Enabled)
            throw new IcicleError(IcicleErrorCodes.BadState, "Rendering is disabled.");
        var views = app.World.GetObjectResource<RenderViews>(RenderViews.Resource)?.Views ?? [];
        foreach (var v in views)
        {
            if (string.Equals(v.Id, id, StringComparison.Ordinal)) return v;
        }
        throw IcicleError.UnknownName("View in the last frame", id, views.Select(static v => v.Id), "view", "render.view_info lists the Views.");
    }

    private static RenderWindow WindowFor(RendererState state, CameraView? view, string? windowId)
    {
        if (view?.Window is not null && windowId is not null && !string.Equals(view.Window, windowId, StringComparison.Ordinal))
            throw IcicleError.InvalidParams("view", $"renders to Window \"{view.Window}\", not \"{windowId}\"");
        return state.Windows.GetOrThrow(view?.Window ?? windowId ?? "main");
    }

    private static long CurrentFrame(World world) => world.GetResource(CoreResources.Time).Frame;

    private static void AddStaleIfNeeded(JsonObject obj, App app, RendererState state)
    {
        if (state.IsStale is null || !state.IsStale()) return;
        var frame = CurrentFrame(app.World);
        var hasDriver = app.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest) is not null;
        var next = hasDriver ? "the Driver renders it at the next frame" : "call app.step to render it";
        obj["stale"] = true;
        obj["hint"] = $"World changed since frame {frame}; {next}.";
    }

    /// <summary>
    /// What is drawn by that id. Something that belongs to an Entity without being one stands on it, as grass does on a ground: its foot is where
    /// that Entity is hit.
    /// </summary>
    private static (Entity Entity, string? SceneId, Vector3? Foot)? DecodePickId(World world, uint id)
    {
        if (id == 0u) return null;
        var slot = (int)((id & ~SpriteBit) - 1u);
        Entity? entity;
        Vector3? foot = null;
        if ((id & SpriteBit) != 0u)
        {
            entity = world.GetObjectResource<SpritePool>(SpritePool.Resource)?.EntityOf(slot);
        }
        else
        {
            var instances = world.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)?.Instances;
            var owner = instances?.OwnerOf(slot);
            entity = owner?.Entity;
            if (owner is { IsPart: true }) foot = instances!.OriginOf(slot);
        }
        if (entity is null || !world.Alive(entity.Value)) return null;
        var sceneId = world.GetObject<string>(entity.Value, CoreComponents.SceneId);
        return (entity.Value, sceneId, foot);
    }

    private static Vector3 Unproject(CameraView view, int x, int y, float depth)
    {
        var (vx, vy, vw, vh) = view.Viewport;
        float ndcX = ((x - vx + 0.5f) / vw) * 2f - 1f;
        float ndcY = 1f - ((y - vy + 0.5f) / vh) * 2f;
        var worldFromClip = ViewMath.Multiply(ViewMath.FromAffine(view.Transform), ViewMath.Invert(view.Projection));
        return ViewMath.Project(worldFromClip, new Vector3(ndcX, ndcY, depth));
    }

    /// <summary>Writes an image to a path on the Host; asked for before anything is drawn, as a Host may be unable to write files.</summary>
    internal static Func<string, RgbaImage, Task> ImageWriterOf(IHost host) =>
        (host as IRenderHost)?.WriteImageAsync
        ?? throw new IcicleError(IcicleErrorCodes.BadState, "The Host cannot write files.");

    public static InspectionMethodDefinition ScreenshotMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "render.screenshot",
        "Captures the last frame as a PNG file and returns its path, dimensions, pixelHash, meanColor, and optional base64 preview.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string" },
                ["path"] = new JsonObject { ["type"] = "string" },
                ["view"] = new JsonObject { ["type"] = "string" },
                ["window"] = new JsonObject { ["type"] = "string" },
                ["inline"] = new JsonObject { ["const"] = "preview" },
                ["messages"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        async (args, ctx) =>
        {
            var app = ctx.App;
            var writeImage = ImageWriterOf(app.Host);
            var state = Renderer.StateOf(app);
            var frame = CurrentFrame(app.World);
            var viewId = args.StringOrNull("view");
            var windowId = args.StringOrNull("window");
            var view = viewId is null ? null : ViewOf(app, state, viewId);
            var window = WindowFor(state, view, windowId);
            var name = args.StringOrNull("name") ?? (view is not null
                ? $"frame-{frame}-{view.Id}"
                : window.Id == "main"
                    ? $"frame-{frame}"
                    : $"frame-{frame}-{window.Id}");
            var path = args.StringOrNull("path") ?? OwnedPath(".icicle/out", name, "name");
            var inline = args.StringOrNull("inline");
            var messages = args.Bool("messages");

            static GpuTextureRegion RegionOf((int X, int Y, int Width, int Height) vp) =>
                new((uint)vp.X, (uint)vp.Y, (uint)vp.Width, (uint)vp.Height);

            // An Image Target View's image is read back as the last Window Frame left it, with no draw.
            var image = view is { Window: null }
                ? new RgbaImage(
                    view.Viewport.Width,
                    view.Viewport.Height,
                    await ReadBackAsync(app, state, view.Target, RegionOf(view.Viewport)).ConfigureAwait(false))
                : await CapturedAsync(
                    app,
                    state,
                    window,
                    async capture =>
                    {
                        var vp = view?.Viewport ?? (0, 0, (int)capture.Texture.Width, (int)capture.Texture.Height);
                        return new RgbaImage(vp.Width, vp.Height, await capture.ReadAsync(RegionOf(vp)).ConfigureAwait(false));
                    },
                    messages: messages).ConfigureAwait(false);

            await writeImage(path, image).ConfigureAwait(false);

            var data = image.Pixels;
            var pixels = Math.Max(1, image.Width * image.Height);
            var mean = new JsonArray();
            for (var c = 0; c < 4; c++)
            {
                long sum = 0;
                for (var i = c; i < data.Length; i += 4) sum += data[i];
                mean.Add((JsonNode?)JsonValue.Create((int)Math.Round((double)sum / pixels)));
            }

            var likelyBlank = true;
            for (var i = 4; i < data.Length; i++)
            {
                if (data[i] != data[i & 3]) { likelyBlank = false; break; }
            }

            var result = new JsonObject
            {
                ["name"] = name,
                ["frame"] = frame,
                ["view"] = view?.Id ?? "window",
                ["window"] = view is not null ? (view.Window is null ? null : JsonValue.Create(view.Window)) : JsonValue.Create(window.Id),
                ["path"] = path,
                ["width"] = image.Width,
                ["height"] = image.Height,
                ["pixelHash"] = Fnv1a.Hash64(data),
                ["likelyBlank"] = likelyBlank,
                ["meanColor"] = mean,
            };

            ctx.BetweenSteps(() =>
            {
                JsonObject? failed = null;
                foreach (var (key, info) in state.Session.Pipelines.Entries())
                {
                    if (info.Status != PipelineStatus.Failed) continue;
                    failed ??= new JsonObject();
                    var diagArr = new JsonArray();
                    foreach (var d in info.Diagnostics)
                    {
                        var diagObj = new JsonObject
                        {
                            ["message"] = d.Message,
                        };
                        if (d.Module is not null) diagObj["module"] = d.Module;
                        if (d.Line is int dl) diagObj["line"] = dl;
                        if (d.Column is int dc) diagObj["column"] = dc;
                        diagArr.Add((JsonNode?)diagObj);
                    }
                    failed[key] = diagArr;
                }
                if (failed is not null) result["failedPipelines"] = failed;

                AddStaleIfNeeded(result, app, state);
            });
            if (string.Equals(inline, "preview", StringComparison.Ordinal))
            {
                var small = RgbaImages.Shrink(image, PreviewMaxSide);
                var b64 = Convert.ToBase64String(PngCodec.Encode(small, CompressionLevel.Fastest));
                result["preview"] = new JsonObject
                {
                    ["width"] = small.Width,
                    ["height"] = small.Height,
                    ["base64"] = b64,
                };
            }
            return result;
        },
        writeParams: ["path"]);

    public static InspectionMethodDefinition PickMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "render.pick",
        "Returns the Entity drawn at pixel (x, y) of a Window (`main` by default) and world-space point if depth is present; null if none. Grass answers with the ground it grows on and the point where it does.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("x", "y"),
            ["properties"] = new JsonObject
            {
                ["x"] = new JsonObject { ["type"] = "integer" },
                ["y"] = new JsonObject { ["type"] = "integer" },
                ["window"] = new JsonObject { ["type"] = "string" },
                ["view"] = new JsonObject { ["type"] = "string" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = RenderJson.Strings("object", "null") },
        async (args, ctx) =>
        {
            var app = ctx.App;
            var state = Renderer.StateOf(app);
            var x = args.Integer("x");
            var y = args.Integer("y");
            var viewId = args.StringOrNull("view");
            var windowId = args.StringOrNull("window");
            var only = viewId is null ? null : ViewOf(app, state, viewId);
            var window = WindowFor(state, only, windowId);
            var target = only?.Target ?? LastTarget(state, window);

            if (x < 0 || x >= (int)target.Width)
                throw IcicleError.InvalidParams("x", $"must be in [0, {target.Width})");
            if (y < 0 || y >= (int)target.Height)
                throw IcicleError.InvalidParams("y", $"must be in [0, {target.Height})");

            var (bytes, views) = await PickTexelsAsync(app, state, window, (x, y, 1, 1), GpuTextureFormat.Rgba32Uint, only?.Id).ConfigureAwait(false);
            var u32 = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
            var f32 = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
            var id = u32.Length > 0 ? u32[0] : 0u;
            var viewIdx = u32.Length > 1 ? (int)u32[1] : 0;
            var depth = f32.Length > 2 ? f32[2] : 0f;

            return ctx.BetweenSteps<JsonNode?>(() =>
            {
                var hit = DecodePickId(app.World, id);
                var isStale = state.IsStale is not null && state.IsStale();
                if (hit is null)
                {
                    if (!isStale) return null;
                    var empty = new JsonObject { ["entity"] = null };
                    AddStaleIfNeeded(empty, app, state);
                    return empty;
                }

                var res = new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(hit.Value.Entity) };
                if (hit.Value.SceneId is not null) res["sceneId"] = hit.Value.SceneId;
                if (depth > 0f && viewIdx >= 0 && viewIdx < views.Count)
                {
                    var point = hit.Value.Foot ?? Unproject(views[viewIdx], x, y, depth);
                    res["point"] = RenderJson.Floats([point.X, point.Y, point.Z]);
                }
                AddStaleIfNeeded(res, app, state);
                return res;
            });
        });

    public static InspectionMethodDefinition PickRectMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "render.pick_rect",
        "Returns all Entities visible inside the rectangle (x, y, width, height) of a Window, ordered by descending pixel count.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("x", "y", "width", "height"),
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string", ["default"] = "main" },
                ["x"] = new JsonObject { ["type"] = "integer" },
                ["y"] = new JsonObject { ["type"] = "integer" },
                ["width"] = new JsonObject { ["type"] = "integer" },
                ["height"] = new JsonObject { ["type"] = "integer" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        async (args, ctx) =>
        {
            var app = ctx.App;
            var state = Renderer.StateOf(app);
            var x = args.Integer("x");
            var y = args.Integer("y");
            var width = args.Integer("width");
            var height = args.Integer("height");
            var window = state.Windows.GetOrThrow(args.String("window"));
            var target = LastTarget(state, window);

            if (x < 0 || x >= (int)target.Width)
                throw IcicleError.InvalidParams("x", $"must be in [0, {target.Width - 1}]");
            if (y < 0 || y >= (int)target.Height)
                throw IcicleError.InvalidParams("y", $"must be in [0, {target.Height - 1}]");
            if (width < 1 || width > (int)target.Width - x)
                throw IcicleError.InvalidParams("width", $"must be in [1, {target.Width - x}]");
            if (height < 1 || height > (int)target.Height - y)
                throw IcicleError.InvalidParams("height", $"must be in [1, {target.Height - y}]");

            var (bytes, _) = await PickTexelsAsync(app, state, window, (x, y, width, height), GpuTextureFormat.R32Uint).ConfigureAwait(false);
            var counts = new Dictionary<uint, int>();
            var order = new List<uint>();
            foreach (var id in MemoryMarshal.Cast<byte, uint>(bytes.AsSpan()))
            {
                if (id == 0u) continue;
                if (counts.TryGetValue(id, out var c)) counts[id] = c + 1;
                else { counts[id] = 1; order.Add(id); }
            }

            return ctx.BetweenSteps(() =>
            {
                var byEntity = new Dictionary<ulong, (Entity Entity, string? SceneId, int Pixels, int FirstSeen)>();
                var seen = 0;
                foreach (var id in order)
                {
                    var hit = DecodePickId(app.World, id);
                    if (hit is null) continue;
                    var px = counts[id];
                    var key = hit.Value.Entity.Raw;
                    if (byEntity.TryGetValue(key, out var cur))
                        byEntity[key] = (cur.Entity, cur.SceneId, cur.Pixels + px, cur.FirstSeen);
                    else
                        byEntity[key] = (hit.Value.Entity, hit.Value.SceneId, px, seen++);
                }

                var arr = new JsonArray();
                foreach (var entry in byEntity.Values.OrderByDescending(static e => e.Pixels).ThenBy(static e => e.FirstSeen))
                {
                    var item = new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(entry.Entity) };
                    if (entry.SceneId is not null) item["sceneId"] = entry.SceneId;
                    arr.Add((JsonNode?)item);
                }

                var res = new JsonObject { ["entities"] = arr };
                AddStaleIfNeeded(res, app, state);
                return res;
            });
        });
}
