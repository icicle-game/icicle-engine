using Icicle.Core;
using Icicle.Render;

namespace Icicle.Importers;

/// <summary>
/// Registers the engine's built-in pure managed importers (<c>icicle.image</c>, <c>icicle.ktx2</c>, <c>icicle.envMap</c>, <c>icicle.cube</c>, <c>icicle.bakedLighting</c>, <c>icicle.gltf</c>)
/// and default material mappers (<c>icicle.gltf.pbr</c>, <c>icicle.gltf.unlit</c>, <c>icicle.vrm.mtoon</c>)
/// for development-time <see cref="AssetStore"/> loading and offline baking.
/// </summary>
public static class ImportersPlugin
{
    public const string PluginName = "icicle.importers";

    public static PluginDefinition Instance { get; } = new(
        PluginName,
        requires: [RenderAssetsPlugin.Plugin],
        register:
        [
            ImageImporter.Definition,
            Ktx2Importer.Definition,
            EnvMapImporter.Definition,
            CubeLutImporter.Definition,
            BakedLightingImporter.Definition,
            GltfImporter.Definition,
            MaterialMappers.PbrMaterialMapper,
            MaterialMappers.UnlitMaterialMapper,
            MaterialMappers.MToonMaterialMapper,
        ]);
}
