using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Extract;

/// <summary>
/// Registers <c>icicle.GlobalIllumination</c>, the frame-scoped <c>icicle.gi</c> compute feature
/// (<c>gi.global_sdf</c> -&gt; <c>gi.ddgi_relocate</c> -&gt; <c>gi.ddgi_fallback</c> -&gt; <c>gi.ddgi_trace</c> -&gt; <c>gi.ddgi_update</c>),
/// and <c>gi.stats</c>. Defaults to disabled so non-GI scenes pay zero compute overhead.
/// </summary>
public static class GiPlugin
{
    public static ResourceDefinition GlobalIllumination => GiResources.GlobalIllumination;
    public static ResourceDefinition RuntimeResource => GiRuntime.Resource;

    private static GiMeshSdfSummary ReadMeshSdfStats(AssetResidency? residency)
    {
        var s = residency?.MeshSdf.Stats();
        return s is null
            ? new GiMeshSdfSummary(0, 0, 0, 0)
            : new GiMeshSdfSummary(s.Descriptors.Used, s.Voxels.Used, s.Bytes.Used, s.Bytes.Capacity);
    }

    private static GiStats DefaultStats(IReadOnlyDictionary<string, object?> cfg, bool enabled, GiMeshSdfSummary meshSdf)
    {
        var preset = GiPresets.Parse(cfg.TryGetValue("preset", out var pn) ? pn as string : null);
        var spec = GiPresets.Of(preset);
        var radii = GiPresets.ResolveRadii(preset, cfg.TryGetValue("cascadeRadii", out var cr) && cr is float[] fa ? fa : default);
        return new GiStats(
            enabled,
            preset,
            0,
            spec.CascadeCount,
            spec.SdfResolution,
            radii,
            [spec.ProbeDims.X, spec.ProbeDims.Y, spec.ProbeDims.Z],
            spec.ProbeDims.X * spec.ProbeDims.Y * spec.ProbeDims.Z * spec.CascadeCount,
            spec.RaysPerProbe,
            meshSdf);
    }

    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.gi.extract",
        on: CoreSchedules.Extract,
        after: ["icicle.meshRenderer.extract", "icicle.views.extract"],
        pinned: true,
        paramsMap: new() { ["world"] = SystemParam.World() },
        run: static ctx =>
        {
            var world = ctx.World;
            var runtime = RenderPlugin.SessionResource<GiRuntime>(world, GiRuntime.Resource);
            if (runtime is null) return;
            var cfg = world.GetResource(GlobalIllumination);
            var enabled = GiResources.ReadBool(cfg, "enabled", false);
            runtime.Enabled = enabled;
            runtime.DebugProbeRadius = GiResources.ReadFloat(cfg, "debugProbeRadius", 0.15f);
            if (!enabled) return;

            var preset = GiPresets.Parse(cfg.TryGetValue("preset", out var pn) ? pn as string : null);
            var spec = GiPresets.Of(preset);
            var overrideRadii = cfg.TryGetValue("cascadeRadii", out var cr) && cr is float[] fa ? fa : [];
            var radii = GiPresets.ResolveRadii(preset, overrideRadii);
            var init = runtime.EnsureInitialized(preset, radii);
            if (init is not { } pair) return;

            pair.GlobalSdf.Reconfigure(spec.CascadeCount, spec.SdfResolution, radii);
            pair.Ddgi.Reconfigure(preset, radii);

            var views = world.GetObjectResource<RenderViews>(RenderViews.Resource);
            var t = views?.Views.Count > 0 ? views.Views[0].Transform : null;
            var camPos = t is { Length: >= 12 } ? (t[3], t[7], t[11]) : (0f, 0f, 0f);
            var camFwd = (0f, 0f, 0f);
            if (t is { Length: >= 12 })
            {
                float fx = -t[2], fy = -t[6], fz = -t[10];
                var fl = MathF.Sqrt(fx * fx + fy * fy + fz * fz);
                if (fl > 1e-5f) camFwd = (fx / fl, fy / fl, fz / fl);
            }
            pair.GlobalSdf.Update(camPos, camFwd);
            pair.Ddgi.Update(new DdgiFrameParams
            {
                CameraPos = camPos,
                CameraForward = camFwd,
                GiIntensity = GiResources.ReadFloat(cfg, "giIntensity", 1f),
                Hysteresis = GiResources.ReadFloat(cfg, "hysteresis", 0.98f),
                NormalBias = GiResources.ReadFloat(cfg, "normalBias", 0.2f),
                ViewBias = GiResources.ReadFloat(cfg, "viewBias", 0.1f),
                BounceIntensity = GiResources.ReadFloat(cfg, "bounceIntensity", 1f),
                RelocationEnabled = GiResources.ReadBool(cfg, "relocationEnabled", true),
            });
            views?.NeedsFramesToConverge(pair.Ddgi.FramesToConverge);
        });

    public static InspectionMethodDefinition StatsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "gi.stats",
        "Current real-time Global Illumination state: enabled flag, active preset, Global SDF cascades, DDGI probe dimensions, ray counts, and Mesh SDF pool usage.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) =>
        {
            Renderer.LiveOf(ctx.App);
            var world = ctx.App.World;
            var runtime = world.GetObjectResource<GiRuntime>(GiRuntime.Resource);
            var cfg = world.GetResource(GlobalIllumination);
            var meshSdf = ReadMeshSdfStats(world.GetObjectResource<AssetResidency>(AssetResidency.Resource));
            var s = runtime is not null
                ? runtime.Stats() with { MeshSdf = meshSdf }
                : DefaultStats(cfg, GiResources.ReadBool(cfg, "enabled", false), meshSdf);
            var dimsArr = new JsonArray();
            foreach (var d in s.ProbeDims) dimsArr.Add((JsonNode?)JsonValue.Create(d));
            return new JsonObject
            {
                ["enabled"] = s.Enabled,
                ["preset"] = s.Preset.ToWireName(),
                ["frameIndex"] = s.FrameIndex,
                ["cascadeCount"] = s.CascadeCount,
                ["sdfResolution"] = s.SdfResolution,
                ["cascadeRadii"] = RenderJson.Floats(s.CascadeRadii),
                ["probeDims"] = dimsArr,
                ["totalProbes"] = s.TotalProbes,
                ["raysPerProbe"] = s.RaysPerProbe,
                ["meshSdf"] = new JsonObject
                {
                    ["descriptorsUsed"] = s.MeshSdf.DescriptorsUsed,
                    ["voxelsUsed"] = s.MeshSdf.VoxelsUsed,
                    ["bytesUsed"] = s.MeshSdf.BytesUsed,
                    ["bytesCapacity"] = s.MeshSdf.BytesCapacity,
                },
            };
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.gi",
        requires: [ForwardPlusPlugin.Plugin],
        register:
        [
            GlobalIllumination,
            GiRuntime.Resource,
            .. RenderFeatureEntry.FromResource<GiRuntime>(GiRuntime.Resource, static rt => rt.Features, "icicle.gi"),
            ExtractSystem,
            StatsMethod,
        ],
        start: static async (ctx, _, _) =>
        {
            var world = ctx.World;
            var renderer = world.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is null) return;
            await renderer.OnSession(r =>
            {
                world.GetObjectResource<GiRuntime>(GiRuntime.Resource)?.Dispose();
                var residency = world.GetObjectResource<AssetResidency>(AssetResidency.Resource);
                var fp = world.GetObjectResource<ForwardPlusRenderer>(ForwardPlusPlugin.Resource);
                var extract = world.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract);

                GiRuntime? runtime = null;
                var giFeature = new DelegateFrameFeature(
                    "icicle.gi",
                    after: ["icicle.deform.bounds"],
                    publishes:
                    [
                        PublishedResources.GlobalSdf,
                        PublishedResources.GlobalSurface,
                        PublishedResources.GlobalSdfUniforms,
                        PublishedResources.DdgiUniforms,
                        PublishedResources.DdgiIrradiance,
                        PublishedResources.DdgiDistance,
                        PublishedResources.DdgiProbes,
                    ],
                    setup: graph =>
                    {
                        if (runtime is null || !runtime.Enabled || runtime.GlobalSdf is null || runtime.Ddgi is null)
                            return;
                        var sdfHandles = runtime.GlobalSdf.Record(graph, markOutputs: false);
                        runtime.Ddgi.Record(graph, in sdfHandles);
                    });

                var cfg = world.GetResource(GlobalIllumination);
                runtime = new GiRuntime(
                    giFeature,
                    GiResources.ReadBool(cfg, "enabled", false),
                    (preset, radii) =>
                    {
                        if (residency is null || fp is null || extract is null) return null;
                        var spec = GiPresets.Of(preset);
                        var gsdf = new GlobalSdf(new GlobalSdfOptions
                        {
                            Session = r.Session,
                            Instances = extract.Instances,
                            MeshSdf = residency.MeshSdf,
                            Materials = fp.Materials,
                            Pages = r.Pages,
                            Textures = r.Textures,
                            CascadeCount = spec.CascadeCount,
                            Resolution = spec.SdfResolution,
                            CascadeRadii = radii,
                        });
                        var ddgi = new DdgiCascade(r.Session, SceneLightingResources.FromWorld(world), preset, radii);
                        return (gsdf, ddgi);
                    },
                    () =>
                    {
                        var curCfg = world.GetResource(GlobalIllumination);
                        var meshSdf = ReadMeshSdfStats(residency);
                        if (runtime?.GlobalSdf is null || runtime.Ddgi is null)
                            return DefaultStats(curCfg, runtime?.Enabled ?? false, meshSdf);
                        var d = runtime.Ddgi.Stats();
                        return new GiStats(
                            runtime.Enabled,
                            d.Preset,
                            d.FrameIndex,
                            d.CascadeCount,
                            runtime.GlobalSdf.Resolution,
                            [.. runtime.GlobalSdf.CascadeRadii],
                            d.ProbeDims,
                            d.TotalProbes,
                            d.RaysPerProbe,
                            meshSdf);
                    });
                world.InsertObjectResource(GiRuntime.Resource, runtime);
            }).ConfigureAwait(false);
        },
        dispose: static (ctx, _) =>
        {
            ctx.World.GetObjectResource<GiRuntime>(GiRuntime.Resource)?.Dispose();
            return ValueTask.CompletedTask;
        });
}
