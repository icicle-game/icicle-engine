using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Deferred;
using Icicle.Render.Deform;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;

namespace Icicle.Render;

/// <summary>
/// Registers the default 3D Render Path <c>icicle.forwardPlus</c>, its Material Passes, Render Features,
/// <see cref="Deformer"/> frame features, and <c>render.cluster_stats</c>.
/// </summary>
public static class ForwardPlusPlugin
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<ForwardPlusRenderer>("icicle.ForwardPlus", state: false);

    public static InspectionMethodDefinition ClusterStatsMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "render.cluster_stats",
        "Reads GPU Virtual Geometry cluster culling and LOD distribution counters for a 3D View (by default the one that shows the Scene).",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["view"] = new JsonObject { ["type"] = "string" } },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static async (args, ctx) =>
        {
            var requested = args.StringOrNull("view");
            var world = ctx.App.World;
            var views = world.GetObjectResource<RenderViews>(RenderViews.Resource);
            var chosen = requested is not null
                ? views?.Views.FirstOrDefault(view => view.Id == requested)
                    ?? throw new IcicleError(IcicleErrorCodes.BadState, $"No active rendered View with id \"{requested}\".")
                : views?.SceneView is { Path.Kind: RenderPathKind.Scene3D } scene
                    ? scene
                    : throw new IcicleError(IcicleErrorCodes.BadState, "No active 3D View has rendered yet.");
            var reading =
                chosen.Path.Features.Contains("icicle.cull") ? world.GetObjectResource<ForwardPlusRenderer>(Resource)?.ReadClusterStatsAsync(chosen.Id) :
                chosen.Path.Features.Contains("icicle.visCull") ? world.FindObjectResource<DeferredRenderer>(DeferredPlugin.Resource)?.ReadClusterStatsAsync(chosen.Id) :
                null;
            var stats = await (reading ?? throw new IcicleError(
                IcicleErrorCodes.BadState,
                $"View \"{chosen.Id}\" renders with path \"{chosen.Path.Id}\", which has no GPU cluster culler.")).ConfigureAwait(false);

            var lodArr = new JsonArray();
            foreach (var c in stats.LodDistribution)
                lodArr.Add((JsonNode?)JsonValue.Create(c));

            var result = new JsonObject
            {
                ["view"] = chosen.Id,
                ["path"] = chosen.Path.Id,
                ["candidateClusters"] = stats.CandidateClusters,
                ["visiblePass1"] = stats.VisiblePass1,
                ["visiblePass2"] = stats.VisiblePass2,
                ["culledFrustum"] = stats.CulledFrustum,
                ["culledCone"] = stats.CulledCone,
                ["culledHzb"] = stats.CulledHzb,
                ["lodDistribution"] = lodArr,
            };
            if (stats.ShadowPages is { } pages)
            {
                result["shadowPages"] = new JsonObject
                {
                    ["wanted"] = pages.Wanted,
                    ["drawn"] = pages.Drawn,
                    ["missing"] = pages.Missing,
                    ["clusters"] = pages.Clusters,
                    ["mostClusters"] = pages.MostClusters,
                };
            }
            return result;
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.forwardPlus",
        requires:
        [
            RenderPlugin.Plugin,
            MeshRendererPlugin.Plugin,
            AssetResidencyPlugin.Plugin,
            StudioThumbnailersPlugin.Plugin,
        ],
        register:
        [
            BuiltInShadingModels.PositionOnly,
            .. OpaqueGeometry.OpaqueGeometry.MaterialPasses,
            Resource,
            ClusterStatsMethod,
            new RenderPathEntry(ForwardPlusRenderer.DefaultPath),
            ThumbnailStudio.MeshThumbnailer,
            .. RenderFeatureEntry.FromResource<ForwardPlusRenderer>(
                Resource,
                static fp => fp.Features,
                "icicle.cull",
                "icicle.shadow",
                "icicle.prepass",
                "icicle.opaque",
                "icicle.wireframe",
                "icicle.outline",
                "icicle.transparent"),
            .. RenderFeatureEntry.FromResource<Deformer>(
                DeformExtractPlugin.DeformerResource,
                static d => d.Features,
                "icicle.deform",
                "icicle.deform.bounds"),
            DeformExtractPlugin.DeformerResource,
            RegistryOverrides.Order(RenderFeatureEntry.RegistryKind, "icicle.tonemap", new Anchors(After: ["icicle.opaque"])),
            RegistryOverrides.Order(SystemDefinition.Kind, "icicle.meshRenderer.extract", new Anchors(After: ["icicle.residency.sync"])),
            DeformExtractPlugin.ExtractSystem,
        ],
        start: static async (ctx, _, _) =>
        {
            var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is null) return;
            await renderer.OnSession(r =>
            {
                var residency = ctx.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)
                    ?? throw new InvalidOperationException("AssetResidency resource is missing.");
                var views = ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource)
                    ?? throw new InvalidOperationException("RenderViews resource is missing.");
                var models = ctx.Registry.GetEntries(ShadingModelDefinition.RegistryKind).Select(static e => e.Value).ToArray();
                var instances = new InstancePool(r.Session);
                r.Session.OnDispose(instances.Dispose);
                var fp = r.Own(Resource, new ForwardPlusRenderer(new OpaqueGeometryOptions
                {
                    Session = r.Session,
                    Models = models,
                    Geometry = residency.Geometry,
                    Instances = instances,
                    Textures = r.Textures,
                    Pages = r.Pages,
                    Views = views,
                    Frame = SceneLightingResources.FromWorld(ctx.World),
                    FeedbackSink = residency.FeedbackSink,
                }));
                var deformer = r.Own(DeformExtractPlugin.DeformerResource, new Deformer(r.Session, residency.Geometry, instances));
                var slotOf = residency.AddMaterialTable(fp.Materials);
                r.Own(
                    MeshRendererComponents.MeshExtract,
                    residency.CreateMeshExtractTarget(r.Session, instances, fp.Materials, slotOf, deformer));
            }).ConfigureAwait(false);
        });
}
