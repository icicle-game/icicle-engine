using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Protocol;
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
    IRecoveryStore? Recovery = null);

/// <summary>Parameters for creating a new project from <see cref="Template"/> at <c>&lt;Location&gt;/&lt;Name&gt;</c>.</summary>
public sealed record NewProject(string Template, string Name, string Location);

/// <summary>Standalone publish target platform.</summary>
public enum PublishTarget
{
    Desktop,
    Web,
}

public static class PublishTargetExtensions
{
    public static string ToProtocolName(this PublishTarget target) => target switch
    {
        PublishTarget.Desktop => "desktop",
        PublishTarget.Web => "web",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, null),
    };

    public static bool TryParse(string? value, out PublishTarget target)
    {
        switch (value)
        {
            case "desktop":
                target = PublishTarget.Desktop;
                return true;
            case "web":
                target = PublishTarget.Web;
                return true;
            default:
                target = default;
                return false;
        }
    }
}

/// <summary>Input for <see cref="IProjectSession.PublishAsync"/>.</summary>
public sealed record PublishProjectRequest(
    PublishTarget Target,
    string OutDir,
    string? Name = null,
    bool? Bake = null,
    string? Profile = null,
    bool? Threads = null,
    bool? IncludeFonts = null);

/// <summary>Output written by <see cref="IProjectSession.PublishAsync"/>.</summary>
public sealed record PublishProjectResult(
    PublishTarget Target,
    string OutputDir,
    string Entry,
    int BakedAssets);

/// <summary>Directory listing returned by <see cref="IProjectSession.BrowseAsync"/> for folder picking without a native dialog.</summary>
public sealed record BrowseResult(string? Parent, IReadOnlyList<string> Folders);

/// <summary>Host-provided project lifecycle adapter replacing, creating, publishing, and closing the hosted <c>main</c> App.</summary>
public interface IProjectSession
{
    IReadOnlyList<string> Templates { get; }
    string Home { get; }
    bool SupportsPublish => false;
    bool SupportsRevealPath => false;

    Task<OpenedProject> OpenAsync(string dir);
    Task<string?> CreateAsync(NewProject project);
    Task CloseAsync();
    Task<IReadOnlyList<bool>> ExistsAsync(IReadOnlyList<string> paths);
    Task<BrowseResult> BrowseAsync(string dir);
    Task<PublishProjectResult> PublishAsync(PublishProjectRequest request) =>
        throw new NotSupportedException("Publishing is not supported by this host.");
    Task RevealPathAsync(string path) =>
        throw new NotSupportedException("Revealing paths is not supported by this host.");
}

/// <summary>Callbacks supplied by the Editor shell to <see cref="ProjectController"/>.</summary>
public interface IProjectsHost
{
    IProjectSession Session { get; }
    IUserPreferenceStore? Preferences { get; }
    string? Current();
    Task MoveToAsync(Func<Task<OpenedProject?>> swap);
    Task<bool> GoOnAsync(CommandContext ctx);
    string? Keys(string commandId);
    void Run(string commandId, JsonObject? args = null);
    void Rebuild();
    Task<string?>? NativeFolder() => null;
    Func<DateTimeOffset>? Clock => null;
}

/// <summary>
/// Manages recent projects persisted in <c>recent.toml</c> (capped at 12), the no-project Start Screen state,
/// and all eight <c>project.*</c> Editor commands.
/// </summary>
public sealed partial class ProjectController
{
    public const int MaxRecent = 12;
    public const string DefaultProjectName = "my-game";
    private const string NotAName = "must be a folder name, without slashes or other reserved characters";

    [GeneratedRegex(@"^[^\\/:*?""<>|]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectNameRegex();

    private static bool IsValidProjectName(string name) =>
        ProjectNameRegex().IsMatch(name) && name.Trim() is not ("" or "." or "..");

    private static readonly FrozenDictionary<string, (string NameKey, string HintKey)> ShippedTemplates =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["3d"] = ("template3d", "templateHint3d"),
            ["2d"] = ("template2d", "templateHint2d"),
            ["virtual-geometry"] = ("templateVirtualGeometry", "templateHintVirtualGeometry"),
            ["realtime-gi"] = ("templateRealtimeGi", "templateHintRealtimeGi"),
            ["particles"] = ("templateParticles", "templateHintParticles"),
            ["showcase"] = ("templateShowcase", "templateHintShowcase"),
            ["crowd"] = ("templateCrowd", "templateHintCrowd"),
            ["orrery"] = ("templateOrrery", "templateHintOrrery"),
            ["swarm"] = ("templateSwarm", "templateHintSwarm"),
            ["physics-pile"] = ("templatePhysicsPile", "templateHintPhysicsPile"),
            ["stress-ecs-geometry"] = ("templateStressEcsGeometry", "templateHintStressEcsGeometry"),
            ["stress-particles"] = ("templateStressParticles", "templateHintStressParticles"),
            ["stress-physics"] = ("templateStressPhysics", "templateHintStressPhysics"),
            ["stress-sprites"] = ("templateStressSprites", "templateHintStressSprites"),
            ["stress-gi-lighting"] = ("templateStressGiLighting", "templateHintStressGiLighting"),
            ["stress-ui-animation"] = ("templateStressUiAnimation", "templateHintStressUiAnimation"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private sealed record RecentProject(string Path, string Opened);
    private sealed record FolderChoice(string? Use, string? Go);

    private readonly IProjectsHost _host;
    private readonly List<RecentProject> _recent = [];
    private readonly Dictionary<string, bool> _found = new(StringComparer.Ordinal);

    private string _template;
    private string _folder = DefaultProjectName;
    private string? _location;
    private (Func<MessageCatalog, string> Text, StartProblemLocation At)? _problem;
    private string? _hovered;
    private bool _publishing;
    private string? _lastPublishedDir;

    public ProjectController(IProjectsHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _template = host.Session.Templates.Count > 0 ? host.Session.Templates[0] : "3d";
    }

    public bool IsPublishing => _publishing;
    public string? LastPublishedDir => _lastPublishedDir;

    /// <summary>Loads <c>recent.toml</c>, records any currently open project first, and probes path existence.</summary>
    public async Task LoadAsync()
    {
        JsonObject doc;
        try
        {
            doc = _host.Preferences is not null
                ? await _host.Preferences.ReadSettingsAsync(PreferenceFile.Recent)
                : new JsonObject();
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpectedParseOrIo("projects.load_recent", ex);
            doc = new JsonObject();
        }

        _recent.Clear();
        if (doc["projects"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (_recent.Count >= MaxRecent) break;
                if (item is JsonObject obj &&
                    JsonNodeHelpers.TryGetString(obj["path"], out var path) &&
                    JsonNodeHelpers.TryGetString(obj["opened"], out var opened))
                {
                    _recent.Add(new RecentProject(path, opened));
                }
            }
        }

        if (_host.Current() is { } current)
            Remember(current);

        await LookAsync();
    }

    /// <summary>Records an initial open failure for <paramref name="path"/> shown on the Start Screen.</summary>
    public void Failed(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        _problem = (m => m.Format(I18nKeys.StartNotAProject, ("path", path)), StartProblemLocation.List);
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
        var templates = _host.Session.Templates.Select(id => new StartTemplateItem(
            Id: id,
            Name: TemplateName(ctx.Messages, id),
            Hint: ShippedTemplates.TryGetValue(id, out var info) ? ctx.Messages.Get("start", info.HintKey) : null)).ToArray();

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
            Templates: templates,
            Template: _template,
            Name: _folder,
            Location: Tilde(EffectiveLocation()),
            Problem: _problem is { } prob ? new StartProblem(prob.Text(ctx.Messages), prob.At) : null,
            Recent: recentItems,
            Hovered: _hovered,
            OpenKeys: _host.Keys("project.open"),
            Pick: id =>
            {
                _template = id;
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
            Create: () => _host.Run("project.new", new JsonObject
            {
                ["template"] = _template,
                ["name"] = _folder,
                ["location"] = EffectiveLocation(),
            }),
            Open: () => _host.Run("project.open"),
            OpenRecent: at => _host.Run("project.open-recent", new JsonObject { ["path"] = at }),
            Remove: at => _host.Run("project.remove-recent", new JsonObject { ["path"] = at }),
            Measure: measure));
    }

    /// <summary>Registers all eight <c>project.*</c> commands into <paramref name="registry"/>.</summary>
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
            Id: "project.new",
            Title: static m => m.Get(I18nKeys.CommandsProjectNew),
            Run: async (_, args) =>
            {
                var obj = (JsonObject)args!;
                var template = obj["template"]!.GetValue<string>();
                var name = obj["name"]!.GetValue<string>();
                var loc = JsonNodeHelpers.TryGetString(obj["location"], out var ls) ? ls : EffectiveLocation();
                return await CreateInternalAsync(new NewProject(template, name, loc));
            })
        {
            ParamsSchema = new JsonObject
            {
                ["type"] = "object",
                ["required"] = JsonUtil.StringArray(["template", "name"]),
                ["properties"] = new JsonObject
                {
                    ["template"] = new JsonObject { ["enum"] = JsonUtil.StringArray(_host.Session.Templates) },
                    ["name"] = new JsonObject { ["type"] = "string" },
                    ["location"] = new JsonObject { ["type"] = "string" },
                },
                ["additionalProperties"] = false,
            },
            CustomArgsValidator = args =>
            {
                if (args is JsonObject obj &&
                    JsonNodeHelpers.TryGetString(obj["name"], out var name) &&
                    !IsValidProjectName(name))
                {
                    return new SchemaMismatch("$.name", NotAName);
                }
                return null;
            },
            Ask = async ctx =>
            {
                var (pickedTpl, template) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsPickTemplate),
                    ActiveId: _template,
                    Items: _host.Session.Templates.Select(id => new QuickPickItem<string>(
                        Id: id,
                        Value: id,
                        Label: m => TemplateName(m, id))).ToArray()));
                if (!pickedTpl || template is null) return (false, null);

                var name = await ctx.InputBoxAsync(new InputBoxSpec(
                    Placeholder: static m => m.Get(I18nKeys.CommandsProjectName),
                    Value: _folder,
                    Validate: text => IsValidProjectName(text)
                        ? null
                        : static m => m.Get(I18nKeys.CommandsProjectNameInvalid)));
                if (name is null) return (false, null);

                var at = await PickFolderAsync(ctx, EffectiveLocation(), static (m, p) => m.Format(I18nKeys.CommandsCreateIn, ("path", p)));
                if (at is null || !await _host.GoOnAsync(ctx)) return (false, null);

                return (true, new JsonObject { ["template"] = template, ["name"] = name, ["location"] = at });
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
                if (openPath is null || !_host.Session.SupportsPublish) return null;
                var obj = args as JsonObject;
                var target = obj is not null && JsonNodeHelpers.TryGetString(obj["target"], out var ts) && PublishTargetExtensions.TryParse(ts, out var parsed)
                    ? parsed
                    : PublishTarget.Desktop;
                var name = obj is not null && JsonNodeHelpers.TryGetString(obj["name"], out var ns)
                    ? ns
                    : (Paths.BaseName(openPath) is { Length: > 0 } bn ? bn : DefaultProjectName);
                var outDir = obj is not null && JsonNodeHelpers.TryGetString(obj["outDir"], out var os)
                    ? os
                    : $"{openPath}/release";
                bool? bake = obj is not null && JsonNodeHelpers.TryGetBool(obj["bake"], out var bk) ? bk : null;
                string? profile = obj is not null && JsonNodeHelpers.TryGetString(obj["profile"], out var ps) ? ps : null;
                bool? threads = obj is not null && JsonNodeHelpers.TryGetBool(obj["threads"], out var th) ? th : null;
                bool? includeFonts = obj is not null && JsonNodeHelpers.TryGetBool(obj["includeFonts"], out var incF) ? incF : null;

                _publishing = true;
                ctx.Status(m => m.Format(I18nKeys.CommandsPublishing, ("name", name)));
                _host.Rebuild();
                try
                {
                    var result = await _host.Session.PublishAsync(new PublishProjectRequest(target, outDir, name, bake, profile, threads, includeFonts));
                    _lastPublishedDir = result.OutputDir;
                    ctx.Status(m => m.Format(I18nKeys.CommandsPublished, ("name", name)));
                    ctx.Toast(new EditorToast(
                        ToastKind.Info,
                        m => m.Format(I18nKeys.CommandsPublishedProject, ("name", name)),
                        Detail: result.OutputDir,
                        Actions: _host.Session.SupportsRevealPath ? ["project.reveal-published"] : null));
                    return new JsonObject
                    {
                        ["target"] = result.Target.ToProtocolName(),
                        ["outputDir"] = result.OutputDir,
                        ["entry"] = result.Entry,
                        ["bakedAssets"] = result.BakedAssets,
                    };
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
                    _host.Rebuild();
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
            ParamsSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["target"] = new JsonObject { ["enum"] = JsonUtil.StringArray(["desktop", "web"]) },
                    ["outDir"] = new JsonObject { ["type"] = "string" },
                    ["name"] = new JsonObject { ["type"] = "string" },
                    ["bake"] = new JsonObject { ["type"] = "boolean" },
                    ["profile"] = new JsonObject { ["enum"] = JsonUtil.StringArray(["aot", "split", "release"]) },
                    ["threads"] = new JsonObject { ["type"] = "boolean" },
                    ["includeFonts"] = new JsonObject { ["type"] = "boolean" },
                },
                ["additionalProperties"] = false,
            },
            CustomArgsValidator = args =>
            {
                if (args is JsonObject obj)
                {
                    if (obj["name"] is not null &&
                        JsonNodeHelpers.TryGetString(obj["name"], out var name) &&
                        !IsValidProjectName(name))
                    {
                        return new SchemaMismatch("$.name", NotAName);
                    }
                    if (JsonNodeHelpers.TryGetString(obj["target"], out var t) && t == "web" &&
                        JsonNodeHelpers.TryGetString(obj["profile"], out var p) && p == "split")
                    {
                        return new SchemaMismatch("$.profile", "Web publishing only supports full AOT mode (\"aot\").");
                    }
                }
                return null;
            },
            Ask = async ctx =>
            {
                var openPath = _host.Current();
                if (openPath is null || !await _host.GoOnAsync(ctx)) return (false, null);

                var (pickedTarget, target) = await ctx.QuickPickAsync(new QuickPickSpec<PublishTarget>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsPickPublishTarget),
                    Items:
                    [
                        new QuickPickItem<PublishTarget>(
                            Id: "desktop",
                            Value: PublishTarget.Desktop,
                            Label: static m => m.Get(I18nKeys.CommandsPublishTargetDesktop),
                            Keys: static m => m.Get(I18nKeys.CommandsPublishTargetDesktopHint),
                            Icon: IconName.Game),
                        new QuickPickItem<PublishTarget>(
                            Id: "web",
                            Value: PublishTarget.Web,
                            Label: static m => m.Get(I18nKeys.CommandsPublishTargetWeb),
                            Keys: static m => m.Get(I18nKeys.CommandsPublishTargetWebHint),
                            Icon: IconName.SpaceWorld),
                    ]));
                if (!pickedTarget) return (false, null);

                var defaultName = Paths.BaseName(openPath) is { Length: > 0 } bn ? bn : DefaultProjectName;
                var name = await ctx.InputBoxAsync(new InputBoxSpec(
                    Placeholder: static m => m.Get(I18nKeys.CommandsPublishName),
                    Value: defaultName,
                    Validate: text => IsValidProjectName(text)
                        ? null
                        : static m => m.Get(I18nKeys.CommandsProjectNameInvalid)));
                if (name is null) return (false, null);

                var startDir = ParentOf(openPath);
                var outDir = await PickFolderAsync(ctx, startDir.Length > 0 ? startDir : openPath, static (m, dir) => m.Format(I18nKeys.CommandsPublishIn, ("path", dir)));
                if (outDir is null) return (false, null);

                return (true, new JsonObject
                {
                    ["target"] = target.ToProtocolName(),
                    ["outDir"] = outDir,
                    ["name"] = name,
                });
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
                Save();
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

    private void Save()
    {
        if (_host.Preferences is null) return;
        var arr = new JsonArray();
        foreach (var p in _recent)
        {
            arr.Add((JsonNode)new JsonObject
            {
                ["path"] = p.Path,
                ["opened"] = p.Opened,
            });
        }
        var doc = new JsonObject { ["projects"] = arr };
        EditorAsync.Track(_host.Preferences.WriteSettingsAsync(doc, PreferenceFile.Recent), "projects.save_recent");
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
        Save();
    }

    private async Task OpenInternalAsync(string path, StartProblemLocation at)
    {
        await _host.MoveToAsync(async () =>
        {
            OpenedProject opened;
            try
            {
                opened = await _host.Session.OpenAsync(path);
            }
            catch (Exception ex)
            {
                Func<MessageCatalog, string> text = m => m.Format(I18nKeys.StartNotAProject, ("path", path));
                _problem = (text, at);
                _host.Rebuild();
                throw new CommandException(ex.Message, new EditorToast(ToastKind.Error, text, Detail: ex.Message), ex);
            }
            _problem = null;
            Remember(opened.Path);
            return opened;
        });
    }

    private async Task<JsonObject> CreateInternalAsync(NewProject project)
    {
        var path = await _host.Session.CreateAsync(project);
        if (path is null)
        {
            Func<MessageCatalog, string> text = m => m.Format(I18nKeys.StartAlreadyExists, ("name", project.Name));
            _problem = (text, StartProblemLocation.Form);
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

    private static string ParentOf(string path)
    {
        var idx = path.LastIndexOfAny(['/', '\\']);
        return idx <= 0 ? string.Empty : path[..idx];
    }

    private static string TemplateName(MessageCatalog m, string id) =>
        ShippedTemplates.TryGetValue(id, out var info) ? m.Get("start", info.NameKey) : id;
}
