using Icicle.Core;

namespace Icicle.Render.Extract;

/// <summary>
/// Default core render <see cref="PluginGroup"/> bundling <see cref="RenderPlugin"/>,
/// <see cref="ForwardPlusPlugin"/>, <see cref="LightingPlugin"/>, <see cref="Path2dPlugin"/>, and <see cref="ToonPlugin"/>.
/// </summary>
public static class RenderPlugins
{
    public static PluginGroup Default { get; } = new(
        "RenderPlugins",
        [
            RenderPlugin.Plugin,
            ForwardPlusPlugin.Plugin,
            LightingPlugin.Plugin,
            Path2dPlugin.Plugin,
            ToonPlugin.Plugin,
        ]);
}
