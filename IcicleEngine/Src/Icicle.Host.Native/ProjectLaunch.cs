using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Host.Native;

/// <summary>Owns a started headless <see cref="Core.App"/>, its optional Roslyn revision, and any borrowed shared <see cref="IGpuDevice"/>.</summary>
public sealed class StartedHeadlessApp : IAsyncDisposable
{
    private readonly Func<Task<IGpuDevice>?> _takeLentDevice;
    private int _disposed;

    internal StartedHeadlessApp(
        App app,
        LoadedGameRevision? revision,
        string root,
        Func<Task<IGpuDevice>?> takeLentDevice)
    {
        App = app;
        Revision = revision;
        Root = root;
        _takeLentDevice = takeLentDevice;
    }

    public App App { get; }
    public LoadedGameRevision? Revision { get; }
    public string Root { get; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Exception? appError = null;
        try
        {
            await App.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            appError = ex;
        }
        finally
        {
            Revision?.Unload();
            await NativeProjectLaunch.DestroyLentDeviceAsync(_takeLentDevice()).ConfigureAwait(false);
        }

        if (appError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(appError).Throw();
    }
}

internal sealed record OpenedProjectLaunch(
    OpenedProject Project,
    ContentPackSet? PackSet,
    IReadOnlyList<AssetMount> Mounts,
    string? StartScenePath,
    string? GameRel) : IDisposable
{
    public void Dispose() => PackSet?.Dispose();
}

/// <summary>Shared Project / Content Pack launch mechanics used by both <see cref="HeadlessRunner"/> and <see cref="NativeAppHost"/>.</summary>
internal static class NativeProjectLaunch
{
    public static bool IsContentExcluded(IReadOnlyList<string>? without) =>
        without is { Count: > 0 } list && list.Contains(ContentDirectoryPlugin.PluginName, StringComparer.Ordinal);

    public static async Task<OpenedProjectLaunch?> OpenAsync(
        string gamePath,
        bool useBaked,
        bool requireBaked,
        string? assetsDir,
        IReadOnlyList<AssetMount>? mountsOverride,
        string? sceneOverride,
        bool needGamePath,
        CancellationToken ct)
    {
        var opened = await GameLoader.OpenProjectWithPacksAsync(gamePath, baked: useBaked, ct).ConfigureAwait(false);
        if (opened is not { Project: var project, PackSet: var packSet })
            return null;

        try
        {
            if (requireBaked && !project.Baked)
            {
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    $"Project \"{project.Root}\" has no packaged content (no *{ContentPack.FileExtension} files in {AssetManifest.ContentDirName}/).",
                    hint: "Run `icicle bake` first or omit --baked.");
            }

            var mounts = mountsOverride ?? (project.Baked
                ? AssetMounts.ContentMounts(project.Root, project.Manifest)
                : AssetMounts.ProjectMounts(project.Root, project.Manifest, assetsDir is null ? null : Path.GetFullPath(assetsDir)));

            var gameRel = needGamePath
                ? await project.GetGamePathAsync().ConfigureAwait(false)
                : null;

            var startRel = sceneOverride ?? await project.GetStartScenePathAsync().ConfigureAwait(false);
            var startScene = startRel is null
                ? null
                : (project.Baked ? startRel : GameLoader.SceneFileOf(project, startRel));

            return new OpenedProjectLaunch(project, packSet, mounts, startScene, gameRel);
        }
        catch
        {
            packSet?.Dispose();
            throw;
        }
    }

    public static IHostFiles? ResolveHostFiles(
        bool baked,
        ContentPackSet? packSet,
        IReadOnlyList<AssetMount>? mounts,
        IReadOnlyList<string>? without,
        IHostFiles? explicitFiles = null)
    {
        if (explicitFiles is not null)
            return explicitFiles;
        return baked && packSet is not null && mounts is { Count: > 0 } && !IsContentExcluded(without)
            ? packSet.CreateHostFiles()
            : null;
    }

    public static PluginRef? TryCreateAssetPlugin(
        bool baked,
        ContentPackSet? packSet,
        IReadOnlyList<AssetMount>? mounts,
        IReadOnlyList<string>? without,
        bool ownsPackSet,
        out bool tookPackSet)
    {
        tookPackSet = false;
        if (mounts is not { Count: > 0 })
            return null;
        if (!baked)
            return AssetDirectoryPlugin.Create(mounts);
        if (IsContentExcluded(without))
            return new PluginDefinition(ContentDirectoryPlugin.PluginName);
        if (packSet is not null)
        {
            tookPackSet = ownsPackSet;
            return ContentDirectoryPlugin.Create(packSet, mounts, ownsPackSet);
        }
        return ContentDirectoryPlugin.Create(mounts);
    }

    public static string NormalizePackagedScenePath(string scenePath, string root)
    {
        var rel = Path.IsPathRooted(scenePath)
            ? Path.GetRelativePath(root, scenePath).Replace('\\', '/')
            : scenePath;
        return AssetPath.Normalize(rel);
    }

    public static bool SceneExists(
        bool baked,
        ContentPackSet? packSet,
        OpenedProject? project,
        string? root,
        string scenePath)
    {
        var baseRoot = project?.Root ?? root ?? ".";
        if (baked && packSet is not null)
        {
            var rel = Path.IsPathRooted(scenePath)
                ? Path.GetRelativePath(baseRoot, scenePath).Replace('\\', '/')
                : scenePath;
            return AssetPath.TryNormalize(rel, out var norm) && packSet.Index.ContainsAsset(norm);
        }
        var full = project is not null
            ? GameLoader.SceneFileOf(project, scenePath)
            : Path.GetFullPath(scenePath, baseRoot);
        return File.Exists(full);
    }

    public static Task<JsonObject> ReadSceneAsync(
        App app,
        bool baked,
        OpenedProject? project,
        string? root,
        string scenePath,
        string displayName,
        CancellationToken ct)
    {
        var baseRoot = project?.Root ?? root ?? ".";
        if (baked)
        {
            var norm = NormalizePackagedScenePath(scenePath, baseRoot);
            return ProjectManifestCodec.ReadSceneRawAsync(
                norm,
                async () => Encoding.UTF8.GetString(await app.Assets.ReadFileAsync(norm, ct).ConfigureAwait(false)));
        }

        var full = project is not null
            ? GameLoader.SceneFileOf(project, scenePath)
            : Path.GetFullPath(scenePath, baseRoot);
        return ProjectManifestCodec.ReadSceneRawAsync(
            displayName,
            async () =>
            {
                try { return await File.ReadAllTextAsync(full, Encoding.UTF8, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    throw new NotFoundError($"No scene \"{displayName}\".", ex);
                }
            });
    }

    public static async Task DestroyLentDeviceAsync(Task<IGpuDevice>? lent)
    {
        if (lent is null)
            return;
        try
        {
            var dev = await lent.ConfigureAwait(false);
            dev.Destroy();
        }
        catch
        {
            // Ignore device loss or init failure on shutdown.
        }
    }
}
