using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.Fog;
using Icicle.Render.Materials;
using Icicle.Render.Textures;
using Icicle.Render.Upscale;

namespace Icicle.Render;

/// <summary>
/// Core render plugin managing <see cref="GpuSession"/> lifecycle, automatic device-loss rebuild
/// (replaying <see cref="Renderer.OnSession"/> without discarding the World), multi-window management,
/// <see cref="RenderGraph"/> construction, frame rendering, and all canonical <c>render.*</c> RPC methods.
/// </summary>
public static partial class RenderPlugin
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex WindowIdRegex();

    private sealed class WorldRuntime : IDisposable
    {
        // The device can be that of all Apps of the Host: what waits for it to be lost would hold this one for as long as it lives.
        public readonly CancellationTokenSource Over = new();
        public RendererState Current = null!;
        public ScreenText? ScreenText;
        public Task<GpuSession>? NextSession;
        public Task? Replay;
        public Action Advance = static () => { };
        public string? ScreenTextFailure;
        public readonly List<SessionSetup> Setups = [];

        public void Dispose()
        {
            Over.Cancel();
            ScreenText?.Dispose();
            Current?.Dispose();
            _ = NextSession?.ContinueWith(static t => t.Result.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }
    }

    private sealed class RendererFramePacing(Func<bool> ready) : IFramePacing
    {
        public bool Ready() => ready();
    }

    private sealed class WrappedViewFeature(IViewFeature inner, string id, IReadOnlyList<string> before, IReadOnlyList<string> after) : IViewFeature
    {
        public string Id { get; } = id;
        public IReadOnlyList<string>? Before => before.Count > 0 ? before : null;
        public IReadOnlyList<string>? After => after.Count > 0 ? after : null;
        public IReadOnlyList<string>? Publishes => inner.Publishes;
        public ScenePoint? Point => inner.Point;
        public void Setup(IGraphBuilder graph, ViewContext view) => inner.Setup(graph, view);
    }

    private sealed class WrappedFrameFeature(IFrameFeature inner, string id, IReadOnlyList<string> before, IReadOnlyList<string> after) : IFrameFeature
    {
        public string Id { get; } = id;
        public IReadOnlyList<string>? Before => before.Count > 0 ? before : null;
        public IReadOnlyList<string>? After => after.Count > 0 ? after : null;
        public IReadOnlyList<string>? Publishes => inner.Publishes;
        public void Setup(IGraphBuilder graph) => inner.Setup(graph);
    }

    private sealed class PostFrameHookList
    {
        private readonly Lock _gate = new();
        private readonly List<Action> _hooks = [];

        public IDisposable Add(Action hook)
        {
            lock (_gate) _hooks.Add(hook);
            return new HookSubscription(this, hook);
        }

        private void Remove(Action hook)
        {
            lock (_gate) _hooks.Remove(hook);
        }

        public void RunAll()
        {
            Action[]? snapshot;
            lock (_gate)
            {
                if (_hooks.Count == 0) return;
                snapshot = _hooks.Count == 1 ? [_hooks[0]] : [.. _hooks];
            }
            for (var i = 0; i < snapshot.Length; i++)
                snapshot[i]();
        }

        private sealed class HookSubscription(PostFrameHookList list, Action hook) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    list.Remove(hook);
            }
        }
    }

    private static readonly ConditionalWeakTable<World, WorldRuntime> Runtimes = new();
    private static readonly ConditionalWeakTable<World, PostFrameHookList> PostFrameHooks = new();
    private static readonly QueryTerm[] CameraTerms = [QueryTerm.Read(CameraComponents.Camera)];

    /// <summary>Registers a hook invoked at the end of <see cref="RenderFrameSystem"/> while <see cref="App"/> still holds its step gate.</summary>
    internal static IDisposable AddPostFrameHook(World world, Action hook)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(hook);
        return PostFrameHooks.GetOrCreateValue(world).Add(hook);
    }

    private static void ConfigurePresentation(IPresentationTarget? target, GpuSession session)
    {
        target?.Configure(session.Device, GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc);
    }

    private static WindowSize CheckSize(RendererState state, int width, int height)
    {
        var max = (int)state.Session.Device.Limits.MaxTextureDimension2D;
        if (width < 1 || width > max) throw IcicleError.InvalidParams("width", $"must be in [1, {max}]");
        if (height < 1 || height > max) throw IcicleError.InvalidParams("height", $"must be in [1, {max}]");
        return new WindowSize(width, height);
    }

    private static JsonObject SerializePath(RenderPath path)
    {
        var obj = new JsonObject
        {
            ["id"] = path.Id,
            ["kind"] = path.Kind.ToWireName(),
            ["features"] = RenderJson.Strings(path.Features),
        };
        if (path.Options is { Count: > 0 })
        {
            var opts = new JsonObject();
            foreach (var (k, v) in path.Options)
                opts[k] = ToJsonNode(v);
            obj["options"] = opts;
        }
        return obj;
    }

    private static JsonNode? ToJsonNode(object? value) => value switch
    {
        null => null,
        JsonNode jn => jn.DeepClone(),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        uint u => JsonValue.Create(u),
        long l => JsonValue.Create(l),
        float f => JsonValue.Create(f),
        double d => JsonValue.Create(d),
        _ => JsonValue.Create(value.ToString()),
    };

    private static Dictionary<string, object?>? ParseOptions(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in obj)
        {
            map[k] = v switch
            {
                null => null,
                _ when JsonSchemaValidator.TryGetBool(v, out var b) => b,
                _ when JsonSchemaValidator.TryGetInt64(v, out var l) => l,
                _ when JsonSchemaValidator.TryGetDouble(v, out var d) => d,
                _ when JsonSchemaValidator.TryGetString(v, out var s) => s,
                _ => v.DeepClone(),
            };
        }
        return map;
    }

    private static JsonObject SerializeSnapshot(GraphSnapshot snap)
    {
        var viewsArr = new JsonArray();
        foreach (var v in snap.Views)
        {
            var vo = new JsonObject
            {
                ["id"] = v.Id,
                ["path"] = v.Path,
                ["features"] = RenderJson.Strings(v.Features),
            };
            if (v.Ties is { Count: > 0 }) vo["ties"] = RenderJson.Strings(v.Ties);
            viewsArr.Add((JsonNode?)vo);
        }

        var passesArr = new JsonArray();
        foreach (var p in snap.Passes)
        {
            var accArr = new JsonArray();
            foreach (var a in p.Accesses)
            {
                var ao = new JsonObject
                {
                    ["resource"] = a.Resource,
                    ["usage"] = a.Usage,
                    ["access"] = a.Access,
                };
                if (a.Load is { } lo) ao["load"] = lo.ToString().ToLowerInvariant();
                if (a.Store is { } st) ao["store"] = st.ToString().ToLowerInvariant();
                accArr.Add((JsonNode?)ao);
            }
            var bucketsObj = new JsonObject();
            if (p.DrawBuckets is not null)
            {
                foreach (var (bk, bc) in p.DrawBuckets) bucketsObj[bk] = bc;
            }
            var po = new JsonObject
            {
                ["id"] = p.Id,
                ["kind"] = p.Kind.ToString().ToLowerInvariant(),
                ["feature"] = p.Feature,
                ["view"] = p.View,
                ["draws"] = p.Draws,
                ["dispatches"] = p.Dispatches,
                ["accesses"] = accArr,
            };
            po["culled"] = p.Culled;
            if (bucketsObj.Count > 0) po["drawBuckets"] = bucketsObj;
            passesArr.Add((JsonNode?)po);
        }

        var resArr = new JsonArray();
        foreach (var r in snap.Resources)
        {
            var sArr = new JsonArray();
            foreach (var d in r.Size) sArr.Add((JsonNode?)JsonValue.Create(d));
            var ro = new JsonObject
            {
                ["name"] = r.Name,
                ["type"] = r.Type.ToString().ToLowerInvariant(),
                ["kind"] = r.Kind.ToString().ToLowerInvariant(),
                ["size"] = sArr,
                ["usage"] = RenderJson.Strings(r.Usage),
                ["output"] = r.Output,
            };
            if (r.Format is { } fmt) ro["format"] = fmt.ToString();
            if (r.PoolSlot is int ps) ro["poolSlot"] = ps;
            resArr.Add((JsonNode?)ro);
        }

        var pipeObj = new JsonObject();
        foreach (var (pk, pv) in snap.Pipelines)
        {
            var diagArr = new JsonArray();
            if (pv.Diagnostics is not null)
            {
                foreach (var d in pv.Diagnostics)
                {
                    var dobj = new JsonObject { ["message"] = d.Message };
                    if (d.Module is not null) dobj["module"] = d.Module;
                    if (d.Line is int dl) dobj["line"] = dl;
                    if (d.Column is int dc) dobj["column"] = dc;
                    diagArr.Add((JsonNode?)dobj);
                }
            }
            pipeObj[pk] = new JsonObject
            {
                ["status"] = pv.Status.ToString().ToLowerInvariant(),
                ["diagnostics"] = diagArr,
            };
        }

        return new JsonObject
        {
            ["views"] = viewsArr,
            ["passes"] = passesArr,
            ["resources"] = resArr,
            ["pipelines"] = pipeObj,
        };
    }

    public static SystemDefinition ExtractTargetsSystem { get; } = SystemDefinition.Define(
        "icicle.render.targets",
        on: CoreSchedules.Extract,
        before: ["icicle.views.extract"],
        pinned: true,
        paramsMap: new() { ["world"] = SystemParam.World() },
        run: static ctx =>
        {
            var world = ctx.World;
            if (Runtimes.TryGetValue(world, out var runtime)) runtime.Advance();
            var renderer = world.GetObjectResource<Renderer>(Renderer.Resource);
            var views = world.GetObjectResource<RenderViews>(RenderViews.Resource);
            if (renderer is null || views is null) return;
            var state = Renderer.StateOf(renderer);
            if (state.IsDown || !state.Enabled)
            {
                views.Enabled = false;
                return;
            }
            views.Enabled = true;

            var winTextures = new Dictionary<string, IGpuTexture>(StringComparer.Ordinal);
            foreach (var w in state.Windows.All)
            {
                if (!w.Enabled) continue;
                if (w.Id != "main" && !views.HasOverride(w.Id)) continue;
                if (w.TryEnsureTexture(state.Session) is { } tex)
                    winTextures[w.Id] = tex;
            }

            var main = state.Windows.GetOrThrow("main");
            var fallback = main.PendingResize ?? main.Size;
            var maxDim = (int)state.Session.Device.Limits.MaxTextureDimension2D;
            var imageSizes = new Dictionary<int, (Entity Camera, uint Width, uint Height)>();
            world.Query(new QuerySpec(CameraTerms)).ForEach((cam, row) =>
            {
                var target = row.GetField<string>(CameraComponents.Camera, "target");
                if (!string.Equals(target, "image", StringComparison.Ordinal)) return;
                var imgId = (int)row.GetField<uint>(CameraComponents.Camera, "image");
                var rw = (int)row.GetField<uint>(CameraComponents.Camera, "width");
                var rh = (int)row.GetField<uint>(CameraComponents.Camera, "height");
                var w = rw > 0 ? rw : fallback.Width;
                var h = rh > 0 ? rh : fallback.Height;
                if (imageSizes.TryGetValue(imgId, out var prev) && (prev.Width != (uint)w || prev.Height != (uint)h))
                {
                    throw new InvalidOperationException(
                        $"Cameras {prev.Camera} and {cam} give image {imgId} different sizes: {prev.Width}x{prev.Height} and {w}x{h}.");
                }
                if (w > maxDim || h > maxDim)
                {
                    throw new InvalidOperationException(
                        $"Camera {cam} gives image {imgId} a size of {w}x{h}, past the device's largest texture of {maxDim}.");
                }
                imageSizes[imgId] = (cam, (uint)w, (uint)h);
            });

            var placed = state.PlaceImages(imageSizes.ToDictionary(static kv => kv.Key, static kv => (kv.Value.Width, kv.Value.Height)));
            views.Targets = new ViewTargets(winTextures, [.. state.Paths.Values], placed);
        });

    public static SystemDefinition RenderFrameSystem { get; } = SystemDefinition.Define(
        "icicle.render.frame",
        on: CoreSchedules.Render,
        pinned: true,
        paramsMap: new() { ["world"] = SystemParam.World(), ["log"] = SystemParam.Log() },
        run: static ctx =>
        {
            var world = ctx.World;
            var renderer = world.GetObjectResource<Renderer>(Renderer.Resource);
            var views = world.GetObjectResource<RenderViews>(RenderViews.Resource);
            if (renderer is null || views is null) return;
            var state = Renderer.StateOf(renderer);

            if (state.Notices.Count > 0)
            {
                var copy = state.Notices.ToArray();
                state.Notices.Clear();
                foreach (var (level, msg, data) in copy)
                {
                    switch (level)
                    {
                        case LogLevel.Warn: ctx.Logger.Warn(msg, data); break;
                        case LogLevel.Error: ctx.Logger.Error(msg, data); break;
                        default: ctx.Logger.Info(msg, data); break;
                    }
                }
            }

            foreach (var (key, reasons) in state.Session.Pipelines.TakeFailures())
                ctx.Logger.Error($"What the pipeline \"{key}\" draws is missing: {string.Join("; ", reasons.Select(static r => r.Module is null ? r.Message : $"{r.Module} line {r.Line}: {r.Message}"))}");

            if (state.IsDown)
            {
                if (state.FirstPicture is { } waits && state.Failed is null)
                {
                    waits.Wait();
                    // What asked for a frame before the Game stood still was not heard.
                    Again();
                }
                else if (state.FirstPicture is { } never)
                {
                    state.FirstPicture = null;
                    never.GiveUp(state.LostError().Message);
                }
                return;
            }
            if (!state.Enabled) return;

            foreach (var w in state.Windows.All)
                w.LastTarget = views.Targets.Windows.TryGetValue(w.Id, out var tex) ? tex : null;

            state.FirstPicture?.Begin(state.Session.Pipelines);
            var advances = !views.Redraws(world);
            int? step = advances && world.GetObjectResource<StepNumber>(CoreResources.StepNumber) is { } sn
                ? (int)sn.Value
                : null;
            var renderViews = new RenderView[views.Views.Count];
            for (var i = 0; i < views.Views.Count; i++) renderViews[i] = views.Views[i].ToRenderView();
            state.Graph.Render(
                ImageTargets.WithImageCopies(renderViews, state.Images),
                new RenderFrameOptions { Advances = advances, Stats = state.FrameStats, Step = step });
            world.GetObjectResource<AssetResidency>(AssetResidency.Resource)?.Streamer.OnSubmitted();
            state.Pages.Streamer.OnSubmitted();

            var overlayTargets = new List<(RenderWindow, IGpuTexture, bool)>();
            foreach (var w in state.Windows.All)
            {
                if (w.LastTarget is not { } tex) continue;
                var rendered = views.Views.Any(v => ReferenceEquals(v.Target, tex));
                overlayTargets.Add((w, tex, rendered));
            }
            if (overlayTargets.Count > 0)
                state.ScreenOverlay?.Draw(overlayTargets);
            if (state.SplashScreen is { } splash && state.Windows.All.FirstOrDefault(static w => w.Presented is not null)?.LastTarget is { } shown && !splash.DrawFading(shown))
            {
                splash.Dispose();
                state.SplashScreen = null;
            }

            foreach (var w in state.Windows.All)
            {
                if (w.LastTarget is not null) w.Presented?.Present();
            }

            var converging = advances && views.FrameRendered(world);
            state.Frames++;
            state.Draws = state.Graph.DrawCount;
            state.Dispatches = state.Graph.DispatchCount;
            state.Passes = state.Graph.RecordedPassCount;

            if (PostFrameHooks.TryGetValue(world, out var postFrameHooks))
                postFrameHooks.RunAll();

            if (converging) world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
            void Again()
            {
                views.InputsChanged();
                world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
            }
            if (state.FirstPicture is { } first)
            {
                if (overlayTargets.Count > 0 && first.End(state.Session.Pipelines, Again))
                {
                    state.FirstPicture = null;
                    state.SplashScreen?.Uncover();
                }
            }
            else if (state.Session.Pipelines.HasPending)
            {
                _ = state.Session.Pipelines.ReadyAsync().ContinueWith(_ => Again(), TaskScheduler.Default);
            }
        });

    public static InspectionMethodDefinition SetWindowSizeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_window_size",
        "Resizes a Window (`main` by default) from the next frame without changing the World.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("width", "height"),
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string", ["default"] = "main" },
                ["width"] = new JsonObject { ["type"] = "integer" },
                ["height"] = new JsonObject { ["type"] = "integer" },
                ["scaleFactor"] = new JsonObject { ["type"] = "number", ["exclusiveMinimum"] = 0, ["description"] = "Pixels for each unit of the interface; left out, it stays." },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var state = Renderer.StateOf(ctx.App);
            var size = CheckSize(state, args.Integer("width"), args.Integer("height"));
            var win = state.Windows.GetOrThrow(args.String("window"));
            win.PendingResize = size;
            win.Presented?.RequestResize((uint)size.Width, (uint)size.Height, args.FloatOrNull("scaleFactor"));
            return new JsonObject();
        });

    public static InspectionMethodDefinition SetEnabledMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_enabled",
        "Stops or restarts rendering globally or for a specific Window without changing the World.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("enabled"),
            ["properties"] = new JsonObject
            {
                ["enabled"] = new JsonObject { ["type"] = "boolean" },
                ["window"] = new JsonObject { ["type"] = "string" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var state = Renderer.StateOf(ctx.App);
            var enabled = args.Bool("enabled");
            var win = args.StringOrNull("window");
            if (win is null) state.Enabled = enabled;
            else state.Windows.GetOrThrow(win).Enabled = enabled;
            return new JsonObject();
        });

    public static InspectionMethodDefinition AddWindowMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.add_window",
        $"Adds a Window (up to {WindowManager.MaxWindows} total, including main). No-op if already present.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("window"),
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string" },
                ["width"] = new JsonObject { ["type"] = "integer" },
                ["height"] = new JsonObject { ["type"] = "integer" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var state = Renderer.StateOf(Renderer.LiveOf(ctx.App));
            var id = args.String("window");
            if (!WindowIdRegex().IsMatch(id))
                throw IcicleError.InvalidParams("window", "must match ^[a-z0-9][a-z0-9-]{0,31}$");
            if (state.Windows.TryGet(id, out _)) return new JsonObject();
            if (state.Windows.Count >= WindowManager.MaxWindows)
            {
                throw new IcicleError(
                    IcicleErrorCodes.BadState,
                    $"The App has {WindowManager.MaxWindows} Windows, as many as it may.",
                    hint: "Remove one with render.remove_window first.");
            }
            var rh = ctx.App.Host as IRenderHost;
            IPresentationTarget? presented = null;
            rh?.PresentationTargets?.TryGetValue(id, out presented);
            var main = state.Windows.GetOrThrow("main");
            var fallback = presented is { Width: > 0 }
                ? new WindowSize((int)presented.Width, (int)presented.Height)
                : (main.PendingResize ?? main.Size);
            var size = CheckSize(
                state,
                args.IntegerOrNull("width") ?? fallback.Width,
                args.IntegerOrNull("height") ?? fallback.Height);
            presented?.RequestResize((uint)size.Width, (uint)size.Height);
            ConfigurePresentation(presented, state.Session);
            state.Windows.Add(id, size, presented);
            return new JsonObject();
        });

    public static InspectionMethodDefinition RemoveWindowMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.remove_window",
        "Removes a Window added via render.add_window along with its View Override, View Mode, and grid.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("window"),
            ["properties"] = new JsonObject { ["window"] = new JsonObject { ["type"] = "string" } },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var state = Renderer.StateOf(ctx.App);
            var id = args.String("window");
            if (id == "main")
                throw IcicleError.InvalidParams("window", "is the main Window, which cannot be removed");
            var win = state.Windows.GetOrThrow(id);
            win.Presented?.Unconfigure();
            state.Windows.Remove(id);
            state.ScreenLayouts.Remove(id);
            state.ScreenOverlay?.Forget(id);
            RenderViewsPlugin.ViewsOf(ctx.App).RemoveWindow(id);
            return new JsonObject();
        });

    public static InspectionMethodDefinition ReadyMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "render.ready",
        "Resolves once every pipeline requested so far has compiled or failed.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static async (_, ctx) =>
        {
            await Renderer.Of(ctx.App).Session.Pipelines.ReadyAsync().ConfigureAwait(false);
            return new JsonObject();
        });

    public static InspectionMethodDefinition ShadingModelsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.shading_models",
        "Lists every enabled Shading Model as <id>@<version> with its Material JSON Schema, plus the default id. Answers without a GPU.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) =>
        {
            var arr = new JsonArray();
            var ids = new List<string>();
            foreach (var entry in ctx.App.Registry.GetEntries(ShadingModelDefinition.RegistryKind))
            {
                if (!entry.Enabled) continue;
                var m = entry.Value;
                var id = $"{m.Id}@{m.Version}";
                ids.Add(id);
                arr.Add((JsonNode?)new JsonObject
                {
                    ["id"] = id,
                    ["schema"] = MaterialCodec.JsonSchemaOf(m),
                });
            }
            var hasFp = ctx.App.Registry.GetEntries(RenderPathEntry.RegistryKind)
                .Any(static e => e.Enabled && e.Id == "icicle.forwardPlus");
            var prefix = hasFp ? "icicle.pbr@" : "icicle.unlit@";
            var def = ids.FirstOrDefault(id => id.StartsWith(prefix, StringComparison.Ordinal)) ?? string.Empty;
            return new JsonObject
            {
                ["models"] = arr,
                ["default"] = def,
            };
        });

    public static InspectionMethodDefinition GraphSnapshotMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.graph_snapshot",
        "The Graph Snapshot of the last rendered frame: Views, passes, draw/dispatch counts, resources, and pipeline statuses.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) =>
        {
            var state = Renderer.StateOf(Renderer.RenderingOf(ctx.App));
            if (!state.Windows.All.Any(static w => w.LastTarget is not null))
                throw Renderer.NoFrameYet();
            return SerializeSnapshot(state.Graph.Snapshot());
        });

    public static InspectionMethodDefinition FrameStatsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.frame_stats",
        "Frame rate and GPU frame time over the last second of window frames, or gpuUnavailable when there is none (unsupported or no_samples), live GPU buffer and texture memory (estimated), and Capability Tier.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) =>
        {
            var state = Renderer.StateOf(Renderer.LiveOf(ctx.App));
            var s = state.FrameStats.Read();
            var obj = new JsonObject
            {
                ["sampleMs"] = s.SampleMs,
                ["completedFps"] = s.CompletedFps,
                ["inFlight"] = s.InFlight,
                ["gpuSamples"] = s.GpuSamples,
                ["tier"] = state.Session.Tier.ToString(),
            };
            if (s.RequestedFps is double rf) obj["requestedFps"] = rf;
            if (s.GpuFrameMs is double gt) obj["gpuFrameMs"] = gt;
            if (s.GpuUnavailable is { } why) obj["gpuUnavailable"] = why == GpuUnavailableReason.Unsupported ? "unsupported" : "no_samples";
            var memory = state.Session.Stats();
            obj["gpuMemory"] = new JsonObject
            {
                ["buffers"] = memory.Buffers,
                ["bufferBytes"] = memory.BufferBytes,
                ["textures"] = memory.Textures,
                ["textureBytes"] = memory.TextureBytes,
            };
            return obj;
        });

    public static InspectionMethodDefinition DeviceInfoMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.device_info",
        "The GPU adapter metadata, native graphics backend, and Capability Tier.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) =>
        {
            var state = Renderer.StateOf(Renderer.LiveOf(ctx.App));
            var info = state.Session.Device.AdapterInfo;
            var rh = ctx.App.Host as IRenderHost;
            return new JsonObject
            {
                ["adapter"] = new JsonObject
                {
                    ["vendor"] = info.Vendor,
                    ["architecture"] = info.Architecture,
                    ["device"] = info.Device,
                    ["description"] = info.Description,
                    ["fallback"] = info.IsFallbackAdapter,
                },
                ["backend"] = rh?.GpuBackend ?? "unknown",
                ["tier"] = state.Session.Tier.ToString(),
            };
        });

    public static InspectionMethodDefinition GpuProfilesMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.gpu_profiles",
        "Reads GPU timing profiles of up to 300 recent timed frames from a cursor.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["since"] = new JsonObject { ["type"] = "integer", ["default"] = 0 },
                ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var state = Renderer.StateOf(ctx.App);
            var read = state.GpuProfiles.Kept.ReadSince(args.Integer("since"), args.IntegerOrNull("limit") ?? int.MaxValue);
            var arr = new JsonArray();
            foreach (var r in read.Records)
            {
                var po = new JsonObject
                {
                    ["step"] = r.Step,
                    ["ms"] = r.Ms,
                    ["quantized"] = r.Quantized,
                };
                if (r.Passes is { Count: > 0 })
                {
                    var pa = new JsonArray();
                    foreach (var p in r.Passes)
                    {
                        pa.Add((JsonNode?)new JsonObject
                        {
                            ["id"] = p.Id,
                            ["feature"] = p.Feature,
                            ["view"] = p.View,
                            ["startMs"] = p.StartMs,
                            ["ms"] = p.Ms,
                        });
                    }
                    po["passes"] = pa;
                }
                arr.Add((JsonNode?)po);
            }
            var obj = new JsonObject
            {
                ["cursor"] = read.Cursor,
                ["profiles"] = arr,
                ["passTiming"] = state.GpuProfiles.PassTiming,
            };
            if (!state.Session.Device.Features.Contains("timestamp-query"))
                obj["gpuUnavailable"] = "unsupported";
            return obj;
        });

    public static InspectionMethodDefinition SetPassTimingMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_pass_timing",
        "Enables or disables per-pass GPU timestamp queries on window frames.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("enabled"),
            ["properties"] = new JsonObject { ["enabled"] = new JsonObject { ["type"] = "boolean" } },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            Renderer.StateOf(ctx.App).GpuProfiles.PassTiming = args.Bool("enabled");
            return new JsonObject();
        });

    public static InspectionMethodDefinition GetPathMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.get_path",
        "Returns a Render Path's active Render Features and options.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("id"),
            ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string" } },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var state = Renderer.StateOf(ctx.App);
            var id = args.String("id");
            if (!state.Paths.TryGetValue(id, out var path))
                throw IcicleError.UnknownName("Render Path", id, state.Paths.Keys, "id");
            return SerializePath(path);
        });

    public static InspectionMethodDefinition SetPathMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_path",
        "Replaces a registered Render Path's features and options for subsequent frames.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("id", "features"),
            ["properties"] = new JsonObject
            {
                ["id"] = new JsonObject { ["type"] = "string" },
                ["features"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                ["options"] = new JsonObject { ["type"] = "object" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var state = Renderer.StateOf(ctx.App);
            var id = args.String("id");
            if (!state.Paths.TryGetValue(id, out var path))
                throw IcicleError.UnknownName("Render Path", id, state.Paths.Keys, "id");
            var features = args.Strings("features");
            for (var i = 0; i < features.Length; i++)
            {
                if (!state.Features.Contains(features[i], StringComparer.Ordinal))
                    throw IcicleError.UnknownName("Render Feature", features[i], state.Features, $"features[{i}]");
            }
            var next = path with { Features = features, Options = ParseOptions(args.Json("options")) };
            state.Paths[id] = next;
            return SerializePath(next);
        });

    public static InspectionMethodDefinition PathsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.paths",
        "Lists every registered Render Path and every registered Render Feature id. Answers without a GPU.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) =>
        {
            var pathsArr = new JsonArray();
            var renderer = ctx.App.World.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is not null)
            {
                var state = Renderer.StateOf(renderer);
                foreach (var p in state.Paths.Values) pathsArr.Add((JsonNode?)SerializePath(p));
                return new JsonObject
                {
                    ["paths"] = pathsArr,
                    ["features"] = RenderJson.Strings(state.Features),
                };
            }
            foreach (var path in RenderPathEntry.All(ctx.App.Registry)) pathsArr.Add((JsonNode?)SerializePath(path));
            var featIds = ctx.App.Registry.GetEntries(RenderFeatureEntry.RegistryKind)
                .Where(static e => e.Enabled)
                .Select(static e => e.Id);
            return new JsonObject
            {
                ["paths"] = pathsArr,
                ["features"] = RenderJson.Strings(featIds),
            };
        });

    public static InspectionMethodDefinition LightingInfoMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.lighting_info",
        "Returns active lighting (sun/hemisphere), dynamic light count, shadow settings, sky environment, and post-process state.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) =>
        {
            var extracted = ctx.App.World.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting);
            var scene = ctx.App.World.GetObjectResource<Lighting>(SceneLightingResources.SceneLighting) ?? Lighting.Default;
            var lighting = extracted?.OverridesLighting == true ? extracted.Lighting : scene;
            var obj = new JsonObject
            {
                ["lighting"] = new JsonObject
                {
                    ["sunDirection"] = RenderJson.Floats(lighting.SunDirection),
                    ["sunColor"] = RenderJson.Floats(lighting.SunColor),
                    ["sky"] = RenderJson.Floats(lighting.Sky),
                    ["ground"] = RenderJson.Floats(lighting.Ground),
                },
                ["overridesLighting"] = extracted?.OverridesLighting ?? false,
                ["lightCount"] = extracted?.LightCount ?? 0,
                ["castShadows"] = extracted?.CastShadows ?? true,
            };
            if (extracted?.SunShadow is { } shadow)
            {
                obj["shadowDistance"] = shadow.Distance;
                obj["shadowCascades"] = shadow.Cascades;
                obj["sourceAngle"] = shadow.SourceAngle;
                obj["virtualShadows"] = shadow.Virtual;
            }
            if (extracted?.Sky is { } sky) obj["sky"] = sky.ToJson(ctx.App.World);
            if (extracted?.PostProcess is { } post) obj["postProcess"] = post.ToJson(ctx.App.World);
            return obj;
        });

    // A Project is played on any GPU, so it names no upscaler that needs a certain one; "auto" takes that where there is one.
    private static readonly string[] ProjectUpscalers = ["none", "auto", "tsr", "wgsl-fsr", "wgsl-fsr1"];

    /// <summary>Opens the windows and draws what the Cameras see; every game has it without asking.</summary>
    public static PluginDefinition Plugin { get; } = new(
        "icicle.render",
        icon: "camera",
        requires: [RenderViewsPlugin.Plugin],
        config: JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["upscaler"] = JsonSchemaValidator.EnumSchema(ProjectUpscalers).WithDefault("none").WithDescription("Draws the 3D picture with fewer pixels, scales it up and smooths its edges. Auto takes the one of the GPU, or TSR without one. Without an upscaler every pixel is drawn and nothing is smoothed."),
            ["quality"] = JsonSchemaValidator.EnumSchema([.. UpscaleMath.QualityNames]).WithDefault(UpscaleQuality.Quality.ToWireName()).WithDescription("How large the picture is drawn before it is scaled up. Quality draws two thirds of the width and height, Performance half. Native AA draws every pixel and only smooths the edges."),
            ["sharpness"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1, ["default"] = 0 }.WithDescription("How much the picture is sharpened after it was scaled up. 0 does not sharpen it."),
            ["width"] = JsonSchemaValidator.IntegerSchema(1, int.MaxValue).WithDefault(1280).WithDescription("The width of the picture in a run without a window. A window has its own size."),
            ["height"] = JsonSchemaValidator.IntegerSchema(1, int.MaxValue).WithDefault(720).WithDescription("The height of the picture in a run without a window. A window has its own size."),
        }),
        register:
        [
            Renderer.Resource,
            SceneLightingResources.SceneLighting,
            SceneLightingResources.ExtractedLighting,
            DebugDrawFeature.Entry,
            DebugDrawFeature.DebugDrawMethod,
            HighlightFeature.Entry,
            HighlightFeature.SetHighlightMethod,
            ViewModeFeature.Entry,
            GridFeature.Entry,
            RenderFeatureEntry.Define(
                UpscaleFeature.FeatureId,
                static ctx => UpscaleFeature.Create(
                    ctx.Session,
                    SceneLightingResources.FromWorld(ctx.World),
                    (ctx.Host as IRenderHost)?.Upscaler),
                runsIn: RenderPathKind.Scene3D),
            BoundsMethod.Definition,
            CaptureService.ScreenshotMethod,
            CaptureService.PickMethod,
            CaptureService.PickRectMethod,
            ReadyMethod,
            GraphSnapshotMethod,
            FrameStatsMethod,
            DeviceInfoMethod,
            GpuProfilesMethod,
            SetPassTimingMethod,
            Thumbnailers.ThumbnailMethod,
            ShadingModelsMethod,
            GetPathMethod,
            SetPathMethod,
            PathsMethod,
            LightingInfoMethod,
            RenderFeatureEntry.Define("icicle.image", static ctx => ImageTargets.CreateCopyFeature(() => ctx.World.GetObjectResource<Renderer>(Renderer.Resource)!.Pages)),
            RenderFeatureEntry.Define(
                AoFeature.FeatureId,
                static ctx => AoFeature.Create(ctx.Session, SceneLightingResources.FromWorld(ctx.World)),
                runsIn: RenderPathKind.Scene3D),
            RenderFeatureEntry.Define(
                ScreenReflections.FeatureId,
                static ctx => ScreenReflections.Create(ctx.Session, SceneLightingResources.FromWorld(ctx.World)),
                runsIn: RenderPathKind.Scene3D),
            RenderFeatureEntry.Define(
                ScreenLight.FeatureId,
                static ctx => ScreenLight.Create(ctx.Session, SceneLightingResources.FromWorld(ctx.World)),
                runsIn: RenderPathKind.Scene3D),
            RenderFeatureEntry.Define(
                VolumetricFog.FeatureId,
                static ctx => VolumetricFog.Create(ctx.Session, SceneLightingResources.FromWorld(ctx.World)),
                runsIn: RenderPathKind.Scene3D),
            RenderFeatureEntry.Define(
                MotionVectorsFeature.FeatureId,
                static ctx => MotionVectorsFeature.Create(
                    ctx.Session,
                    SceneLightingResources.FromWorld(ctx.World),
                    () => ctx.World.GetObjectResource<Deform.Deformer>(DeformExtractPlugin.DeformerResource)),
                runsIn: RenderPathKind.Scene3D),
            RenderFeatureEntry.Define(
                SkyFeature.FeatureId,
                static ctx => SkyFeature.Create(
                    ctx.Session,
                    SceneLightingResources.FromWorld(ctx.World),
                    () => ctx.World.GetObjectResource<Renderer>(Renderer.Resource)),
                runsIn: RenderPathKind.Scene3D),
            RenderFeatureEntry.Define(
                DepthOfField.FeatureId,
                static ctx => DepthOfField.Create(ctx.Session, SceneLightingResources.FromWorld(ctx.World)),
                runsIn: RenderPathKind.Scene3D),
            RenderFeatureEntry.Define(
                MotionBlur.FeatureId,
                static ctx => MotionBlur.Create(ctx.Session, SceneLightingResources.FromWorld(ctx.World)),
                runsIn: RenderPathKind.Scene3D),
            RenderFeatureEntry.Define(CompositeFeature.FeatureId, static ctx => CompositeFeature.Create(ctx.Session, SceneLightingResources.FromWorld(ctx.World))),
            SetWindowSizeMethod,
            ScreenOverlay.SetScreenLayoutMethod,
            SetEnabledMethod,
            AddWindowMethod,
            RemoveWindowMethod,
            new PerfCounter(
                "icicle.render.frames",
                static world => world.GetObjectResource<Renderer>(Renderer.Resource)?.Frames ?? 0),
            new PerfCounter(
                "icicle.render.draws",
                static world => world.GetObjectResource<Renderer>(Renderer.Resource) is { } r ? Renderer.StateOf(r).Draws : 0),
            new PerfCounter(
                "icicle.render.dispatches",
                static world => world.GetObjectResource<Renderer>(Renderer.Resource) is { } r ? Renderer.StateOf(r).Dispatches : 0),
            new PerfCounter(
                "icicle.render.passes",
                static world => world.GetObjectResource<Renderer>(Renderer.Resource) is { } r ? Renderer.StateOf(r).Passes : 0),
            ExtractTargetsSystem,
            RenderFrameSystem,
        ],
        start: async (ctx, config, ct) =>
        {
            _ = ct;
            var world = ctx.World;
            world.InsertObjectResource(SceneLightingResources.SceneLighting, Lighting.Default);
            var options = new JsonFields(config);
            var renderViews = world.GetObjectResource<RenderViews>(RenderViews.Resource)!;
            renderViews.ProjectUpscaling = options.String("upscaler") is var upscaler and not "none"
                ? new UpscalingSettings(upscaler, UpscaleMath.ParseQuality(options.String("quality")), options.Float("sharpness"))
                : null;
            var rh = ctx.Host as IRenderHost;
            if (rh is null || (rh.Gpu is null && rh.SharedDeviceFactory is null)) return;

            var features = ctx.Registry.GetEntries(RenderFeatureEntry.RegistryKind).ToArray();
            var paths = RenderPathEntry.All(ctx.Registry).ToDictionary(static path => path.Id, StringComparer.Ordinal);

            var windows = new WindowManager();
            IPresentationTarget? mainPresented = null;
            rh.PresentationTargets?.TryGetValue("main", out mainPresented);
            var mainSize = mainPresented is { Width: > 0, Height: > 0 }
                ? new WindowSize((int)mainPresented.Width, (int)mainPresented.Height)
                : new WindowSize(options.Integer("width"), options.Integer("height"));
            windows.Add("main", mainSize, mainPresented);

            var gpuProfiles = new GpuProfileLog();
            var runtime = new WorldRuntime();
            var screenLayouts = new Dictionary<string, ScreenLayout>(StringComparer.Ordinal);
            // Fails on any thread; Advance moves it into Notices from the frame thread.
            var screenText = new ScreenText(world, ctx.Host, msg =>
            {
                Volatile.Write(ref runtime.ScreenTextFailure, msg);
                RequestRedraw();
            });
            runtime.ScreenText = screenText;
            Runtimes.AddOrUpdate(world, runtime);

            var feed = ChangeFeed.For(world);
            var steppedCursor = feed.Cursor;
            ctx.OnStep(() => steppedCursor = feed.Cursor);

            async Task<GpuSession> NewSessionAsync(int generation)
            {
                var opts = new GpuSessionOptions
                {
                    Generation = generation,
                    LostError = static () => new IcicleError(IcicleErrorCodes.Busy, "The GPU device was lost; rebuilding."),
                };
                if (rh.SharedDeviceFactory is not null)
                {
                    var shared = await rh.SharedDeviceFactory().ConfigureAwait(false);
                    return GpuSession.CreateBorrowed(shared, opts);
                }
                return await GpuSession.CreateAsync(rh.Gpu!, opts).ConfigureAwait(false);
            }

            // A session that fails to open goes at once, so a failed (re)build holds no device or Texture Pages.
            RendererState Open(GpuSession session)
            {
                try
                {
                    return Build(session);
                }
                catch (Exception ex)
                {
                    try { session.Dispose(); }
                    catch (Exception teardown) { throw new AggregateException(ex, teardown); }
                    throw;
                }
            }

            RendererState Build(GpuSession session)
            {
                // Registered first, so the session releases them after everything built on them.
                var pages = new TexturePages(
                    session,
                    new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1),
                    bindGroup: 1);
                session.OnDispose(pages.Dispose);
                var textures = new TextureTable(pages.White);
                session.OnDispose(textures.Dispose);
                foreach (var w in windows.All)
                {
                    ConfigurePresentation(w.Presented, session);
                    w.OwnTexture = null;
                    w.LastTarget = null;
                }

                var now = () => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
                var frameStats = new FrameStatsCollector(session, now, gpuProfiles);
                session.OnDispose(frameStats.Dispose);
                var featureIds = features.Select(static f => f.Id).ToArray();
                var disabled = features.Where(static f => !f.Enabled).Select(static f => f.Id).ToArray();

                RenderGraph CreateGraph()
                {
                    var list = new List<IRenderFeature>(features.Length + 1);
                    var fctx = new RenderFeatureContext(session, world, ctx.Host);
                    IRenderFeature Make(RenderFeatureEntry entry)
                    {
                        var made = entry.Resolve(fctx);
                        if (entry.CallerOwnsFeature && made is IDisposable built) session.OnDispose(built.Dispose);
                        return made;
                    }
                    foreach (var entry in features)
                    {
                        var resolved = Make(entry.Value);
                        List<string> before = [.. entry.Before], after = [.. entry.After];
                        if (entry.Replaced is not null)
                        {
                            // The Registry has those that came with what was replaced, beside those that Plugins ordered.
                            foreach (var id in entry.Replaced.Anchors?.Before ?? []) before.Remove(id);
                            foreach (var id in entry.Replaced.Anchors?.After ?? []) after.Remove(id);
                            before.AddRange(entry.Value.Anchors?.Before ?? []);
                            after.AddRange(entry.Value.Anchors?.After ?? []);
                        }
                        before.AddRange(resolved.Before ?? []);
                        after.AddRange(resolved.After ?? []);
                        if (entry.Replaced is { } replaced && resolved.Point is null && before.Count + after.Count == 0 &&
                            replaced.PlaceOf(Make(replaced)) is { } place)
                        {
                            throw new InvalidOperationException(
                                $"Plugin \"{entry.OverriddenBy}\" cannot replace {RenderFeatureEntry.RegistryKind.Id} \"{entry.Id}\": it says neither a Point nor anchors, and the one it replaces {place}.");
                        }
                        list.Add(resolved switch
                        {
                            IViewFeature vf => new WrappedViewFeature(vf, entry.Id, before, after),
                            IFrameFeature ff => new WrappedFrameFeature(ff, entry.Id, before, after),
                            _ => resolved,
                        });
                    }
                    list.Add(CaptureService.CreatePickFeature(session));
                    list.Add(Gi.ReflectionProbeBaker.CreateProbeCopyFeature());
                    // Behind those of the game too: of features that say nothing about each other, the one added last runs last.
                    list.Add(CoverFeature.Create(session));
                    return new RenderGraph(session, new RenderGraphOptions { Features = list, Disable = disabled });
                }

                var state = new RendererState(
                    session,
                    pages,
                    textures,
                    frameStats,
                    gpuProfiles,
                    paths,
                    windows,
                    featureIds,
                    CreateGraph,
                    screenLayouts)
                {
                    ScreenOverlay = new ScreenOverlay(session, world, screenText, screenLayouts),
                    IsStale = () => !string.Equals(feed.Cursor, steppedCursor, StringComparison.Ordinal),
                };

                var renderer = new Renderer(world, session, pages, textures, state, async setup =>
                {
                    runtime.Setups.Add(setup);
                    await setup(runtime.Current.Renderer).ConfigureAwait(false);
                });
                state.Renderer = renderer;

                // Device.Lost completes on a pool thread, often mid-frame: only mark the state down and wake the App;
                // Advance swaps the render side from the frame thread.
                _ = session.Device.Lost.ContinueWith(_ =>
                {
                    if (runtime.Over.IsCancellationRequested || state.Failed is not null) return;
                    state.Rebuilding = true;
                    RequestRedraw();
                }, runtime.Over.Token, TaskContinuationOptions.None, TaskScheduler.Default);

                return state;
            }

            void RequestRedraw() => world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();

            async Task ReplayAsync(Renderer renderer)
            {
                foreach (var s in runtime.Setups.ToArray())
                    await s(renderer).ConfigureAwait(false);
            }

            // Runs on the frame thread at the start of Extract, so no frame system sees a half-rebuilt render side.
            runtime.Advance = () =>
            {
                var state = runtime.Current;
                if (Interlocked.Exchange(ref runtime.ScreenTextFailure, null) is { } screenTextFailure)
                    state.Notices.Add((LogLevel.Warn, $"Screen messages are not drawn: {screenTextFailure}", null));
                try
                {
                    if (runtime.Replay is { } replay)
                    {
                        if (!replay.IsCompleted) return;
                        runtime.Replay = null;
                        replay.GetAwaiter().GetResult();
                        state.Rebuilding = false;
                        state.Notices.Add((LogLevel.Info, $"The render side was rebuilt on GPU Session generation {state.Session.Generation}.", null));
                    }
                    if (runtime.NextSession is { } pending)
                    {
                        if (!pending.IsCompleted) return;
                        runtime.NextSession = null;
                        var next = Open(pending.GetAwaiter().GetResult());
                        next.Enabled = state.Enabled;
                        next.Frames = state.Frames;
                        next.FirstPicture = state.FirstPicture;
                        // What covered the picture went with the device.
                        if (state.FirstPicture is not null) next.SplashScreen = state.SplashScreen?.Another(next.Session.Device);
                        next.Rebuilding = true;
                        runtime.Current = next;
                        world.InsertObjectResource(Renderer.Resource, next.Renderer);
                        runtime.Replay = ReplayAsync(next.Renderer);
                        _ = runtime.Replay.ContinueWith(_ => RequestRedraw(), TaskScheduler.Default);
                        runtime.Advance();
                        return;
                    }
                    if (state.Failed is not null || !state.Session.Device.Lost.IsCompleted) return;
                    var lost = state.Session.Device.Lost;
                    state.Rebuilding = true;
                    state.Notices.Add((LogLevel.Warn, "The GPU device was lost; rebuilding the render side on a new one.", new JsonObject
                    {
                        ["reason"] = lost.IsCompletedSuccessfully ? lost.Result.Reason.ToString() : "unknown",
                        ["message"] = lost.IsCompletedSuccessfully ? lost.Result.Message : "",
                    }));
                    var generation = state.Session.Generation + 1;
                    state.Dispose();
                    runtime.NextSession = NewSessionAsync(generation);
                    _ = runtime.NextSession.ContinueWith(_ => RequestRedraw(), TaskScheduler.Default);
                }
                catch (Exception ex)
                {
                    // A failed rebuild tears down what it built; the render side stays failed until the App is disposed.
                    var failed = runtime.Current;
                    failed.Rebuilding = false;
                    failed.Failed = ex.Message;
                    var message = $"Rebuilding the render side failed: {ex.Message}";
                    try { failed.Dispose(); }
                    catch (Exception teardown) { message += $" Tearing down what it built failed too: {teardown.Message}"; }
                    failed.Notices.Add((LogLevel.Error, message, null));
                }
            };

            runtime.Current = Open(await NewSessionAsync(1).ConfigureAwait(false));
            renderViews.WindowSummariesProvider = windows.Summaries;
            renderViews.NativeUpscaler = rh.Upscaler;
            renderViews.AdapterInfo = runtime.Current.Session.Device.AdapterInfo;
            world.InsertObjectResource(Renderer.Resource, runtime.Current.Renderer);
            world.InsertObjectResource<IFramePacing>(
                CoreResources.FramePacing,
                new RendererFramePacing(() => runtime.Current.IsDown || !runtime.Current.Enabled || runtime.Current.FrameStats.Ready()));
        },
        dispose: static (ctx, _) =>
        {
            PostFrameHooks.Remove(ctx.World);
            if (Runtimes.TryGetValue(ctx.World, out var rt))
            {
                rt.Dispose();
                Runtimes.Remove(ctx.World);
            }
            return ValueTask.CompletedTask;
        });
}
