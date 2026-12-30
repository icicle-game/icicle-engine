using System.Text;
using Icicle.Animation;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Importers;
using Icicle.Particles;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render;
using Icicle.UI;
using Icicle.Vrm;

namespace Icicle.Cli;

/// <summary>The engine Plugins a Game gets beside its own: every App a command opens, and a published Game.</summary>
public static class CliEnginePlugins
{
    /// <param name="Expression">How the generated entry point of a published Game names the Plugin.</param>
    /// <param name="Linked">Whether a published Game with these features carries the Plugin.</param>
    private sealed record EnginePlugin(PluginRef Plugin, string Expression, Func<PublishFeatures, bool> Linked);

    private static readonly EnginePlugin[] All =
    [
        new(RenderPlugins.Default, "RenderPlugins.Default", static _ => true),
        new(LightmapBakePlugin.Plugin, "LightmapBakePlugin.Plugin", static _ => false),
        new(AnimationPlugin.Instance, "AnimationPlugin.Instance", static features => features.Animation),
        new(ParticlePlugin.Plugin, "ParticlePlugin.Plugin", static features => features.Particles),
        new(VrmMaterialsPlugin.Plugin, "VrmMaterialsPlugin.Plugin", static features => features.Vrm),
        new(ImportersPlugin.Instance, "ImportersPlugin.Instance", static features => features.Importers),
        new(AudioPlugin.Instance, "AudioPlugin.Instance", static features => features.Audio),
        new(PhysicsPlugin.Instance, "PhysicsPlugin.Instance", static features => features.Physics),
        new(JoltPhysicsPlugin.Instance, "JoltPhysicsPlugin.Instance", static features => features.Physics),
        new(FootIkPlugin.Plugin, "FootIkPlugin.Plugin", static features => features.Physics && features.Animation),
        new(HostInputPlugin.Instance, "HostInputPlugin.Instance", static _ => true),
        new(UiPlugin.Plugin, "UiPlugin.Plugin", static features => features.Ui),
        new(DevConsolePlugin.Instance, "DevConsolePlugin.Instance", static features => features.DevConsole),
    ];

    /// <summary>All of them; <c>--without</c> leaves one out.</summary>
    public static IReadOnlyList<PluginRef> Default { get; } = Array.ConvertAll(All, static plugin => plugin.Plugin);

    /// <summary>The Plugins that read a Project's Assets, for commands that start no GPU.</summary>
    public static IReadOnlyList<PluginRef> OfflineAssets { get; } =
    [
        ImportersPlugin.Instance,
        AnimationPlugin.Instance,
        VrmPlugin.Instance,
        ParticleEcsPlugin.Plugin,
        AudioPlugin.Instance,
    ];

    /// <summary>The list items a published Game's generated entry point names its engine Plugins with.</summary>
    internal static string PublishedLines(PublishFeatures features, string indent)
    {
        var lines = new StringBuilder();
        foreach (var plugin in All)
        {
            if (plugin.Linked(features))
                lines.Append(indent).Append(plugin.Expression).Append(",\n");
        }
        return lines.ToString();
    }
}
