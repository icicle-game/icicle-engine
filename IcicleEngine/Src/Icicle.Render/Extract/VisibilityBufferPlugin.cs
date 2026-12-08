using Icicle.Core;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.VisibilityBuffer;

namespace Icicle.Render.Extract;

/// <summary>
/// Registers the <c>icicle.visibilityBuffer</c> Render Path and its Render Features, sharing
/// <see cref="ForwardPlusPlugin"/>'s <see cref="MaterialTable"/>, <see cref="Pools.InstancePool"/>,
/// and <see cref="Pools.GeometryPool"/> so any Camera can choose <c>icicle.visibilityBuffer</c>
/// without duplicating residency.
/// </summary>
public static class VisibilityBufferPlugin
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<VisibilityBufferRenderer>("icicle.VisibilityBuffer", state: false);

    public static PluginDefinition Plugin { get; } = new(
        "icicle.visibilityBuffer",
        requires: [ForwardPlusPlugin.Plugin],
        register:
        [
            Resource,
            new RenderPathEntry(VisibilityBufferRenderer.DefaultPath),
            .. RenderFeatureEntry.FromResource<VisibilityBufferRenderer>(
                Resource,
                static vb => vb.Features,
                "icicle.visCull",
                "icicle.visShadow",
                "icicle.visRaster",
                "icicle.visResolve",
                "icicle.visOutline",
                "icicle.visTransparent"),
            RegistryOverrides.Order(
                RenderFeatureEntry.RegistryKind,
                "icicle.tonemap",
                new Anchors(After: ["icicle.visResolve", "icicle.visOutline"])),
        ],
        start: static async (ctx, _, _) =>
        {
            var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is null) return;
            await renderer.OnSession(r =>
            {
                var residency = ctx.World.GetObjectResource<AssetResidency>(AssetResidency.Resource);
                var fp = ctx.World.GetObjectResource<ForwardPlusRenderer>(ForwardPlusPlugin.Resource);
                var extract = ctx.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract);
                var views = ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource);
                if (residency is null || fp is null || extract is null || views is null) return;

                ctx.World.GetObjectResource<VisibilityBufferRenderer>(Resource)?.Dispose();
                var models = ctx.Registry.GetEntries(ShadingModelDefinition.RegistryKind)
                    .Select(static e => e.Value)
                    .ToArray();
                var vb = new VisibilityBufferRenderer(new OpaqueGeometryOptions
                {
                    Session = r.Session,
                    Models = models,
                    Geometry = residency.Geometry,
                    Instances = extract.Instances,
                    Textures = r.Textures,
                    Pages = r.Pages,
                    Materials = fp.Materials,
                    Views = views,
                    Frame = SceneLightingResources.FromWorld(ctx.World),
                    FeedbackSink = residency.FeedbackSink,
                });
                ctx.World.InsertObjectResource(Resource, vb);
            }).ConfigureAwait(false);
        });
}
