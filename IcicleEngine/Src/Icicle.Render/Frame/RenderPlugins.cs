using Icicle.Core;
using Icicle.Render.Decals;

namespace Icicle.Render;

/// <summary>
/// Default render <see cref="PluginGroup"/> bundling core and advanced render plugins:
/// <see cref="WorldStreamingPlugin"/>, <see cref="RenderPlugin"/>, <see cref="ForwardPlusPlugin"/>,
/// <see cref="VisibilityBufferPlugin"/>, <see cref="LightingPlugin"/>, <see cref="DecalPlugin"/>, <see cref="GiPlugin"/>,
/// <see cref="LightmapPlugin"/>, <see cref="Path2dPlugin"/>, and <see cref="ToonPlugin"/>.
/// </summary>
public static class RenderPlugins
{
    /// <summary>Everything that a 2D or 3D game draws with; every game has it without asking.</summary>
    public static PluginGroup Default { get; } = new(
        "RenderPlugins",
        [
            WorldStreamingPlugin.Instance,
            RenderPlugin.Plugin,
            ForwardPlusPlugin.Plugin,
            VisibilityBufferPlugin.Plugin,
            LightingPlugin.Plugin,
            DecalPlugin.Plugin,
            GiPlugin.Plugin,
            LightmapPlugin.Plugin,
            Path2dPlugin.Plugin,
            ToonPlugin.Plugin,
        ]);
}
