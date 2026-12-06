using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor;
using Icicle.Editor.Dock;
using Icicle.Editor.Themes;
using Icicle.Host.Native;
using Icicle.IO;
using CliPublishTarget = Icicle.Cli.PublishTarget;
using EditorOpenedProject = Icicle.Editor.OpenedProject;
using EditorPreferenceFile = Icicle.Editor.PreferenceFile;
using EditorPublishResult = Icicle.Editor.PublishProjectResult;
using EditorPublishTarget = Icicle.Editor.PublishTarget;
using IoPreferenceFile = Icicle.IO.PreferenceFile;

namespace Icicle.Cli;

/// <summary>
/// CLI-side <see cref="IProjectSession"/> backing the Editor's Start Screen and <c>project.*</c> commands:
/// opens, creates, closes, browses, checks existence, publishes via <see cref="Publish.PublishProjectAsync"/>,
/// and reveals the most recently published output directory.
/// </summary>
public sealed class CliProjectSession : IProjectSession
{
    private readonly NativeAppHost _host;
    private readonly IReadOnlyList<string> _roots;
    private readonly bool _allowReveal;
    private readonly ISystemFiles _systemFiles;
    private readonly CliAppOptions? _cliOptions;
    private string? _lastPublishedDir;

    public CliProjectSession(
        NativeAppHost host,
        IReadOnlyList<string> templateRoots,
        IReadOnlyList<string> templates,
        string? home = null,
        bool allowReveal = true,
        ISystemFiles? systemFiles = null,
        CliAppOptions? cliOptions = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _roots = templateRoots ?? throw new ArgumentNullException(nameof(templateRoots));
        Templates = templates ?? throw new ArgumentNullException(nameof(templates));
        Home = string.IsNullOrEmpty(home)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : home;
        _allowReveal = allowReveal;
        _systemFiles = systemFiles ?? SystemFiles.Create();
        _cliOptions = cliOptions;
    }

    public IReadOnlyList<string> Templates { get; }
    public string Home { get; }
    public bool SupportsPublish => true;
    public bool SupportsPatch => true;
    public bool SupportsRevealPath => _allowReveal;

    /// <summary>Returns the default shipped template roots (<c>Templates/</c>) when inside a repo checkout.</summary>
    public static IReadOnlyList<string> DefaultTemplateRoots(string? repoRootOverride = null)
    {
        var root = repoRootOverride ?? Publish.FindRepoRoot();
        if (root is null) return [];
        return
        [
            Path.Combine(root, "Templates"),
        ];
    }

    /// <summary>Filters <paramref name="offered"/> to templates actually discovered under <paramref name="roots"/>, preserving display order.</summary>
    public static IReadOnlyList<string> StartTemplates(
        IReadOnlyList<string> roots,
        IReadOnlyList<string>? offered = null)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var discovered = ProjectTemplateCopier.ListProjectTemplates(roots);
        var list = offered ?? Launch.ProjectTemplates;
        return list.Where(t => discovered.Contains(t, StringComparer.Ordinal)).ToArray();
    }

    /// <summary>Binds a project's per-project Editor files under <c>&lt;root&gt;/.icicle/editor/</c>.</summary>
    public static EditorOpenedProject ProjectFiles(string root, string? codeDir = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        return new EditorOpenedProject(
            Path: root,
            Layout: new ProjectFileLayoutStore(new ProjectEditorFile(root, "layout.toml")),
            Hierarchy: new ProjectFileLayoutStore(new ProjectEditorFile(root, "hierarchy.toml")),
            VfxGraph: new ProjectFileLayoutStore(new ProjectEditorFile(root, "vfx-graph.toml")),
            Assets: new ProjectFileLayoutStore(new ProjectEditorFile(root, "assets.toml")),
            Recovery: new ProjectFileRecoveryStore(new ProjectEditorFile(root, "recovery.json")),
            CodeDir: codeDir);
    }

    /// <summary>Returns a read-only <c>hierarchy.toml</c> store so headless shots never write into a Project.</summary>
    public static ILayoutStore ReadOnlyHierarchyStore(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        return new ReadOnlyProjectFileLayoutStore(new ProjectEditorFile(root, "hierarchy.toml"));
    }

    /// <summary>Assigns missing Asset Ids across a Project directory using CLI offline asset plugins.</summary>
    public static Task<ProjectIdsResult> AssignIdsAsync(
        string projectDir,
        bool fix = false,
        IReadOnlyList<PluginRef>? extraPlugins = null,
        CancellationToken cancellationToken = default) =>
        ProjectIds.AssignProjectIdsAsync(
            projectDir,
            fix: fix,
            extraPlugins: extraPlugins ?? CliEnginePlugins.OfflineAssets,
            cancellationToken: cancellationToken);

    /// <summary>Adapts the disk-backed <see cref="UserPreferenceStore"/> (<c>settings.toml</c>, <c>keymap.toml</c>, <c>history.toml</c>, <c>layouts.toml</c>, <c>recent.toml</c>, and user themes) to <see cref="IUserPreferenceStore"/>.</summary>
    public static IUserPreferenceStore CreatePreferenceStore(
        string? configDir = null,
        bool allowWatch = true,
        bool ignoreSettings = false)
    {
        var dir = string.IsNullOrEmpty(configDir) ? UserConfigPaths.UserConfigDir() : configDir;
        return new UserPreferenceStoreAdapter(new UserPreferenceStore(dir), allowWatch, ignoreSettings);
    }

    public async Task<EditorOpenedProject> OpenAsync(string dir)
    {
        ArgumentException.ThrowIfNullOrEmpty(dir);
        var root = Path.GetFullPath(Expand(dir));
        var before = _host.Project?.Root;
        try
        {
            await _host.OpenProjectAsync(root).ConfigureAwait(false);
        }
        catch
        {
            if (!string.Equals(_host.Project?.Root, before, StringComparison.Ordinal))
            {
                try
                {
                    if (before is not null)
                        await _host.OpenProjectAsync(before).ConfigureAwait(false);
                    else
                        await _host.CloseProjectAsync().ConfigureAwait(false);
                }
                catch
                {
                    try { await _host.CloseProjectAsync().ConfigureAwait(false); }
                    catch { /* Best-effort rollback on failed open. */ }
                }
            }
            throw;
        }
        return ProjectFiles(root, _host.Project?.Manifest.CodeDir);
    }

    public async Task<string?> CreateAsync(NewProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var target = Path.Combine(Expand(project.Location), project.Name);
        var copied = await ProjectTemplateCopier.CopyProjectTemplateAsync(_roots, project.Template, target).ConfigureAwait(false);
        if (copied.IsOk)
            return copied.Directory;
        if (copied.FailureReason == CopyProjectTemplateFailureReason.NotEmpty)
            return null;
        throw new IcicleError(
            IcicleErrorCodes.InvalidInput,
            $"Unknown template \"{project.Template}\".",
            data: new JsonObject { ["candidates"] = JsonUtil.StringArray(copied.Available) });
    }

    public Task CloseAsync() => _host.CloseProjectAsync();

    public Task<IReadOnlyList<bool>> ExistsAsync(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var result = new bool[paths.Count];
        for (var i = 0; i < paths.Count; i++)
            result[i] = Directory.Exists(paths[i]);
        return Task.FromResult<IReadOnlyList<bool>>(result);
    }

    public Task<BrowseResult> BrowseAsync(string dir)
    {
        ArgumentException.ThrowIfNullOrEmpty(dir);
        var at = Path.GetFullPath(Expand(dir));
        var folders = new List<string>();
        try
        {
            foreach (var entry in Directory.EnumerateDirectories(at))
            {
                var name = Path.GetFileName(entry);
                if (!string.IsNullOrEmpty(name) && !name.StartsWith('.'))
                    folders.Add(entry);
            }
            folders.Sort(StringComparer.Ordinal);
        }
        catch
        {
            // Missing or unreadable directories return an empty listing.
        }
        var parent = Path.GetDirectoryName(at);
        if (string.Equals(parent, at, StringComparison.Ordinal))
            parent = null;
        return Task.FromResult(new BrowseResult(parent, folders));
    }

    public async Task<EditorPublishResult> PublishAsync(PublishProjectRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var root = _host.Project?.Root
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "No Project is open to publish.");
        var cliTarget = request.Target == EditorPublishTarget.Web
            ? CliPublishTarget.Web
            : CliPublishTarget.Desktop;
        var profile = request.Profile switch
        {
            null or "" or "aot" => PublishProfile.Aot,
            "split" => PublishProfile.Split,
            var bad => throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Unknown publish profile \"{bad}\" (expected \"aot\" or \"split\")."),
        };
        var res = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = root,
            Target = cliTarget,
            OutDir = Path.GetFullPath(Expand(request.OutDir)),
            Name = request.Name,
            Bake = request.Bake ?? true,
            Profile = profile,
            BuildTimestamp = request.Timestamp,
            Threads = request.Threads ?? false,
            IncludeFonts = request.IncludeFonts ?? false,
            RepoRoot = _cliOptions?.RepoRoot,
            NativeBuildDir = _cliOptions?.NativeBuildDir,
            ExtraPlugins = _cliOptions?.OfflineAssetPlugins ?? CliEnginePlugins.OfflineAssets,
            RunProcess = _cliOptions?.ProcessRunner,
        }).ConfigureAwait(false);
        _lastPublishedDir = Path.GetFullPath(res.OutputDir);
        var editorTarget = res.Target == CliPublishTarget.Web
            ? EditorPublishTarget.Web
            : EditorPublishTarget.Desktop;
        return new EditorPublishResult(editorTarget, res.OutputDir, res.Entry, res.BakedAssets, res.BuildTimestamp);
    }

    public async Task<PatchProjectResult> PatchAsync(PatchProjectRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var root = _host.Project?.Root
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "No Project is open to patch.");
        var res = await Patch.BuildPatchAsync(new BuildPatchOptions
        {
            ProjectDir = root,
            BasePath = string.IsNullOrWhiteSpace(request.BasePath) ? null : Path.GetFullPath(Expand(request.BasePath)),
            OutPath = Path.GetFullPath(Expand(request.OutPath)),
            IncludeAssets = request.Assets,
            IncludeAssemblies = request.Assemblies,
            DeleteEntries = request.Delete,
            BuildTimestamp = request.Timestamp,
            Name = request.Name,
            AssetsOnly = request.AssetsOnly ?? false,
            IncludeFonts = request.IncludeFonts ?? false,
            RepoRoot = _cliOptions?.RepoRoot,
            ExtraPlugins = _cliOptions?.OfflineAssetPlugins ?? CliEnginePlugins.OfflineAssets,
            RunProcess = _cliOptions?.ProcessRunner,
        }).ConfigureAwait(false);
        _lastPublishedDir = Path.GetDirectoryName(Path.GetFullPath(res.PackPath));
        return new PatchProjectResult(
            res.BuildTimestamp,
            res.PackPath,
            res.AddedAssets,
            res.ChangedAssets,
            res.DeletedEntries,
            res.UpdatedAssemblies,
            res.UnchangedSkipped);
    }

    public Task RevealPathAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var at = Path.GetFullPath(Expand(path));
        if (_lastPublishedDir is null || !string.Equals(at, _lastPublishedDir, StringComparison.Ordinal))
        {
            throw new IcicleError(
                IcicleErrorCodes.Forbidden,
                "Only the most recently published output directory can be revealed.");
        }
        return _systemFiles.RevealAsync(at, isDirectory: true);
    }

    private string Expand(string path)
    {
        if (path.Length == 0 || path[0] != '~')
            return path;
        if (path.Length == 1)
            return Home;
        if (path[1] is '/' or '\\')
            return Home + path[1..];
        return path;
    }

    private sealed class ProjectFileLayoutStore(ProjectEditorFile file) : ILayoutStore
    {
        public Task<string?> ReadAsync() => file.ReadAsync();
        public Task WriteAsync(string text) => file.WriteAsync(text);
    }

    private sealed class ReadOnlyProjectFileLayoutStore(ProjectEditorFile file) : ILayoutStore
    {
        public Task<string?> ReadAsync() => file.ReadAsync();
        public Task WriteAsync(string text) => Task.CompletedTask;
    }

    private sealed class ProjectFileRecoveryStore(ProjectEditorFile file) : IRecoveryStore
    {
        public Task<string?> ReadAsync() => file.ReadAsync();
        public Task WriteAsync(string text) => file.WriteAsync(text);
        public Task RemoveAsync() => file.RemoveAsync();
    }

    private sealed class UserPreferenceStoreAdapter(
        UserPreferenceStore inner,
        bool allowWatch,
        bool ignoreSettings) : IUserPreferenceStore
    {
        public Task<JsonObject> ReadSettingsAsync(EditorPreferenceFile file = EditorPreferenceFile.Settings) =>
            ignoreSettings
                ? Task.FromResult(new JsonObject())
                : inner.ReadSettingsAsync(MapFile(file));

        public Task<bool> WriteSettingAsync(
            string table,
            string key,
            JsonNode? value,
            EditorPreferenceFile file = EditorPreferenceFile.Settings) =>
            inner.WriteSettingAsync(table, key, value, MapFile(file));

        public Task<bool> WriteSettingsAsync(JsonObject doc, EditorPreferenceFile file) =>
            inner.WriteSettingsAsync(doc, MapFile(file));

        public async Task<IReadOnlyList<UserThemeFile>> ListThemesAsync()
        {
            var items = await inner.ListThemesAsync().ConfigureAwait(false);
            var list = new UserThemeFile[items.Count];
            for (var i = 0; i < items.Count; i++)
                list[i] = new UserThemeFile(items[i].Id, items[i].Path, items[i].Text);
            return list;
        }

        public Task<string> WriteThemeAsync(string id, string text) => inner.WriteThemeAsync(id, text);
        public Task DeleteThemeAsync(string id) => inner.DeleteThemeAsync(id);

        public Action? Watch(Action listener)
        {
            if (!allowWatch) return null;
            var sub = inner.Watch(listener);
            return sub.Dispose;
        }

        private static IoPreferenceFile MapFile(EditorPreferenceFile file) => file switch
        {
            EditorPreferenceFile.Keymap => IoPreferenceFile.Keymap,
            EditorPreferenceFile.History => IoPreferenceFile.History,
            EditorPreferenceFile.Layouts => IoPreferenceFile.Layouts,
            EditorPreferenceFile.Recent => IoPreferenceFile.Recent,
            _ => IoPreferenceFile.Settings,
        };
    }
}
