using System.Runtime.CompilerServices;
using Icicle.Animation;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Cutscenes;
using Icicle.Host.Native;
using Icicle.Importers;
using Icicle.Nature;
using Icicle.Net;
using Icicle.Particles;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Physics.Nav;
using Icicle.Render;
using Icicle.UI;
using Icicle.Vrm;

namespace Icicle.Cli;

/// <summary>The engine Plugins of every App a command opens, and those a published Game carries.</summary>
public static class CliEnginePlugins
{
    /// <param name="Home">The class whose member the Plugin is: its namespace and its engine project are what a published Game that carries the Plugin names.</param>
    /// <param name="Expression">The Plugin as written here, which the generated entry point of a published Game repeats.</param>
    private sealed record Row<T>(Type Home, T Plugin, [CallerArgumentExpression(nameof(Plugin))] string Expression = "")
    {
        public string Project => Home.Assembly.GetName().Name!;
    }

    private static readonly Row<PluginRef>[] AlwaysOn =
    [
        new(typeof(RenderPlugins), RenderPlugins.Default),
        new(typeof(LightmapBakePlugin), LightmapBakePlugin.Plugin),
        new(typeof(ImportersPlugin), ImportersPlugin.Instance),
        new(typeof(InputPlugin), InputPlugin.Instance),
        new(typeof(DevConsolePlugin), DevConsolePlugin.Instance),
    ];

    // Where nothing else orders two Systems, those of a later row run later: physics moves what the others asked it to.
    private static readonly Row<IPlugin>[] Optional =
    [
        new(typeof(AnimationPlugin), AnimationPlugin.Instance),
        new(typeof(ParticlePlugin), ParticlePlugin.Plugin),
        new(typeof(VrmMaterialsPlugin), VrmMaterialsPlugin.Plugin),
        new(typeof(AudioPlugin), AudioPlugin.Instance),
        new(typeof(CutscenePlugin), CutscenePlugin.Instance),
        new(typeof(LogicPlugin), LogicPlugin.Instance),
        new(typeof(StateTreePlugin), StateTreePlugin.Instance),
        new(typeof(NavPlugin), NavPlugin.Instance),
        new(typeof(WaterPlugin), WaterPlugin.Instance),
        new(typeof(TerrainPlugin), TerrainPlugin.Instance),
        new(typeof(PlantsPlugin), PlantsPlugin.Instance),
        new(typeof(JoltPhysicsPlugin), JoltPhysicsPlugin.Instance),
        new(typeof(FootIkPlugin), FootIkPlugin.Plugin),
        new(typeof(RootMotionPlugin), RootMotionPlugin.Plugin),
        new(typeof(RagdollPlugin), RagdollPlugin.Plugin),
        new(typeof(SoundOcclusionPlugin), SoundOcclusionPlugin.Plugin),
        new(typeof(NetPlugin), NetPlugin.Instance),
        new(typeof(UiPlugin), UiPlugin.Plugin),
    ];

    /// <summary>All of them; <c>--without</c> leaves one out.</summary>
    public static EnginePlugins Default { get; } = new(
        Array.ConvertAll(AlwaysOn, static row => row.Plugin), Array.ConvertAll(Optional, static row => row.Plugin));

    // Baking lightmaps is work for the Editor, and only loose assets are imported while the Game runs.
    private static IEnumerable<Row<PluginRef>> CarriedAlways(PublishFeatures features) => AlwaysOn.Where(row =>
        row.Home != typeof(LightmapBakePlugin) && (features.Importers || row.Home != typeof(ImportersPlugin)) && (features.DevConsole || row.Home != typeof(DevConsolePlugin)));

    private static IEnumerable<Row<IPlugin>> CarriedOptional(PublishFeatures features) => Optional.Where(row => features.Has(row.Plugin.Name));

    /// <summary>The namespaces of the Plugins a published Game carries.</summary>
    internal static IEnumerable<string> Namespaces(PublishFeatures features) =>
        CarriedAlways(features).Select(static row => row.Home.Namespace!).Concat(CarriedOptional(features).Select(static row => row.Home.Namespace!));

    /// <summary>The engine projects of the Plugins a published Game carries.</summary>
    internal static IEnumerable<string> Projects(PublishFeatures features) =>
        CarriedAlways(features).Select(static row => row.Project).Concat(CarriedOptional(features).Select(static row => row.Project));

    /// <summary>Fails for code that uses an engine project which comes only with Optional Plugins that are off: the published Game would not compile.</summary>
    internal static void CheckCode(GameEntry game, PublishFeatures features)
    {
        var carried = Projects(features).ToHashSet(StringComparer.Ordinal);
        foreach (var (used, by) in game.EngineUse)
        {
            var bringing = Optional.Where(row => by.Contains(row.Project)).Select(static row => row.Plugin.Name).ToArray();
            if (bringing.Length == 0 || by.Overlaps(carried)) continue;
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"The Game's code uses {used}, which comes with {string.Join(" or ", bringing.Select(static id => $"\"{id}\""))}, but {ProjectManifestCodec.FileName} does not turn {(bringing.Length > 1 ? "one of them" : "it")} on.",
                hint: $"Add [plugins.\"{bringing[0]}\"] to {ProjectManifestCodec.FileName}, or turn it on in Project Settings.");
        }
    }

    /// <summary>The expression a published Game's generated entry point names its engine Plugins with.</summary>
    internal static string PublishedExpression(PublishFeatures features, string indent)
    {
        string List(IEnumerable<string> expressions) =>
            string.Concat(expressions.Select(expression => $"{indent}        {expression},\n"));
        var always = List(CarriedAlways(features).Select(static row => row.Expression));
        var optional = List(CarriedOptional(features).Select(static row => row.Expression));
        return $"new EnginePlugins(\n{indent}    [\n{always}{indent}    ],\n{indent}    [\n{optional}{indent}    ])";
    }
}
