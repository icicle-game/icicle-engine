using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Protocol;
using Icicle.Editor.Settings;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor;

/// <summary>A project as opened by the Editor, together with its per-project Editor file stores.</summary>
public sealed record OpenedProject(
    string Path,
    ILayoutStore? Layout = null,
    ILayoutStore? Hierarchy = null,
    ILayoutStore? VfxGraph = null,
    ILayoutStore? Assets = null,
    IRecoveryStore? Recovery = null,
    string? CodeDir = null,
    ILayoutStore? AnimGraph = null);

/// <summary>Parameters for creating a new project as a copy of <see cref="From"/> at <c>&lt;Location&gt;/&lt;Name&gt;</c>.</summary>
public sealed record NewProject(OfferedProject From, string Name, string Location);

/// <summary>
/// A Project that a new one can be copied from: a Project Template to build on, or an Example of what can be built.
/// Its name and hint are the <c>start</c> messages <c>&lt;kind&gt;&lt;Slug&gt;</c> and <c>&lt;kind&gt;Hint&lt;Slug&gt;</c>,
/// with the slug in PascalCase (the Example <c>night-watch</c> reads <c>exampleNightWatch</c>).
/// </summary>
public sealed record OfferedProject(string Slug, IconName Icon, bool IsExample = false)
{
    /// <summary><c>template</c> or <c>example</c>, which is also what it is asked for by.</summary>
    public string Kind => IsExample ? "example" : "template";

    /// <summary>The localized name; throws <see cref="KeyNotFoundException"/> when the message is missing.</summary>
    public string Name(MessageCatalog messages) => messages.Get("start", Kind + PascalSlug);

    /// <summary>The localized one-line hint; throws <see cref="KeyNotFoundException"/> when the message is missing.</summary>
    public string Hint(MessageCatalog messages) => messages.Get("start", Kind + "Hint" + PascalSlug);

    private string PascalSlug => string.Concat(Slug.Split('-').Select(part => part[..1].ToUpperInvariant() + part[1..]));
}

/// <summary>What a publish does, one after the other.</summary>
public enum PublishStep
{
    /// <summary>Opens the Project and finds the code and the Plugins that go into the release.</summary>
    Check,
    /// <summary>Imports the Assets.</summary>
    Content,
    /// <summary>Compiles the projects of the engine and of the Game.</summary>
    Code,
    /// <summary>Turns what was compiled into the code of the machine, or of the browser.</summary>
    Native,
    /// <summary>Puts the release together and in its place.</summary>
    Bundle,
}

/// <summary>How far a publish is.</summary>
/// <param name="Share">How much of the whole publish is done, from 0 to 1. It never goes back.</param>
/// <param name="Done">How many parts of this step are done.</param>
/// <param name="Total">How many parts this step has; 0 for a step whose parts are not known.</param>
public readonly record struct PublishProgress(PublishStep Step, double Share, int Done = 0, int Total = 0);

/// <summary>Directory listing returned by <see cref="IProjectSession.BrowseAsync"/> for folder picking without a native dialog.</summary>
public sealed record BrowseResult(string? Parent, IReadOnlyList<string> Folders);

/// <summary>Host-provided project lifecycle adapter replacing, creating, publishing, and closing the hosted <c>main</c> App.</summary>
public interface IProjectSession
{
    /// <summary>What a new Project can be copied from, in display order.</summary>
    IReadOnlyList<OfferedProject> Offered { get; }
    string Home { get; }
    bool SupportsPublish => false;
    bool SupportsPatch => false;
    bool SupportsRevealPath => false;

    /// <param name="turnOn">Optional Plugins that the Project does not turn on yet, whose tables its <c>project.icicle</c> gets when it opens with them.</param>
    Task<OpenedProject> OpenAsync(string dir, IReadOnlyList<string>? turnOn = null);
    Task<string?> CreateAsync(NewProject project);
    Task CloseAsync();
    Task<IReadOnlyList<bool>> ExistsAsync(IReadOnlyList<string> paths);
    Task<BrowseResult> BrowseAsync(string dir);
    /// <param name="progress">Told from any thread how far the publish is.</param>
    Task<PublishProjectResult> PublishAsync(PublishProjectRequest request, IProgress<PublishProgress>? progress = null) =>
        throw new NotSupportedException("Publishing is not supported by this host.");
    Task<PatchProjectResult> PatchAsync(PatchProjectRequest request) =>
        throw new NotSupportedException("Patching is not supported by this host.");
    Task RevealPathAsync(string path) =>
        throw new NotSupportedException("Revealing paths is not supported by this host.");
}

/// <summary>Callbacks supplied by the Editor shell to <see cref="ProjectController"/>.</summary>
public interface IProjectsHost
{
    IProjectSession Session { get; }
    IUserPreferenceStore? Preferences { get; }
    string? Current();
    string? CodeDir() => null;
    Task MoveToAsync(Func<Task<OpenedProject?>> swap);
    Task<bool> GoOnAsync(CommandContext ctx);
    string? Keys(string commandId);
    void Run(string commandId, JsonObject? args = null);
    void Rebuild();
    void Toast(EditorToast toast);
    void Dismiss(string key);
    Task<string?>? NativeFolder() => null;
    Func<DateTimeOffset>? Clock => null;
}

/// <summary>
/// Manages recent projects persisted in <c>recent.toml</c> (capped at 12), the no-project Start Screen state,
/// and the <c>project.*</c> Editor commands that open, make, publish and close a Project.
/// </summary>
public sealed class ProjectController
{
    public const int MaxRecent = 12;
    private const string OpenTurnedOnCommand = "project.open-turned-on";
    public const string DefaultProjectName = "my-game";
    private const string NotOpenedToastKey = "project.not-opened";
    internal const string NotAName = "must be a folder name, without slashes or other reserved characters";

    private sealed record RecentProject(string Path, string Opened);
    private sealed record FolderChoice(string? Use, string? Go);

    private readonly IProjectsHost _host;
    private readonly PublishWindow _publish;
    private readonly List<RecentProject> _recent = [];
    private readonly Dictionary<string, bool> _found = new(StringComparer.Ordinal);

    // What is picked in either list, and which of them is shown.
    private OfferedProject? _template;
    private OfferedProject? _example;
    private bool _examples;
    private string _folder = DefaultProjectName;
    private string? _location;
    private (Func<MessageCatalog, string> Text, StartProblemLocation At, string? Reason)? _problem;
    // The Project that did not open for want of these Optional Plugins alone.
    private (string Path, IReadOnlyList<string> TurnOn, StartProblemLocation At)? _repair;
    private string? _hovered;
    private bool _publishing;
    private string? _lastPublishedDir;
    private readonly EditorFile _recentFile;

    public ProjectController(IProjectsHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _publish = new PublishWindow(new PublishWindowOptions(
            PickFolder: (ctx, from) => PickFolderAsync(ctx, from, static (m, dir) => m.Format(I18nKeys.CommandsPublishIn, ("path", dir))),
            Shown: Tilde,
            Now: Now,
            Rebuild: host.Rebuild));
        _template = host.Session.Offered.FirstOrDefault(static p => !p.IsExample);
        _example = host.Session.Offered.FirstOrDefault(static p => p.IsExample);
        _recentFile = new EditorFile(new EditorFileOptions(
            "recent.toml",
            () => EditorFileStore.Of(host.Preferences, PreferenceFile.Recent),
            ReadRecent,
            () => new JsonObject
            {
                ["projects"] = new JsonArray([.. _recent.Select(static p => new JsonObject { ["path"] = p.Path, ["opened"] = p.Opened })]),
            },
            host.Toast,
            static m => m.Get(I18nKeys.SettingsRecentUnreadable)));
    }

    private OfferedProject? Picked => _examples ? _example : _template;

    public bool IsPublishing => _publishing;
    /// <summary>The window that asks how to publish, and shows how far it is.</summary>
    internal PublishWindow Publish => _publish;
    public string? LastPublishedDir => _lastPublishedDir;

    /// <summary>Reads <c>recent.toml</c>, puts any currently open Project first, and probes path existence.</summary>
    public async Task LoadAsync()
    {
        _recent.Clear();
        await _recentFile.LoadAsync();
        if (_host.Current() is { } current)
            Remember(current);

        await LookAsync();
    }

    /// <inheritdoc cref="EditorFile.FlushAsync"/>
    public Task FlushAsync() => _recentFile.FlushAsync();

    // A Project opened while the file was read stays in front.
    private void ReadRecent(JsonObject doc)
    {
        if (doc["projects"] is not JsonArray projects) return;
        foreach (var item in projects)
        {
            if (_recent.Count >= MaxRecent) break;
            if (item is JsonObject obj &&
                JsonNodeHelpers.TryGetString(obj["path"], out var path) &&
                JsonNodeHelpers.TryGetString(obj["opened"], out var opened) &&
                !_recent.Exists(p => string.Equals(p.Path, path, StringComparison.Ordinal)))
            {
                _recent.Add(new RecentProject(path, opened));
            }
        }
    }

    /// <summary>Records an initial open failure for <paramref name="path"/> shown on the Start Screen.</summary>
    public void Failed(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        (_problem, _repair) = ((m => m.Format(I18nKeys.StartNotAProject, ("path", path)), StartProblemLocation.List, null), null);
    }

    /// <summary>Returns the current recent-project entries for <c>editor.state</c>.</summary>
    public ImmutableArray<EditorRecentProjectState> State() =>
        [.. _recent.Select(p => new EditorRecentProjectState(
            Path: p.Path,
            Name: Paths.BaseName(p.Path),
            Opened: p.Opened,
            Exists: _found.GetValueOrDefault(p.Path, true)))];

    /// <summary>Returns menu entries for existing recent projects other than the currently open one.</summary>
    public IReadOnlyList<MenuEntry> Menu() =>
        Shown().Select(p => (MenuEntry)new MenuCommand(
            Command: "project.open-recent",
            Key: p.Path,
            Args: new JsonObject { ["path"] = p.Path },
            Label: _ => Paths.BaseName(p.Path))).ToArray();

    /// <summary>Builds the Start Screen view.</summary>
    public UiNode Build(BuildContext ctx, Func<UiText, double>? measure = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var nowMs = Now().ToUnixTimeMilliseconds();
        var shown = _host.Session.Offered.Where(p => p.IsExample == _examples).ToArray();

        var recentItems = _recent.Select(p =>
        {
            var openedMs = DateTimeOffset.TryParse(p.Opened, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                ? dto.ToUnixTimeMilliseconds()
                : nowMs;
            return new StartRecentItem(
                Path: p.Path,
                Shown: Tilde(p.Path),
                Name: Paths.BaseName(p.Path),
                When: ctx.Formatters.Ago(openedMs, nowMs),
                Exists: _found.GetValueOrDefault(p.Path, true));
        }).ToArray();

        return StartScreenView.Build(ctx, new StartScreenViewModel(
            Projects: [.. shown.Select(p => new StartProjectItem(
                Id: p.Slug,
                Name: p.Name(ctx.Messages),
                Hint: p.Hint(ctx.Messages),
                Icon: p.Icon))],
            Picked: Picked?.Slug,
            Examples: _examples,
            Name: _folder,
            Location: Tilde(EffectiveLocation()),
            Problem: _problem is { } prob
                ? new StartProblem(prob.Text(ctx.Messages), prob.At, prob.Reason, _repair is null ? null : new StartRepair(RepairTitle(ctx.Messages), () => _host.Run(OpenTurnedOnCommand)))
                : null,
            Recent: recentItems,
            Hovered: _hovered,
            OpenKeys: _host.Keys("project.open"),
            Pick: id =>
            {
                var picked = Array.Find(shown, p => p.Slug == id);
                if (_examples) _example = picked;
                else _template = picked;
                _host.Rebuild();
            },
            ShowExamples: examples =>
            {
                _examples = examples;
                _host.Rebuild();
            },
            SetName: text => _folder = text,
            SetLocation: text => _location = text,
            Hover: at =>
            {
                if (string.Equals(_hovered, at, StringComparison.Ordinal)) return;
                _hovered = at;
                _host.Rebuild();
            },
            Browse: () => _host.Run("project.browse-location"),
            Create: () =>
            {
                if (Picked is { } from) _host.Run("project.new", NewArgs(from, _folder, EffectiveLocation()));
            },
            Open: () => _host.Run("project.open"),
            OpenRecent: at => _host.Run("project.open-recent", new JsonObject { ["path"] = at }),
            Remove: at => _host.Run("project.remove-recent", new JsonObject { ["path"] = at }),
            Measure: measure));
    }

    private static JsonObject NewArgs(OfferedProject from, string name, string location) =>
        new() { [from.Kind] = from.Slug, ["name"] = name, ["location"] = location };

    private JsonObject SlugSchema(bool examples) =>
        new() { ["enum"] = JsonUtil.StringArray(_host.Session.Offered.Where(p => p.IsExample == examples).Select(static p => p.Slug)) };

    private string RepairTitle(MessageCatalog msg) => msg.Format(
        I18nKeys.CommandsProjectOpenTurnedOn,
        ("names", _repair is { } repair ? ProjectSettingsModal.NamesOf(msg, repair.TurnOn) : msg.Get(I18nKeys.ProjectSettingsPagePlugins)));

    /// <summary>Registers its <c>project.*</c> commands into <paramref name="registry"/>.</summary>
    public void Register(EditorCommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        Func<MessageCatalog, string>? NeedsProject(CommandContext _) =>
            _host.Current() is null ? static m => m.Get(I18nKeys.CommandsRequiresProject) : null;

        var pathSchema = new JsonObject
        {
            ["type"] = "object",
            ["required"] = JsonUtil.StringArray(["path"]),
            ["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } },
            ["additionalProperties"] = false,
        };

        registry.Register(new EditorCommand(
            Id: "project.open",
            Title: static m => m.Get(I18nKeys.CommandsProjectOpen),
            Run: async (_, args) =>
            {
                var at = ((JsonObject)args!)["path"]!.GetValue<string>();
                await OpenInternalAsync(at, StartProblemLocation.List);
                return null;
            })
        {
            Icon = IconName.FolderOpen,
            ParamsSchema = (JsonObject)pathSchema.DeepClone(),
            Ask = async ctx =>
            {
                var at = await PickFolderAsync(ctx, EffectiveLocation(), static (m, p) => m.Format(I18nKeys.CommandsOpenFolder, ("path", p)));
                return at is not null && await _host.GoOnAsync(ctx)
                    ? (true, new JsonObject { ["path"] = at })
                    : (false, null);
            },
        });

        registry.Register(new EditorCommand(
            Id: "project.open-recent",
            Title: static m => m.Get(I18nKeys.CommandsProjectOpenRecent),
            Run: async (_, args) =>
            {
                var at = ((JsonObject)args!)["path"]!.GetValue<string>();
                await OpenInternalAsync(at, StartProblemLocation.List);
                return null;
            })
        {
            ParamsSchema = (JsonObject)pathSchema.DeepClone(),
            Ask = async ctx =>
            {
                var items = Shown().Select(p => new QuickPickItem<string>(
                    Id: p.Path,
                    Value: p.Path,
                    Label: _ => Paths.BaseName(p.Path),
                    Icon: IconName.Folder,
                    Tooltip: _ => p.Path)).ToArray();
                var (picked, at) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsSearchRecentProjects),
                    Items: items));
                return picked && at is not null && await _host.GoOnAsync(ctx)
                    ? (true, new JsonObject { ["path"] = at })
                    : (false, null);
            },
        });

        registry.Register(new EditorCommand(
            Id: OpenTurnedOnCommand,
            Title: RepairTitle,
            Run: async (_, _) =>
            {
                var (path, turnOn, at) = _repair!.Value;
                await OpenInternalAsync(path, at, turnOn);
                return null;
            })
        {
            Palette = false,
            Enabled = _ => _repair is null ? static m => m.Get(I18nKeys.CommandsRequiresNotOpened) : null,
            Ask = async ctx => await _host.GoOnAsync(ctx) ? (true, new JsonObject()) : (false, null),
        });

        registry.Register(new EditorCommand(
            Id: "project.new",
            Title: static m => m.Get(I18nKeys.CommandsProjectNew),
            Run: async (_, args) =>
            {
                var obj = (JsonObject)args!;
                var from = _host.Session.Offered.First(p => JsonNodeHelpers.TryGetString(obj[p.Kind], out var slug) && slug == p.Slug);
                var name = obj["name"]!.GetValue<string>();
                var loc = JsonNodeHelpers.TryGetString(obj["location"], out var ls) ? ls : EffectiveLocation();
                return await CreateInternalAsync(new NewProject(from, name, loc));
            })
        {
            ParamsSchema = new JsonObject
            {
                ["type"] = "object",
                ["required"] = JsonUtil.StringArray(["name"]),
                ["properties"] = new JsonObject
                {
                    ["template"] = SlugSchema(examples: false),
                    ["example"] = SlugSchema(examples: true),
                    ["name"] = new JsonObject { ["type"] = "string" },
                    ["location"] = new JsonObject { ["type"] = "string" },
                },
                ["additionalProperties"] = false,
            },
            CustomArgsValidator = args =>
            {
                if (args is not JsonObject obj) return null;
                if (obj.ContainsKey("template") == obj.ContainsKey("example"))
                    return new SchemaMismatch("$", "must have either \"template\" or \"example\"");
                return JsonNodeHelpers.TryGetString(obj["name"], out var name) && !ContentPackPatch.IsSafeBundleName(name)
                    ? new SchemaMismatch("$.name", NotAName)
                    : null;
            },
            Ask = async ctx =>
            {
                var (picked, from) = await ctx.QuickPickAsync(new QuickPickSpec<OfferedProject>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsPickTemplate),
                    ActiveId: Picked?.Slug,
                    Items: _host.Session.Offered.Select(p => new QuickPickItem<OfferedProject>(
                        Id: p.Slug,
                        Value: p,
                        Label: p.Name,
                        Icon: p.Icon,
                        Group: m => m.Get(p.IsExample ? I18nKeys.StartExamples : I18nKeys.StartTemplates))).ToArray()));
                if (!picked || from is null) return (false, null);

                var name = await ctx.InputBoxAsync(new InputBoxSpec(
                    Placeholder: static m => m.Get(I18nKeys.CommandsProjectName),
                    Value: _folder,
                    Validate: text => ContentPackPatch.IsSafeBundleName(text)
                        ? null
                        : static m => m.Get(I18nKeys.CommandsProjectNameInvalid)));
                if (name is null) return (false, null);

                var at = await PickFolderAsync(ctx, EffectiveLocation(), static (m, p) => m.Format(I18nKeys.CommandsCreateIn, ("path", p)));
                if (at is null || !await _host.GoOnAsync(ctx)) return (false, null);

                return (true, NewArgs(from, name, at));
            },
        });

        registry.Register(new EditorCommand(
            Id: "project.browse-location",
            Title: static m => m.Get(I18nKeys.CommandsProjectBrowseLocation),
            Run: async (ctx, _) =>
            {
                if (!ctx.Interactive) return null;
                var at = await PickFolderAsync(ctx, EffectiveLocation(), static (m, p) => m.Format(I18nKeys.CommandsCreateIn, ("path", p)));
                if (at is not null) _location = at;
                _host.Rebuild();
                return null;
            })
        {
            Palette = false,
        });

        registry.Register(new EditorCommand(
            Id: "project.publish",
            Title: static m => m.Get(I18nKeys.CommandsProjectPublish),
            Run: async (ctx, args) =>
            {
                var openPath = _host.Current();
                if (openPath is null || !_host.Session.SupportsPublish)
                {
                    _publish.End();
                    return null;
                }
                var request = PublishProjectRequest.Settings.Of(args as JsonObject);
                var name = request.Name ?? NameOf(openPath);

                _publishing = true;
                _publish.Begin(name);
                try
                {
                    var publishing = _host.Session.PublishAsync(
                        request with { Name = name },
                        new Progress<PublishProgress>(_publish.Report));
                    // The time it has taken goes on also while nothing is told.
                    while (await Task.WhenAny(publishing, Task.Delay(1000)) != publishing) _host.Rebuild();
                    var result = await publishing;
                    _lastPublishedDir = result.OutputDir;
                    ctx.Status(m => m.Format(I18nKeys.CommandsPublished, ("name", name)));
                    ctx.Toast(new EditorToast(
                        ToastKind.Info,
                        m => m.Format(I18nKeys.CommandsPublishedProject, ("name", name)),
                        Detail: result.OutputDir,
                        Actions: _host.Session.SupportsRevealPath ? ["project.reveal-published"] : null));
                    return result.ToJson();
                }
                catch (Exception ex)
                {
                    throw new CommandException(
                        ex.Message,
                        new EditorToast(
                            ToastKind.Error,
                            m => m.Format(I18nKeys.CommandsPublishFailed, ("name", name)),
                            Detail: ex.Message),
                        ex);
                }
                finally
                {
                    _publishing = false;
                    _publish.End();
                }
            })
        {
            Icon = IconName.OpenExternal,
            Enabled = ctx =>
            {
                var missing = NeedsProject(ctx);
                if (missing is not null) return missing;
                if (!_host.Session.SupportsPublish) return static m => m.Get(I18nKeys.CommandsRequiresPublish);
                if (_publishing) return static m => m.Get(I18nKeys.CommandsPublishInProgress);
                return null;
            },
            ParamsSchema = PublishSchema(),
            CustomArgsValidator = static args => Mismatch(PublishProjectRequest.Settings.Of(args as JsonObject).Conflict()),
            Ask = async ctx =>
            {
                var openPath = _host.Current();
                if (openPath is null || !await _host.GoOnAsync(ctx)) return (false, null);

                return await _publish.AskAsync(ctx, openPath, NameOf(openPath)) is { } args ? (true, args) : (false, null);
            },
        });

        registry.Register(new EditorCommand(
            Id: "project.show-publish",
            Title: static m => m.Get(I18nKeys.CommandsProjectShowPublish),
            Run: (_, _) =>
            {
                _publish.Watch();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Enabled = _ => _publish.Progress is null ? static m => m.Get(I18nKeys.CommandsRequiresPublishing) : null,
        });

        registry.Register(new EditorCommand(
            Id: "project.patch",
            Title: static m => m.Get(I18nKeys.CommandsProjectPatch),
            Run: async (ctx, args) =>
            {
                var openPath = _host.Current();
                if (openPath is null || !_host.Session.SupportsPatch) return null;
                var request = PatchProjectRequest.Settings.Of(args as JsonObject);
                var label = request.Name ?? NameOf(openPath);

                _publishing = true;
                ctx.Status(m => m.Format(I18nKeys.CommandsPatching, ("name", label)));
                _host.Rebuild();
                try
                {
                    var result = await _host.Session.PatchAsync(request);
                    var parent = ParentOf(result.PackPath);
                    _lastPublishedDir = parent.Length > 0 ? parent : result.PackPath;
                    ctx.Status(m => m.Format(I18nKeys.CommandsPatched, ("name", label)));
                    ctx.Toast(new EditorToast(
                        ToastKind.Info,
                        m => m.Format(I18nKeys.CommandsPatchedProject, ("name", label)),
                        Detail: result.PackPath,
                        Actions: _host.Session.SupportsRevealPath ? ["project.reveal-published"] : null));
                    return result.ToJson();
                }
                catch (Exception ex)
                {
                    throw new CommandException(
                        ex.Message,
                        new EditorToast(
                            ToastKind.Error,
                            m => m.Format(I18nKeys.CommandsPatchFailed, ("name", label)),
                            Detail: ex.Message),
                        ex);
                }
                finally
                {
                    _publishing = false;
                    _host.Rebuild();
                }
            })
        {
            Icon = IconName.OpenExternal,
            Enabled = ctx =>
            {
                var missing = NeedsProject(ctx);
                if (missing is not null) return missing;
                if (!_host.Session.SupportsPatch) return static m => m.Get(I18nKeys.CommandsRequiresPatch);
                if (_publishing) return static m => m.Get(I18nKeys.CommandsPublishInProgress);
                return null;
            },
            ParamsSchema = PatchProjectRequest.Settings.Schema,
            CustomArgsValidator = args => Mismatch(PatchProjectRequest.Settings.Of(args as JsonObject).Conflict(_host.CodeDir())),
            Ask = async ctx =>
            {
                var openPath = _host.Current();
                if (openPath is null || !await _host.GoOnAsync(ctx)) return (false, null);

                var (pickedMode, mode) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsPickPatchMode),
                    Items:
                    [
                        new QuickPickItem<string>(
                            Id: "diff",
                            Value: "diff",
                            Label: static m => m.Get(I18nKeys.CommandsPatchModeDiff),
                            Keys: static m => m.Get(I18nKeys.CommandsPatchModeDiffHint),
                            Icon: IconName.Folder),
                        new QuickPickItem<string>(
                            Id: "assets",
                            Value: "assets",
                            Label: static m => m.Get(I18nKeys.CommandsPatchModeAssets),
                            Keys: static m => m.Get(I18nKeys.CommandsPatchModeAssetsHint),
                            Icon: IconName.Folder),
                        new QuickPickItem<string>(
                            Id: "selective",
                            Value: "selective",
                            Label: static m => m.Get(I18nKeys.CommandsPatchModeSelective),
                            Keys: static m => m.Get(I18nKeys.CommandsPatchModeSelectiveHint),
                            Icon: IconName.File),
                    ]));
                if (!pickedMode || mode is null) return (false, null);

                var startDir = ParentOf(openPath);
                var browseRoot = startDir.Length > 0 ? startDir : openPath;
                var argsObj = new JsonObject();

                if (mode is "diff" or "assets")
                {
                    var baseDir = await PickFolderAsync(ctx, browseRoot, static (m, dir) => m.Format(I18nKeys.CommandsPatchBaseIn, ("path", dir)));
                    if (baseDir is null) return (false, null);
                    argsObj["basePath"] = baseDir;
                    if (mode == "assets") argsObj["assetsOnly"] = true;
                }
                else
                {
                    var rawAssets = await ctx.InputBoxAsync(new InputBoxSpec(
                        Placeholder: static m => m.Get(I18nKeys.CommandsPatchAssetsInput),
                        Validate: text => SplitCsv(text).Any(s => !ContentPackPatch.TryParseAssetSelector(s, _host.CodeDir(), out _, out _))
                            ? static m => m.Get(I18nKeys.CommandsPatchCodeMustBeDll)
                            : null));
                    if (rawAssets is null) return (false, null);

                    var rawAssemblies = await ctx.InputBoxAsync(new InputBoxSpec(
                        Placeholder: static m => m.Get(I18nKeys.CommandsPatchAssembliesInput),
                        Validate: text => SplitCsv(text).Any(static s => !ContentPackPatch.TryParseAssemblySelector(s, out _, out _))
                            ? static m => m.Get(I18nKeys.CommandsPatchCodeMustBeDll)
                            : null));
                    if (rawAssemblies is null) return (false, null);

                    var assets = SplitCsv(rawAssets);
                    var assemblies = SplitCsv(rawAssemblies);
                    if (assets.Length == 0 && assemblies.Length == 0) return (false, null);
                    if (assets.Length > 0) argsObj["assets"] = JsonUtil.StringArray(assets);
                    if (assemblies.Length > 0) argsObj["assemblies"] = JsonUtil.StringArray(assemblies);
                }

                var outDir = await PickFolderAsync(ctx, browseRoot, static (m, dir) => m.Format(I18nKeys.CommandsPatchOutIn, ("path", dir)));
                if (outDir is null) return (false, null);
                argsObj["outPath"] = outDir;
                return (true, argsObj);
            },
        });

        registry.Register(new EditorCommand(
            Id: "project.reveal-published",
            Title: static m => m.Get(I18nKeys.CommandsProjectRevealPublished),
            Run: async (_, _) =>
            {
                if (_lastPublishedDir is not null && _host.Session.SupportsRevealPath)
                    await _host.Session.RevealPathAsync(_lastPublishedDir);
                return null;
            })
        {
            Icon = IconName.Reveal,
            Palette = false,
            Enabled = _ => _lastPublishedDir is null || !_host.Session.SupportsRevealPath
                ? static m => m.Get(I18nKeys.CommandsRequiresFileManager)
                : null,
        });

        registry.Register(new EditorCommand(
            Id: "project.close",
            Title: static m => m.Get(I18nKeys.CommandsProjectClose),
            Run: async (_, _) =>
            {
                await _host.MoveToAsync(async () =>
                {
                    await _host.Session.CloseAsync();
                    return null;
                });
                return null;
            })
        {
            Enabled = NeedsProject,
            Ask = async ctx => await _host.GoOnAsync(ctx) ? (true, new JsonObject()) : (false, null),
        });

        registry.Register(new EditorCommand(
            Id: "project.remove-recent",
            Title: static m => m.Get(I18nKeys.CommandsProjectRemoveRecent),
            Run: (_, args) =>
            {
                var at = ((JsonObject)args!)["path"]!.GetValue<string>();
                _recent.RemoveAll(p => string.Equals(p.Path, at, StringComparison.Ordinal));
                if (string.Equals(_hovered, at, StringComparison.Ordinal)) _hovered = null;
                _recentFile.Save();
                _host.Rebuild();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = (JsonObject)pathSchema.DeepClone(),
        });
    }

    private DateTimeOffset Now() => _host.Clock?.Invoke() ?? DateTimeOffset.UtcNow;

    private string EffectiveLocation() =>
        _location ?? (_recent.Count > 0 ? ParentOf(_recent[0].Path) : _host.Session.Home);

    private string Tilde(string path)
    {
        var home = _host.Session.Home;
        if (home.Length == 0 || !path.StartsWith(home, StringComparison.Ordinal)) return path;
        if (path.Length == home.Length) return "~";
        var next = path[home.Length];
        return next is '/' or '\\' ? $"~{path[home.Length..]}" : path;
    }

    private IEnumerable<RecentProject> Shown()
    {
        var current = _host.Current();
        return _recent.Where(p =>
            _found.GetValueOrDefault(p.Path, true) &&
            !string.Equals(p.Path, current, StringComparison.Ordinal));
    }

    private async Task LookAsync()
    {
        IReadOnlyList<bool> there;
        try { there = await _host.Session.ExistsAsync(_recent.Select(static p => p.Path).ToArray()); }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("projects.exists", ex);
            there = [];
        }
        for (var i = 0; i < _recent.Count; i++)
            _found[_recent[i].Path] = i < there.Count ? there[i] : true;
        _host.Rebuild();
    }

    private void Remember(string path)
    {
        _recent.RemoveAll(p => string.Equals(p.Path, path, StringComparison.Ordinal));
        _recent.Insert(0, new RecentProject(path, Now().ToString("O", CultureInfo.InvariantCulture)));
        if (_recent.Count > MaxRecent)
            _recent.RemoveRange(MaxRecent, _recent.Count - MaxRecent);
        _found[path] = true;
        _recentFile.Save();
    }

    private async Task OpenInternalAsync(string path, StartProblemLocation at, IReadOnlyList<string>? turnOn = null)
    {
        await _host.MoveToAsync(async () =>
        {
            OpenedProject opened;
            try
            {
                opened = await _host.Session.OpenAsync(path, turnOn);
            }
            catch (Exception ex)
            {
                var notAProject = ex is IcicleError { Hint: ProjectManifestCodec.NoProjectManifestHint };
                Func<MessageCatalog, string> text = notAProject
                    ? m => m.Format(I18nKeys.StartNotAProject, ("path", path))
                    : m => m.Format(I18nKeys.StartCannotOpen, ("name", Paths.BaseName(path)));
                var missing = EnginePlugins.ToTurnOn(ex);
                var reason = ReasonOf(ex, repairs: missing.Count > 0);
                _problem = (text, at, notAProject ? null : reason);
                _repair = missing.Count > 0 ? (path, [.. (turnOn ?? []).Concat(missing).Distinct()], at) : null;
                _host.Rebuild();
                throw new CommandException(
                    ex.Message,
                    new EditorToast(ToastKind.Error, text, Detail: reason, Actions: _repair is null ? null : [OpenTurnedOnCommand], Key: NotOpenedToastKey),
                    ex);
            }
            (_problem, _repair) = (null, null);
            _host.Dismiss(NotOpenedToastKey);
            Remember(opened.Path);
            return opened;
        });
    }

    // Without how to do by hand what a button does.
    private static string ReasonOf(Exception error, bool repairs)
    {
        string Told(string message, string? hint) => repairs || string.IsNullOrEmpty(hint) ? message : $"{message} {hint}";
        return error switch
        {
            AppBuildError build => string.Join('\n', build.Issues.Select(issue => Told(issue.Message, issue.Hint))),
            IcicleError known => Told(known.Message, known.Hint),
            _ => error.Message,
        };
    }

    private async Task<JsonObject> CreateInternalAsync(NewProject project)
    {
        var path = await _host.Session.CreateAsync(project);
        if (path is null)
        {
            Func<MessageCatalog, string> text = m => m.Format(I18nKeys.StartAlreadyExists, ("name", project.Name));
            (_problem, _repair) = ((text, StartProblemLocation.Form, null), null);
            _host.Rebuild();
            throw new CommandException(
                $"\"{project.Name}\" is not empty in {project.Location}.",
                new EditorToast(ToastKind.Error, text));
        }
        _location = project.Location;
        await OpenInternalAsync(path, StartProblemLocation.Form);
        return new JsonObject { ["path"] = path };
    }

    private async Task<string?> PickFolderAsync(
        CommandContext ctx,
        string dir,
        Func<MessageCatalog, string, string> use)
    {
        if (_host.NativeFolder() is { } nativeTask)
            return await nativeTask;

        while (true)
        {
            BrowseResult listing;
            try { listing = await _host.Session.BrowseAsync(dir); }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("projects.browse", ex);
                listing = new BrowseResult(null, []);
            }

            var at = dir;
            var items = new List<QuickPickItem<FolderChoice>>(listing.Folders.Count + 2)
            {
                new("use", new FolderChoice(at, null), m => use(m, at), IconName.Check),
            };
            if (listing.Parent is not null)
            {
                items.Add(new QuickPickItem<FolderChoice>(
                    "..",
                    new FolderChoice(null, listing.Parent),
                    static m => m.Get(I18nKeys.CommandsParentFolder),
                    IconName.Up));
            }
            foreach (var folder in listing.Folders)
            {
                var f = folder;
                items.Add(new QuickPickItem<FolderChoice>(
                    f,
                    new FolderChoice(null, f),
                    _ => Paths.BaseName(f),
                    IconName.Folder));
            }

            var (picked, choice) = await ctx.QuickPickAsync(new QuickPickSpec<FolderChoice>(
                Placeholder: static m => m.Get(I18nKeys.CommandsSearchFolders),
                Items: items));
            if (!picked || choice is null) return null;
            if (choice.Use is not null) return choice.Use;
            dir = choice.Go ?? dir;
        }
    }

    private static string[] SplitCsv(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string NameOf(string projectPath) => Paths.BaseName(projectPath) is { Length: > 0 } name ? name : DefaultProjectName;

    private static SchemaMismatch? Mismatch((string Setting, string Why)? conflict) =>
        conflict is { } found ? new SchemaMismatch($"$.{found.Setting}", found.Why) : null;

    private static JsonObject PublishSchema()
    {
        var schema = PublishProjectRequest.Settings.Schema;
        // A phone gets a native project, which its own tools go on with.
        schema["properties"]!["target"] = JsonSchemaValidator.EnumSchema("desktop", "web");
        return schema;
    }

    private static string ParentOf(string path)
    {
        var idx = path.LastIndexOfAny(['/', '\\']);
        return idx <= 0 ? string.Empty : path[..idx];
    }
}
