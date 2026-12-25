using System.Runtime.Versioning;
using System.Text;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Text;

namespace Icicle.Host.Browser;

/// <summary>
/// The entry of a published Web Game: loads the bundle's Content Packs and Project Manifest over HTTP, mounts the Game as
/// App <c>main</c> on <c>#icicle-canvas</c>, and lets it run once its start Scene is in the World.
/// </summary>
public static class PublishedWebGame
{
    private static BrowserAppHost? s_host;

    /// <summary>Boots the Game in the page: imports the browser bridge, loads text shaping when the bundle ships it, then starts.</summary>
    /// <param name="textWasmUrl"><c>icicle-text.wasm</c>, or <see langword="null"/> when the bundle links no text.</param>
    /// <param name="extras">The engine Plugins the bundle links: Render and the features the Game uses.</param>
    [SupportedOSPlatform("browser")]
    public static async Task BootAsync(string bridgeUrl, string? textWasmUrl, string rootUrl, IPlugin game, IReadOnlyList<PluginRef> extras)
    {
        var bridge = await BrowserInterop.CreateBridgeAsync(bridgeUrl).ConfigureAwait(false);
        if (textWasmUrl is not null)
        {
            var textBackend = await BrowserTextBackend.LoadAsync(bridge, textWasmUrl).ConfigureAwait(false);
            TextEngine.RegisterDefaultBackendFactory(() => Task.FromResult<ITextRasterBackend>(textBackend));
        }
        s_host = await StartAsync(bridge, rootUrl, game, extras, BrowserInterop.ReportFailure).ConfigureAwait(false);
    }

    /// <summary>Loads the bundle at <paramref name="rootUrl"/> and mounts the Game, paused until its start Scene is loaded.</summary>
    /// <param name="onFailure">Receives the safe failure code of a failed Step.</param>
    public static async Task<BrowserAppHost> StartAsync(IBrowserBridge bridge, string rootUrl, IPlugin game,
        IReadOnlyList<PluginRef> extras, Action<string>? onFailure)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(game);
        var content = await BrowserContentAssets.LoadAsync(bridge, rootUrl).ConfigureAwait(false);
        async Task<string> ReadAsync(string path) => Encoding.UTF8.GetString(await HttpFileFetcher.FetchAsync(
            bridge, HttpFileFetcher.BuildProjectFileUrl(content.RootUrl, path, rawQuery: false), path).ConfigureAwait(false));
        var project = ProjectManifestCodec.FromManifest(
            content.RootUrl,
            ProjectManifestCodec.FromToml(await ReadAsync(ProjectManifestCodec.FileName).ConfigureAwait(false)),
            content.Manifest,
            baked: true,
            ReadAsync);
        var manifest = project.Manifest;
        var startScene = await project.GetStartScenePathAsync().ConfigureAwait(false);

        var mount = new BrowserAppMountOptions(
            "main",
            (browserHost, mode, exec) => App.Create(new AppOptions(
            [
                InspectionPlugin.Instance,
                StoragePlugin.ForProject(manifest.StorageId),
                content.CreatePlugin(manifest.AssetsDir, manifest.CodeDir),
                PluginRef.From(game),
                .. extras,
            ],
            Host: new BrowserRenderHostAdapter(browserHost),
            Mode: mode,
            ExecutorMode: exec,
            Profile: false)),
            Mode: AppMode.Play,
            // A Web Game reads no saved settings: it starts with the browser's fixed ones.
            ExecutorMode: (EcsSettings.PlatformFixed ?? new EcsSettings()).Mode,
            CanvasSelector: "#icicle-canvas",
            Paused: startScene is not null,
            Inspect: false,
            Files: content.CreateHostFiles(),
            OnFailure: onFailure);
        return await StartAsync(new BrowserAppHost(bridge), mount, startScene).ConfigureAwait(false);
    }

    /// <summary>
    /// Mounts <paramref name="mount"/> on <paramref name="host"/>, then loads <paramref name="startScene"/> into App <c>main</c>
    /// and resumes it. Disposes the host when any of it fails, so a Game never stays paused without an error.
    /// </summary>
    internal static async Task<BrowserAppHost> StartAsync(BrowserAppHost host, BrowserAppMountOptions mount, string? startScene)
    {
        try
        {
            await host.MountAsync(mount).ConfigureAwait(false);
            if (startScene is not null)
            {
                var app = host.TryGetApp("main")
                    ?? throw new InvalidOperationException($"The start Scene \"{startScene}\" has no App \"main\" to load into.");
                var bytes = await app.Assets.ReadFileAsync(startScene).ConfigureAwait(false);
                var raw = await ProjectManifestCodec.ReadSceneRawAsync(
                    startScene,
                    () => Task.FromResult(Encoding.UTF8.GetString(bytes))).ConfigureAwait(false);
                SceneCodec.LoadScene(app.World, raw, SceneLoadMode.Replace);
                host.Resume("main");
            }
            return host;
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
