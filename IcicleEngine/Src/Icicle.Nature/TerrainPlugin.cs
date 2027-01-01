using Icicle.Core;
using Icicle.Physics;
using Icicle.Render;

namespace Icicle.Nature;

/// <summary>Draws every <see cref="Terrain"/> and makes it solid; a Project turns it on with <c>[plugins."icicle.terrain"]</c> in <c>project.icicle</c>.</summary>
public static class TerrainPlugin
{
    public static PluginDefinition Instance { get; } = new(
        "icicle.terrain",
        icon: "grid",
        requires: [TransformPlugin.Instance, MeshRendererPlugin.Plugin],
        register: [TerrainField.Kind, Terrain.Definition, TerrainTile.Definition, TerrainGround.Definition, TerrainGround.UpdateSystem],
        startSync: static (ctx, _) => ctx.World.SetResource(new TerrainGround(ctx.Registry.HasPhysics())));

    /// <summary>Whether the game has physics, for which what stands here is solid.</summary>
    internal static bool HasPhysics(this IRegistry registry) => registry.GetEntry(ComponentDefinition.Kind, Collider.Definition.Id) is not null;
}
