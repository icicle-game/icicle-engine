using System.Runtime.Versioning;
using System.Text;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Text;

namespace Icicle.Host.Browser;

/// <summary>
/// The entry of a published Web Game: loads the bundle's Content Packs and Project Manifest over HTTP, mounts the Game on
/// <c>#icicle-canvas</c>, and lets it run once its start Scene is in the World.
/// </summary>
public static class PublishedWebGame
{
    private static BrowserAppHost? s_host;

    /// <summary>Boots the Game in the page: imports the browser bridge, loads text shaping when the bundle ships it, then starts.</summary>
    /// <param name="textWasmUrl"><c>icicle-text.wasm</c>, or <see langword="null"/> when the bundle links no text.</param>
    /// <param name="engine">The engine Plugins the bundle links: those of every Game, and the Optional ones its Project turned on.</param>
    [SupportedOSPlatform("browser")]
    public static async Task BootAsync(string bridgeUrl, string? textWasmUrl, string rootUrl, IPlugin game, EnginePlugins engine)
    {
        var bridge = await BrowserInterop.CreateBridgeAsync(bridgeUrl).ConfigureAwait(false);
        if (textWasmUrl is not null)
        {
            var textBackend = await BrowserTextBackend.LoadAsync(bridge, textWasmUrl).ConfigureAwait(false);
            TextEngine.RegisterDefaultBackendFactory(() => Task.FromResult<ITextRasterBackend>(textBackend));
        }
        s_host = await StartAsync(bridge, rootUrl, game, engine, BrowserInterop.ReportFailure).ConfigureAwait(false);
    }

    /// <summary>Loads the bundle at <paramref name="rootUrl"/> and mounts the Game, paused until its start Scene is loaded.</summary>
    /// <param name="onFailure">Receives the safe failure code of a failed Step.</param>
    public static async Task<BrowserAppHost> StartAsync(IBrowserBridge bridge, string rootUrl, IPlugin game,
        EnginePlugins engine, Action<string>? onFailure)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(game);
        var content = await BrowserContentAssets.LoadAsync(bridge, rootUrl).ConfigureAwait(false);
        async Task<string> ReadAsync(string path) => Encoding.UTF8.GetString(await HttpFileFetcher.FetchAsync(
            bridge, HttpFileFetcher.BuildProjectFileUrl(content.RootUrl, path), path).ConfigureAwait(false));
        var project = ProjectManifestCodec.FromManifest(
            content.RootUrl,
            ProjectManifestCodec.FromToml(await ReadAsync(ProjectManifestCodec.FileName).ConfigureAwait(false)),
            content.Manifest,
            baked: true,
            ReadAsync);
        var manifest = project.Manifest;
        var startScene = await project.GetStartScenePathAsync().ConfigureAwait(false);
        var chosen = (engine with { Published = true }).Choose(game, manifest,
            StoragePlugin.ForProject(manifest.StorageId), content.CreatePlugin(manifest.AssetsDir, manifest.CodeDir));

        var host = await BrowserAppHost.MountAsync(bridge, new BrowserAppMountOptions(
            browserHost => App.Create(new AppOptions(
            chosen.Plugins,
            Configure: chosen.Options,
            Host: new BrowserRenderHostAdapter(browserHost),
            Mode: AppMode.Play,
            // A Web Game reads no saved settings: it starts with the browser's fixed ones.
            ExecutorMode: (EcsSettings.PlatformFixed ?? new EcsSettings()).Mode,
            Profile: false,
            Echo: EngineLog.ToConsole)),
            CanvasSelector: "#icicle-canvas",
            Paused: startScene is not null,
            Files: content.CreateHostFiles(),
            OnFailure: onFailure)).ConfigureAwait(false);
        if (startScene is null) return host;
        try
        {
            var bytes = await host.App.Assets.ReadFileAsync(startScene).ConfigureAwait(false);
            var raw = await ProjectManifestCodec.ReadSceneRawAsync(
                startScene,
                () => Task.FromResult(Encoding.UTF8.GetString(bytes))).ConfigureAwait(false);
            try { SceneCodec.LoadScene(host.App.World, raw, SceneLoadMode.Replace); }
            catch (SceneError ex) { throw ex.InScene(startScene); }
            host.Resume();
            return host;
        }
        catch
        {
            // Without its start Scene the Game would stay paused with nothing on the page.
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
