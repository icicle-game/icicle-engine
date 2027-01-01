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
using Icicle.Text.Fonts;
using Icicle.UI;
using Icicle.Vrm;

namespace Icicle.Cli;

/// <summary>The kinds of release, for what only some of them carry.</summary>
[Flags]
internal enum Releases
{
    Desktop = 1,
    Web = 2,
    Android = 4,
    Ios = 8,
    Mobile = Android | Ios,
    Native = Desktop | Mobile,
    All = Native | Web,
}

/// <summary>Something that a release carries beside the code of the engine.</summary>
/// <param name="In">The releases that carry it.</param>
/// <param name="File">A native library by its base name, or in a web release the file of the engine that goes beside the page; <see langword="null"/> for what is inside an assembly.</param>
/// <param name="Licenses">The licences of what is in it, as files of the engine.</param>
/// <param name="Start">The line of the entry point that makes it ready.</param>
/// <param name="Override">The environment variable that names another copy of the library.</param>
/// <param name="Permission">What the Game may do on Android only when its package says so.</param>
internal sealed record Part(Releases In, string? File = null, string[]? Licenses = null, string? Start = null, string? Override = null, string? Permission = null);

/// <summary>The engine Plugins of every App a command opens, and all that a published Game carries of the engine.</summary>
public static class CliEnginePlugins
{
    /// <summary>What a release carries of one engine project.</summary>
    /// <param name="Home">A class of the project: its namespace and its project are what a published Game that carries it names.</param>
    private record Module(Type Home, params Part[] Parts)
    {
        public string Project => Home.Assembly.GetName().Name!;
    }

    /// <param name="Home">The class whose member the Plugin is.</param>
    /// <param name="Parts">What a release that carries the Plugin has for it beside its project.</param>
    /// <param name="Expression">The Plugin as written here, which the generated entry point of a published Game repeats.</param>
    private sealed record Row<T>(Type Home, T Plugin, Part[]? Parts = null, [CallerArgumentExpression(nameof(Plugin))] string Expression = "") : Module(Home, Parts ?? []);

    private static readonly string[] SoundLicenses = ["Native/Desktop/Licenses/IRC_Composite-PublicDomain.txt", "Native/Desktop/Licenses/miniaudio-MIT-0.txt", "Native/Desktop/Licenses/stb_vorbis-MIT.txt"];
    private static readonly string[] ShapingLicenses = ["Native/Text/Licenses/FTL.txt", "Native/Text/Licenses/HarfBuzz-MIT.txt"];
    private static readonly string[] JoltLicenses = ["Native/Jolt/Licenses/JoltPhysics-MIT.txt"];

    /// <summary>What every release has.</summary>
    private static readonly Part[] InEvery =
    [
        new(Releases.All, Licenses: ["Src/Icicle.Host.Native/Licenses/dotnet-LICENSE.txt", "Src/Icicle.Host.Native/Licenses/dotnet-ThirdPartyNotices.txt"]),
        new(Releases.Android, Licenses: ["Src/Icicle.Host.Native/Licenses/dotnet-android-ThirdPartyNotices.txt"]),
        new(Releases.All, Licenses: ["Src/Icicle.Render/Licenses/FidelityFX-FSR-MIT.txt"]),
        new(Releases.Native, "wgpu_native", ["Native/WebGpu/LICENSE.wgpu-native-APACHE", "Native/WebGpu/LICENSE.wgpu-native-MIT"], Override: "ICICLE_WGPU_NATIVE_LIB"),
        new(Releases.Desktop, "icicle_desktop", ["Native/Desktop/Licenses/GLFW-Zlib.txt", .. SoundLicenses], Override: "ICICLE_DESKTOP_ADDON"),
        new(Releases.Native, "icicle_text", ShapingLicenses, Override: "ICICLE_TEXT_LIB"),
        new(Releases.Web, "Src/Icicle.Host.Browser/wwwroot/icicle-browser.js"),
    ];

    /// <summary>The built-in fonts, which are no Plugin of their own.</summary>
    private static readonly Module Fonts = new(typeof(BuiltInFonts),
        new Part(Releases.All, Start: "BuiltInFonts.Register();", Licenses:
        [
            "Native/Text/Licenses/Lucide-ISC.txt", "Native/Text/Licenses/OFL-1.1-Inter.txt",
            "Native/Text/Licenses/OFL-1.1-JetBrainsMono.txt", "Native/Text/Licenses/OFL-1.1-NotoSansSC.txt",
        ]),
        new Part(Releases.Web, "Native/Wasm/icicle-text.wasm", ShapingLicenses, "await BrowserTextBackend.RegisterAsync(rootUrl).ConfigureAwait(false);"));

    private static readonly Row<PluginRef>[] AlwaysOn =
    [
        new(typeof(RenderPlugins), RenderPlugins.Default),
        new(typeof(LightmapBakePlugin), LightmapBakePlugin.Plugin),
        new(typeof(ImportersPlugin), ImportersPlugin.Instance,
            [new(Releases.All, Licenses: ["Src/Icicle.Importers/Licenses/MikkTSpace-Zlib.txt", "Src/Icicle.Importers/Licenses/meshoptimizer-MIT.txt"])]),
        new(typeof(InputPlugin), InputPlugin.Instance),
        new(typeof(DevConsolePlugin), DevConsolePlugin.Instance),
    ];

    // Where nothing else orders two Systems, those of a later row run later: physics moves what the others asked it to.
    private static readonly Row<IPlugin>[] Optional =
    [
        new(typeof(AnimationPlugin), AnimationPlugin.Instance),
        new(typeof(ParticlePlugin), ParticlePlugin.Plugin),
        new(typeof(VrmMaterialsPlugin), VrmMaterialsPlugin.Plugin),
        new(typeof(AudioPlugin), AudioPlugin.Instance, [new(Releases.Mobile, "icicle_mobile_audio", SoundLicenses, "game.UseAudio();")]),
        new(typeof(CutscenePlugin), CutscenePlugin.Instance),
        new(typeof(LogicPlugin), LogicPlugin.Instance),
        new(typeof(StateTreePlugin), StateTreePlugin.Instance),
        new(typeof(NavPlugin), NavPlugin.Instance),
        new(typeof(WaterPlugin), WaterPlugin.Instance),
        new(typeof(TerrainPlugin), TerrainPlugin.Instance),
        new(typeof(PlantsPlugin), PlantsPlugin.Instance),
        new(typeof(JoltPhysicsPlugin), JoltPhysicsPlugin.Instance,
        [
            new(Releases.Native, "icicle_jolt", JoltLicenses, Override: "ICICLE_JOLT_LIB"),
            new(Releases.Web, "Native/Wasm/icicle-jolt.wasm", JoltLicenses, "JoltPhysicsBackend.RegisterDefaultBridge(await BrowserJoltBridge.LoadAsync(rootUrl).ConfigureAwait(false));"),
        ]),
        new(typeof(FootIkPlugin), FootIkPlugin.Plugin),
        new(typeof(RootMotionPlugin), RootMotionPlugin.Plugin),
        new(typeof(RagdollPlugin), RagdollPlugin.Plugin),
        new(typeof(SoundOcclusionPlugin), SoundOcclusionPlugin.Plugin),
        new(typeof(NetPlugin), NetPlugin.Instance,
            [
                new(Releases.Web, "Src/Icicle.Host.Browser/wwwroot/icicle-net.js", Start: "await BrowserConnection.LoadAsync(rootUrl).ConfigureAwait(false);"),
                new(Releases.Mobile, Permission: "android.permission.INTERNET"),
            ]),
        new(typeof(UiPlugin), UiPlugin.Plugin, [new(Releases.All, Licenses: ["Src/Icicle.UI/Licenses/WindowsTerminal-MIT.txt"])]),
    ];

    /// <summary>All of them; <c>--without</c> leaves one out.</summary>
    public static EnginePlugins Default { get; } = new(
        Array.ConvertAll(AlwaysOn, static row => row.Plugin), Array.ConvertAll(Optional, static row => row.Plugin));

    // Baking lightmaps is work for the Editor, and only loose assets are imported while the Game runs.
    private static IEnumerable<Row<PluginRef>> CarriedAlways(PublishFeatures features) => AlwaysOn.Where(row =>
        row.Home != typeof(LightmapBakePlugin) && (features.Importers || row.Home != typeof(ImportersPlugin)) && (features.DevConsole || row.Home != typeof(DevConsolePlugin)));

    private static IEnumerable<Row<IPlugin>> CarriedOptional(PublishFeatures features) => Optional.Where(row => features.Has(row.Plugin.Name));

    private static IEnumerable<Module> Carried(PublishFeatures features) =>
        [.. CarriedAlways(features), .. CarriedOptional(features), .. features.Fonts ? [Fonts] : (Module[])[]];

    /// <summary>The namespaces that the entry point of a published Game opens for what it carries.</summary>
    internal static IEnumerable<string> Namespaces(PublishFeatures features) => Carried(features).Select(static module => module.Home.Namespace!);

    /// <summary>The engine projects that a published Game carries beside those of its Host.</summary>
    internal static IEnumerable<string> Projects(PublishFeatures features) => Carried(features).Select(static module => module.Project);

    /// <summary>What a release carries beside the code of the engine.</summary>
    internal static IEnumerable<Part> Parts(PublishFeatures features, Releases release) =>
        InEvery.Concat(Carried(features).SelectMany(static module => module.Parts)).Where(part => part.In.HasFlag(release));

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
