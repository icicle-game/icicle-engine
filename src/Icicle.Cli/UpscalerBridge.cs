using Icicle.Audio;
using Icicle.Core;
using Icicle.Importers;
using Icicle.Physics;
using Icicle.Physics.Bepu;
using Icicle.Render.Extract;
using Icicle.UI;

namespace Icicle.Cli;

/// <summary>Default engine plugin bundles supplied by CLI commands.</summary>
public static class CliEnginePlugins
{
    /// <summary>Full engine runtime plugin bundle (all members removable via <c>--without</c>).</summary>
    public static IReadOnlyList<PluginRef> Default { get; } =
    [
        RenderPlugins.Default,
        new PluginGroup(
            "icicle.cli.defaults",
            [
                ImportersPlugin.Instance,
                AudioPlugin.Instance,
                PhysicsPlugin.Instance,
                BepuPhysicsPlugin.Instance,
                UiPlugin.Plugin,
            ]),
    ];

    /// <summary>Lightweight offline plugin list for <c>bake</c> and <c>ids</c> (registers importers without starting a GPU).</summary>
    public static IReadOnlyList<PluginRef> OfflineAssets { get; } =
    [
        ImportersPlugin.Instance,
        AudioPlugin.Instance,
    ];
}
