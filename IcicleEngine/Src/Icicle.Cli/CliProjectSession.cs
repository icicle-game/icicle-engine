using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor;
using Icicle.Editor.Dock;
using Icicle.Editor.Themes;
using Icicle.Host.Native;
using CliPublishTarget = Icicle.Cli.PublishTarget;
using EditorOpenedProject = Icicle.Editor.OpenedProject;
using EditorPreferenceFile = Icicle.Editor.PreferenceFile;
using EditorPublishResult = Icicle.Editor.PublishProjectResult;
using EditorPublishTarget = Icicle.Editor.PublishTarget;
using IoPreferenceFile = Icicle.Host.Native.PreferenceFile;

namespace Icicle.Cli;

/// <summary>
/// CLI-side <see cref="IProjectSession"/> backing the Editor's Start Screen and <c>project.*</c> commands:
/// opens, creates, closes, browses, checks existence, publishes via <see cref="Publish.PublishProjectAsync"/>,
/// and reveals the most recently published output directory.
/// </summary>
public sealed class CliProjectSession : IProjectSession
{
    private readonly NativeAppHost _host;
    private readonly string? _offeredRoot;
    private readonly bool _allowReveal;
    private readonly ISystemFiles _systemFiles;
    private readonly CliAppOptions? _cliOptions;
    private string? _lastPublishedDir;

    public CliProjectSession(
        NativeAppHost host,
        string? offeredRoot,
        string? home = null,
        bool allowReveal = true,
        ISystemFiles? systemFiles = null,
        CliAppOptions? cliOptions = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _offeredRoot = offeredRoot;
        Offered = OfferedUnder(offeredRoot);
        Home = string.IsNullOrEmpty(home)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : home;
        _allowReveal = allowReveal;
        _systemFiles = systemFiles ?? SystemFiles.Create();
        _cliOptions = cliOptions;
    }

    public IReadOnlyList<OfferedProject> Offered { get; }
    public string Home { get; }
    public bool SupportsPublish => true;
    public bool SupportsPatch => true;
    public bool SupportsRevealPath => _allowReveal;

    /// <summary>The directory with <c>Templates/</c> and <c>Examples/</c>: the checkout, or the one of the executable.</summary>
    public static string? OfferedRoot(
        string? repoRootOverride = null,
        string? baseDirectory = null,
        bool probeRepoRoot = true)
    {
        if ((repoRootOverride ?? (probeRepoRoot ? Publish.FindRepoRoot() : null)) is { } root) return root;
        var dir = baseDirectory ?? AppContext.BaseDirectory;
        return Directory.Exists(Path.Combine(dir, "Templates")) ? dir : null;
    }

    /// <summary>The <see cref="Launch.Templates"/> and <see cref="Launch.Examples"/> that are there under <paramref name="root"/>.</summary>
    public static IReadOnlyList<OfferedProject> OfferedUnder(string? root)
    {
        if (root is null) return [];
        IEnumerable<OfferedProject> There(IReadOnlyList<OfferedProject> listed)
        {
            var found = ProjectTemplateCopier.ListProjectTemplates(FolderOf(root, listed[0].IsExample));
            return listed.Where(p => found.Contains(p.Slug, StringComparer.Ordinal));
        }
        return [.. There(Launch.Templates), .. There(Launch.Examples)];
    }

    /// <summary>The one offered under <paramref name="root"/> by this slug, or by the name of its folder.</summary>
    public static OfferedProject? FindOffered(string? root, string name, bool example)
    {
        var slug = root is null ? null : ProjectTemplateCopier.ResolveTemplateSlug([FolderOf(root, example)], name);
        return OfferedUnder(root).FirstOrDefault(p => p.IsExample == example && p.Slug == slug);
    }

    /// <summary>Copies <paramref name="from"/> under <paramref name="root"/> into the new Project <paramref name="target"/>.</summary>
    public static Task<CopyProjectTemplateResult> CopyOfferedAsync(string root, OfferedProject from, string target, CancellationToken cancellationToken = default) =>
        ProjectTemplateCopier.CopyProjectTemplateAsync(FolderOf(root, from.IsExample), from.Slug, target, cancellationToken);

    private static string FolderOf(string root, bool example) => Path.Combine(root, example ? "Examples" : "Templates");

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
            CodeDir: codeDir,
            AnimGraph: new ProjectFileLayoutStore(new ProjectEditorFile(root, "anim-graph.toml")));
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
        EnginePlugins? engine = null,
        CancellationToken cancellationToken = default) =>
        ProjectIds.AssignProjectIdsAsync(
            projectDir,
            fix: fix,
            engine: engine ?? CliEnginePlugins.Default,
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

    public async Task<EditorOpenedProject> OpenAsync(string dir, IReadOnlyList<string>? turnOn = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dir);
        var root = Path.GetFullPath(Expand(dir));
        await _host.OpenProjectAsync(root, turnOn).ConfigureAwait(false);
        return ProjectFiles(root, _host.Project?.Manifest.CodeDir);
    }

    public async Task<string?> CreateAsync(NewProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var target = Path.Combine(Expand(project.Location), project.Name);
        if (_offeredRoot is not null && Offered.Contains(project.From))
            return (await CopyOfferedAsync(_offeredRoot, project.From, target).ConfigureAwait(false)).Directory;
        throw new IcicleError(
            IcicleErrorCodes.InvalidInput,
            $"Unknown {project.From.Kind} \"{project.From.Slug}\".",
            data: new JsonObject { ["candidates"] = JsonUtil.StringArray(Offered.Where(p => p.IsExample == project.From.IsExample).Select(static p => p.Slug)) });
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

    public async Task<EditorPublishResult> PublishAsync(PublishProjectRequest request, IProgress<PublishProgress>? progress = null)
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
        // Importing keeps the thread it runs on busy, and the window of the editor shows how far it is.
        var res = await Task.Run(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = root,
            Target = cliTarget,
            OutDir = Path.GetFullPath(Expand(request.OutDir)),
            Name = request.Name,
            Bake = request.Bake ?? true,
            Profile = profile,
            BuildTimestamp = request.Timestamp,
            WasmThreads = request.WasmThreads ?? false,
            IncludeFonts = request.IncludeFonts ?? false,
            DevConsole = request.DevConsole ?? false,
            Splash = request.Splash ?? true,
            Progress = progress,
            RepoRoot = _cliOptions?.RepoRoot,
            NativeBuildDir = _cliOptions?.NativeBuildDir,
            Engine = _cliOptions?.Engine ?? CliEnginePlugins.Default,
            RunProcess = _cliOptions?.ProcessRunner,
        })).ConfigureAwait(false);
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
            Engine = _cliOptions?.Engine ?? CliEnginePlugins.Default,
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

        public Task WriteSettingsAsync(JsonObject doc, EditorPreferenceFile file) =>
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
