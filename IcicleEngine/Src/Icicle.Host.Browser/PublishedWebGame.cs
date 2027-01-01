using System.Runtime.Versioning;
using System.Text;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render;

namespace Icicle.Host.Browser;

/// <summary>
/// The entry of a published Web Game: loads the bundle's Content Packs and Project Manifest over HTTP, mounts the Game on
/// <c>#icicle-canvas</c>, and lets it run once its start Scene is in the World.
/// </summary>
public static class PublishedWebGame
{
    private static BrowserAppHost? s_host;

    /// <summary>Boots the Game in the page: imports the browser bridge, starts, and is done when the first picture is whole.</summary>
    /// <param name="rootUrl">The address of the bundle, which is the folder of the page, with the slash at its end.</param>
    /// <param name="game">Makes the Plugin of the Game, once for each start.</param>
    /// <param name="engine">The engine Plugins the bundle links: those of every Game, and the Optional ones its Project turned on.</param>
    [SupportedOSPlatform("browser")]
    public static async Task BootAsync(string rootUrl, Func<IPlugin> game, EnginePlugins engine)
    {
        var bridge = await BrowserInterop.CreateBridgeAsync(rootUrl).ConfigureAwait(false);
        // The page takes its splash screen away when this is done.
        s_host = await StartAsync(bridge, rootUrl, game, engine, BrowserInterop.ReportFailure).ConfigureAwait(false);
    }

    /// <summary>Loads the bundle at <paramref name="rootUrl"/> and mounts the Game with its start Scene. It is done when the first picture is whole.</summary>
    /// <param name="onFailure">Receives the safe failure code of a failed Step or of a second start that failed.</param>
    public static async Task<BrowserAppHost> StartAsync(IBrowserBridge bridge, string rootUrl, Func<IPlugin> game,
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
        App Create(BrowserHost browserHost)
        {
            var chosen = (engine with { Published = true }).Choose(game(), manifest,
                StoragePlugin.ForProject(manifest.StorageId), content.CreatePlugin(manifest.AssetsDir, manifest.CodeDir));
            return App.Create(new AppOptions(
                chosen.Plugins,
                Configure: chosen.Options,
                Host: new BrowserRenderHostAdapter(browserHost, content.Index),
                Mode: AppMode.Play,
                // A Web Game reads no saved settings: it starts with the browser's fixed ones.
                ExecutorMode: (EcsSettings.PlatformFixed ?? new EcsSettings()).Mode,
                Profile: false,
                Echo: EngineLog.ToConsole,
                Start: browserHost.Start));
        }

        async Task LoadStartSceneAsync(App app)
        {
            if (startScene is null) return;
            var bytes = await app.Assets.ReadFileAsync(startScene).ConfigureAwait(false);
            var raw = await ProjectManifestCodec.ReadSceneRawAsync(
                startScene,
                () => Task.FromResult(Encoding.UTF8.GetString(bytes))).ConfigureAwait(false);
            try { SceneCodec.LoadScene(app.World, raw, SceneLoadMode.Replace); }
            catch (SceneError ex) { throw ex.InScene(startScene); }
        }

        var whole = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task AwaitPictureAsync(App app)
        {
            await FirstPicture.WholeAsync(app).ConfigureAwait(false);
            whole.TrySetResult();
        }
        var host = await BrowserAppHost.MountAsync(bridge, new BrowserAppMountOptions(
            Create,
            CanvasSelector: "#icicle-canvas",
            Files: content.CreateHostFiles(),
            OnFailure: onFailure,
            Begin: async app =>
            {
                await LoadStartSceneAsync(app).ConfigureAwait(false);
                // A Game that starts again before its first picture is whole leaves that to the App which takes its place.
                if (!whole.Task.IsCompleted) _ = AwaitPictureAsync(app);
            })).ConfigureAwait(false);
        await whole.Task.ConfigureAwait(false);
        return host;
    }
}
