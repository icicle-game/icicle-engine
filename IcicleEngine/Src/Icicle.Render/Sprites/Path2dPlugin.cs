using Icicle.Core;
using Icicle.Render.Features;
using Icicle.Render.Materials;

namespace Icicle.Render;

/// <summary>
/// Registers the 2D Render Path <c>icicle.2d</c>, its <c>icicle.transparent2d</c> Material Pass,
/// and its Render Features wired into <see cref="AssetResidency"/> and <see cref="SpritePool"/>.
/// </summary>
public static class Path2dPlugin
{
    private const uint NoSlot = 0xFFFF_FFFFu;

    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<Path2dRenderer>("icicle.Path2d", state: false);

    public static PluginDefinition Plugin { get; } = new(
        "icicle.2d",
        requires: [RenderPlugin.Plugin, SpritePlugin.Plugin, AssetResidencyPlugin.Plugin, StudioThumbnailersPlugin.Plugin],
        register:
        [
            Path2dRenderer.Transparent2dPass,
            Resource,
            new RenderPathEntry(Path2dRenderer.DefaultPath),
            .. RenderFeatureEntry.FromResource<Path2dRenderer>(
                Resource,
                static p => p.Features,
                "icicle.spritePool",
                "icicle.sprite.cull",
                "icicle.transparent2d"),
            RegistryOverrides.Order(RenderFeatureEntry.RegistryKind, "icicle.tonemap", new Anchors(After: ["icicle.transparent2d"])),
            RegistryOverrides.Order(SystemDefinition.Kind, "icicle.sprite.extract", new Anchors(After: ["icicle.residency.sync", "icicle.render.targets"])),
        ],
        start: static async (ctx, _, _) =>
        {
            var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is null) return;
            await renderer.OnSession(r =>
            {
                var pool = ctx.World.GetObjectResource<SpritePool>(SpritePool.Resource)
                    ?? throw new InvalidOperationException("SpritePool resource is missing.");
                var residency = ctx.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)
                    ?? throw new InvalidOperationException("AssetResidency resource is missing.");
                var views = ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource)
                    ?? throw new InvalidOperationException("RenderViews resource is missing.");
                var path = new Path2dRenderer(new Path2dOptions
                {
                    Session = r.Session,
                    Pool = pool,
                    Views = views,
                    Pages = r.Pages,
                    Textures = r.Textures,
                    Models = ctx.Registry.GetEntries(ShadingModelDefinition.RegistryKind).Select(static e => e.Value),
                });
                var slotOf = residency.AddMaterialTable(path.Materials);
                pool.TextureHandle = tex => residency.TextureHandleOf(tex);
                pool.MaterialSlot = mat =>
                {
                    if (mat == 0u) return 0u;
                    residency.KeepTexturesOf(mat);
                    return slotOf(mat) is int s ? (uint)s : NoSlot;
                };
                r.Own(Resource, path);
            }).ConfigureAwait(false);
        });
}
