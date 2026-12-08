using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.AnimGraph;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Console;
using Icicle.Editor.Dnd;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Editor.Menus;
using Icicle.Editor.Palette;
using Icicle.Editor.Profiler;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Settings;
using Icicle.Editor.ThemeEditor;
using Icicle.Editor.Timeline;
using Icicle.Editor.Undo;
using Icicle.Editor.Vfx;
using Icicle.Editor.Viewport;
using Icicle.Gpu;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

/// <summary>Configuration options for <see cref="EditorPlugin.Create"/>.</summary>
public sealed record EditorPluginOptions(
    Func<string, ProtocolSend> Connect,
    IUserPreferenceStore? Preferences = null,
    string? Theme = null,
    Density? Density = null,
    double? UiScale = null,
    string? Locale = null,
    IReadOnlyList<string>? SystemLanguages = null,
    ILayoutStore? Layout = null,
    string? Project = null,
    string? Scene = null,
    IRecoveryStore? Recovery = null,
    ILayoutStore? Hierarchy = null,
    IProjectSession? Projects = null,
    string? NotAProject = null,
    ILayoutStore? VfxGraph = null,
    ILayoutStore? Assets = null,
    Func<string, IGpuTexture?>? ThumbnailTexture = null,
    string? CodeDir = null,
    ILayoutStore? AnimGraph = null);

/// <summary>
/// The Plugin of the Editor App: assembles all 12 panels, shell chrome, menus, palette,
/// settings modal, Editor commands, and <c>editor.*</c> JSON-RPC inspection methods.
/// Communicates with hosted Game Apps strictly through <see cref="EditorPluginOptions.Connect"/>.
/// </summary>
public static class EditorPlugin
{
    public const string PluginId = "icicle.editor";
    public const string EditorApp = "editor";
    public const string UnknownThemeErrorCode = "editor.unknown_theme";

    private const string MainMenuButtonId = "shell/header/main-menu";
    private static readonly string[] ProjectMenuCommands =
    [
        "project.open",
        "project.new",
        "project.publish",
        "project.patch",
        "project.reveal",
        "project.close",
    ];

    private sealed record OpenedSlot(
        string? Path,
        ILayoutStore? Layout,
        ILayoutStore? Hierarchy,
        ILayoutStore? VfxGraph,
        ILayoutStore? Assets,
        IRecoveryStore? Recovery,
        string? CodeDir = null,
        ILayoutStore? AnimGraph = null);

    private sealed record NativeWindowState(bool Maximized, bool Fullscreen);
    private sealed record PressedAssetState(string? Active);

    /// <summary>Creates the <c>icicle.editor</c> <see cref="PluginDefinition"/> requiring <see cref="UiPlugin.Plugin"/>.</summary>
    public static PluginDefinition Create(EditorPluginOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Connect);

        var session = new EditorShellSession(options);
        return session.BuildPlugin();
    }

    private sealed class EditorShellSession
    {
        private readonly EditorPluginOptions _options;
        private readonly AppearanceController _appearance;
        private readonly SelectionModel _selection;
        private readonly AppSession _main;
        private readonly AppSession _game;
        private readonly AppSession _self;
        private readonly Dictionary<string, AppSession> _apps;
        private readonly AssetCatalogue _assets;
        private readonly StatusFeed _feed;
        private readonly DesignTokens _defaults;
        private readonly FeedbackController _feedback;
        private readonly EditorCommandRegistry _registry;
        private readonly Shortcuts _shortcuts;
        private readonly CommandPalette _palette;
        private readonly Menus.Menus _menus;
        private readonly SettingsModal _settings;
        private readonly SceneSession _sceneSession;
        private readonly GameCode _code;
        private readonly PlaySession _play;
        private readonly GameViewPanel _gameView;
        private readonly ConsolePanel _logPanel;
        private readonly HierarchyPanel _hierarchy;
        private readonly AssetsPanel _assetBrowser;
        private readonly Drops _drops;
        private readonly ViewportPanel _viewport;
        private readonly EditorFields _sharedFields;
        private readonly FieldGalleryPanel _gallery;
        private readonly InspectorPanel _inspector;
        private readonly TimelinePanel _timeline;
        private readonly ThemeEditorPanel _themeEditor;
        private readonly VfxGraphPanel _vfxGraph;
        private readonly AnimGraphPanel _animGraph;
        private readonly ProfilerPanel _profiler;
        private readonly DockView _dock;
        private readonly LayoutsController _layouts;
        private readonly ProjectController? _projects;
        private readonly MenuButtonHandlers _mainMenuButton;
        private readonly MenuButtonHandlers _projectMenuButton;
        private readonly Dictionary<string, int> _own = new(StringComparer.Ordinal);
        private readonly List<EditorToast> _toLog = [];
        private readonly List<Func<MessageCatalog, string>> _toWarn = [];
        private readonly EditorTaskPump _pump;

        private string? _startedFrom;
        private OpenedSlot? _opened;
        private bool _toldNotSaved;
        private UiSurface? _ui;
        private Action? _redraw;
        private UiRuntime? _runtime;
        private Action? _unwatch;
        private bool _previewCopies;
        private Selection<string> _mainSelection = SelectionOps.Empty;
        private int _receiptId;
        private double _receiptAt;
        private string _builtPhase = "gone";
        private double _builtWidth;
        private double _chrome;
        private DesignTokens? _tokens;
        private int _shared;
        private bool _committing;
        private IReadOnlyList<string> _recent = [];
        private HashSet<string> _hostCan = new(StringComparer.Ordinal);
        private NativeWindowState? _nativeWindow;
        private string? _activeAsset;
        private bool _assetsLast;
        private PressedAssetState? _pressedAsset;
        private bool _broughtGame;
        private bool _moving;
        private Timer? _wakeTimer;
        private bool _woke;
        private double _activeAt = double.NegativeInfinity;

        public EditorShellSession(EditorPluginOptions options)
        {
            _options = options;
            _pump = new EditorTaskPump(requestFrame: RequestFrame);
            _startedFrom = options.Scene;
            _opened = options.Project is null && options.Projects is not null
                ? null
                : new OpenedSlot(
                    options.Project,
                    options.Layout,
                    options.Hierarchy,
                    options.VfxGraph,
                    options.Assets,
                    options.Recovery,
                    options.CodeDir,
                    options.AnimGraph);

            var projectHierarchy = new DelegatingLayoutStore(() => _opened?.Hierarchy);
            var projectVfxGraph = new DelegatingLayoutStore(() => _opened?.VfxGraph);
            var projectAnimGraph = new DelegatingLayoutStore(() => _opened?.AnimGraph);
            var projectAssets = new DelegatingLayoutStore(() => _opened?.Assets);
            var projectRecovery = new DelegatingRecoveryStore(() => _opened?.Recovery);

            var overrides = options.Theme is not null || options.Density is not null || options.UiScale is not null
                ? new AppearancePatch(Theme: options.Theme, Density: options.Density, UiScale: options.UiScale)
                : null;

            _appearance = new AppearanceController(new AppearanceOptions(
                Save: SaveSettingAsync,
                Toast: AddToast,
                Changed: HandleAppearanceChanged,
                Preferences: options.Preferences,
                Overrides: overrides,
                SessionLocale: options.Locale,
                SystemLanguages: options.SystemLanguages));

            _selection = new SelectionModel();
            _selection.Changed += () =>
            {
                _assetsLast = false;
                Rebuild();
            };

            _main = CreateAppSession(PanelCatalog.EditedApp, files: null);
            _assets = new AssetCatalogue(_main);
            _assets.OnChanged(Rebuild);
            _game = CreateAppSession(PlaySession.PlayApp, files: _main.Undo);
            _self = CreateAppSession(EditorApp, files: null);
            _apps = new Dictionary<string, AppSession>(StringComparer.Ordinal)
            {
                [_main.Id] = _main,
                [_game.Id] = _game,
                [_self.Id] = _self,
            };

            var rebuildConsole = PanelRebuild(PanelIds.Console);
            var rebuildViewport = PanelRebuild(PanelIds.Viewport);
            _feed = new StatusFeed(_main, rebuildViewport);

            _defaults = DesignTokens.Resolve(_appearance.Theme, Density.Default, reduceMotion: false);
            _feedback = new FeedbackController(Now, _defaults.Motion.Delay, _defaults.Motion.Exit.DurationMs);

            _palette = new CommandPalette(new PaletteHostAdapter(this));
            _menus = new Menus.Menus(new MenuHostAdapter(this));

            _registry = new EditorCommandRegistry(
                services: () => new ServicesAdapter(this, CurrentWorld().Id),
                undo: () => CurrentWorld().Undo,
                beforeRun: CommitField,
                joinOf: KeyBurstTracker.Create(Now, () => _defaults.Motion.Delay.KeyBurst));

            _shortcuts = new Shortcuts(new ShortcutsOptions(
                Registry: _registry,
                ContextKeys: ComputeContextKeys,
                Preferences: options.Preferences,
                Save: SaveSettingAsync,
                Toast: AddToast,
                Warn: text => _toWarn.Add(text),
                Rebuild: Rebuild,
                ContextSnapshot: ComputeContextSnapshot));

            _settings = new SettingsModal(new SettingsHostAdapter(this));

            _sceneSession = new SceneSession(new SceneSessionOptions(
                Project: _opened?.Path,
                Recovery: projectRecovery,
                Call: _main.CallAsync,
                Assets: _assets,
                Undo: _main.Undo,
                CancelGestures: CancelGesturesAsync,
                Selection: _selection,
                Toast: AddToast,
                Rebuild: Rebuild,
                StartedFrom: () => _startedFrom,
                GetProject: () => _opened?.Path));
            _sceneSession.Register(_registry);

            _code = new GameCode(new GameCodeOptions(
                Main: _main,
                Ready: IsCodeRebuildReady,
                Refused: CodeRebuildRefused,
                CancelGestures: CancelGesturesAsync,
                Status: SetStatus,
                Toast: AddToast,
                Dismiss: key => OnPump(() => _feedback.DismissByKey(key))));
            _code.Register(_registry);

            _play = new PlaySession(new PlaySessionOptions(
                Main: _main,
                Game: _game,
                Save: SaveSettingAsync,
                Changed: RebuildShell,
                Leaving: async () =>
                {
                    await CancelGesturesAsync().ConfigureAwait(false);
                    await _code.CurrentAsync().ConfigureAwait(false);
                },
                Started: HandlePlayStarted,
                Stopped: HandlePlayStopped,
                Toast: AddToast));

            var statGroups = new StatGroups();
            _gameView = new GameViewPanel(new GameViewOptions(
                Play: () => _play.State,
                Main: _main,
                Game: _game,
                Surface: () => _ui,
                Rebuild: PanelRebuild(PanelIds.Game),
                Visible: () => IsPanelVisible(PanelIds.Game),
                Stats: statGroups));

            _logPanel = new ConsolePanel(new ConsoleOptions(
                Cache: source => source switch
                {
                    LogSource.Play => _game.Cache,
                    LogSource.Editor => _self.Cache,
                    _ => _main.Cache,
                },
                Playing: () => _play.State != PlayState.Stopped,
                Surface: () => _ui,
                Menus: _menus,
                Rebuild: rebuildConsole,
                RequestFrame: RequestFrame));

            _hierarchy = new HierarchyPanel(new HierarchyPanelOptions(
                Selection: _selection,
                Main: _main,
                Game: _game,
                World: CurrentWorld,
                Surface: () => _ui,
                Menus: _menus,
                AddPoint: ViewportAddPointAsync,
                Rebuild: PanelRebuild(PanelIds.Hierarchy),
                RequestFrame: RequestFrame,
                Store: projectHierarchy));

            _assetBrowser = new AssetsPanel(new AssetsPanelOptions(
                Main: _main,
                Assets: _assets,
                Messages: () => MessageCatalog.ForLocale(_appearance.Locale),
                Surface: () => _ui,
                Menus: _menus,
                Rebuild: PanelRebuild(PanelIds.Assets),
                RequestFrame: RequestFrame,
                Changed: next =>
                {
                    var active = next.Active;
                    if (_ui is not null && (_ui.State.ActiveId is not null || _ui.State.Drag is not null))
                    {
                        _pressedAsset = new PressedAssetState(active);
                        return;
                    }
                    _activeAsset = active;
                    _assetsLast = true;
                    Rebuild();
                },
                Can: method => _hostCan.Contains(method),
                ProjectName: () => _opened?.Path is { } path ? Paths.BaseName(path) : null,
                ImportFiles: ImportDroppedFilesAsync,
                Store: projectAssets,
                ThumbnailTexture: options.ThumbnailTexture));

            _drops = new Drops(new DropOptions(
                Call: _main.CallAsync,
                Assets: _assets,
                Run: (id, args) => _registry.RunAsync(id, args, CommandSource.Drop, interactive: false),
                Group: (label, body) => _registry.GroupAsync(
                    label,
                    CommandSource.Drop,
                    run => body((id, args) => run(id, args))),
                Status: SetStatus,
                Toast: AddToast,
                Folder: () => _assetBrowser.Folder(),
                Surface: () => _ui,
                Tokens: () => _tokens));

            _viewport = new ViewportPanel(new ViewportPanelOptions(
                Main: _main,
                Game: _game,
                Selection: _selection,
                Surface: () => _ui,
                Rebuild: rebuildViewport,
                RequestFrame: RequestFrame,
                Play: () => _play.State,
                Feed: _feed,
                Drop: i => _drops.Viewport(
                    i,
                    (x, y) => ViewportDropPointAsync(i, x, y),
                    () =>
                    {
                        var cell = _ui?.Tree.FindKey(string.Create(CultureInfo.InvariantCulture, $"viewport-cell-{i}"));
                        if (cell is not null) _ui?.Focus(cell.Id, UiInputModality.Pointer);
                    }),
                Preferences: options.Preferences,
                PullFeed: () => _feed.PullAsync(),
                Visible: () => IsPanelVisible(PanelIds.Viewport),
                Stats: statGroups));

            var rebuildFields = PanelRebuild(PanelIds.Inspector, PanelIds.FieldGallery);
            _sharedFields = new EditorFields(new FieldsOptions(
                Rebuild: () =>
                {
                    _gallery?.Invalidate();
                    rebuildFields();
                },
                Surface: () => _ui,
                Reverted: field => SetStatus(m => m.Format(I18nKeys.InspectorReverted, ("field", field))),
                LabelPercent: 38.0,
                MinLabelWidth: 108.0,
                MaxLabelWidth: 168.0));

            _gallery = new FieldGalleryPanel(_sharedFields, PanelRebuild(PanelIds.FieldGallery));

            _inspector = new InspectorPanel(new InspectorPanelOptions(
                Main: _main,
                Assets: _assets,
                World: CurrentWorld,
                Selection: () => _selection.Current,
                Asset: () => _assetsLast ? _activeAsset : null,
                Fields: _sharedFields,
                Menus: _menus,
                Surface: () => _ui,
                Rebuild: PanelRebuild(PanelIds.Inspector),
                Now: Now,
                Preferences: options.Preferences,
                SceneName: msg => _sceneSession.Name(msg),
                ThumbnailTexture: options.ThumbnailTexture));

            _timeline = new TimelinePanel(new TimelineOptions(
                Main: _main,
                Assets: _assets,
                Game: _game,
                Selection: () => _selection.Current,
                Playing: () => _play.State != PlayState.Stopped,
                Surface: () => _ui,
                Toast: AddToast,
                Rebuild: PanelRebuild(PanelIds.Timeline),
                RequestFrame: RequestFrame,
                RelistAssets: _assets.RelistAsync,
                RefsOf: _assets.RefsOfAsync,
                RefItems: _assets.RefItems));

            var rebuildThemeEditor = PanelRebuild(PanelIds.ThemeEditor);
            var themeFields = new EditorFields(new FieldsOptions(
                Rebuild: () =>
                {
                    _themeEditor?.Invalidate();
                    rebuildThemeEditor();
                },
                Surface: () => _ui));
            _themeEditor = new ThemeEditorPanel(new ThemeEditorHost(
                Fields: themeFields,
                Theme: () => _appearance.Theme,
                Path: () => _appearance.Find(_appearance.Theme.Id)?.Path,
                IsOpen: IsThemeEditorOpen,
                RunAsync: (id, args) => _registry.RunAsync(id, args, CommandSource.Button, interactive: false),
                InputBoxAsync: spec => _palette.InputBoxAsync(spec),
                QuickPickAsync: spec => _palette.QuickPickAsync(spec),
                ValidateId: _appearance.NewThemeReason,
                Toast: AddToast,
                Rebuild: rebuildThemeEditor));

            var rebuildVfxGraph = PanelRebuild(PanelIds.VfxGraph);
            _vfxGraph = new VfxGraphPanel(new VfxGraphOptions(
                Main: _main,
                Assets: _assets,
                Fields: new EditorFields(new FieldsOptions(
                    Rebuild: () =>
                    {
                        _vfxGraph?.Invalidate();
                        rebuildVfxGraph();
                    },
                    Surface: () => _ui,
                    Reverted: field => SetStatus(m => m.Format(I18nKeys.InspectorReverted, ("field", field))))),
                Menus: _menus,
                Surface: () => _ui,
                Run: (id, source) => _pump.TrackOnPump(_registry.RunAsync(id, null, source, interactive: true), $"cmd:{id}"),
                Status: SetStatus,
                Toast: AddToast,
                Rebuild: rebuildVfxGraph,
                Now: Now,
                Store: projectVfxGraph,
                PickAssetAsync: (ctx, kind, current, anchor) => _assets.PickAsync(ctx, kind, current, anchor ?? string.Empty),
                RefFromTextAsync: _assets.RefFromAsync,
                AssetMenuEntries: (_, reference) => AssetReferenceMenu.Entries(_assets.ShownDetailed(reference), reference),
                Selection: () => _selection.Current,
                Playing: () => _play.State != PlayState.Stopped,
                Game: _game,
                RelistAssets: _assets.RelistAsync,
                AssetsDir: () => _assetBrowser.AssetsDir));

            var rebuildAnimGraph = PanelRebuild(PanelIds.AnimGraph);
            _animGraph = new AnimGraphPanel(new AnimGraphOptions(
                Main: _main,
                Assets: _assets,
                Fields: new EditorFields(new FieldsOptions(
                    Rebuild: () =>
                    {
                        _animGraph?.Invalidate();
                        rebuildAnimGraph();
                    },
                    Surface: () => _ui,
                    Reverted: field => SetStatus(m => m.Format(I18nKeys.InspectorReverted, ("field", field))))),
                Menus: _menus,
                Surface: () => _ui,
                Run: (id, source) => _pump.TrackOnPump(_registry.RunAsync(id, null, source, interactive: true), $"cmd:{id}"),
                Status: SetStatus,
                Toast: AddToast,
                Rebuild: rebuildAnimGraph,
                Now: Now,
                Store: projectAnimGraph,
                PickAssetAsync: (ctx, kind, current, anchor) => _assets.PickAsync(ctx, kind, current, anchor ?? string.Empty),
                RefFromTextAsync: _assets.RefFromAsync,
                AssetMenuEntries: (_, reference) => AssetReferenceMenu.Entries(_assets.ShownDetailed(reference), reference),
                Selection: () => _selection.Current,
                Playing: () => _play.State != PlayState.Stopped,
                Game: _game,
                RelistAssets: _assets.RelistAsync,
                AssetsDir: () => _assetBrowser.AssetsDir));

            _profiler = new ProfilerPanel(new ProfilerOptions(
                World: CurrentWorld,
                IsOpen: () => IsPanelVisible(PanelIds.Profiler),
                Rebuild: PanelRebuild(PanelIds.Profiler),
                Sessions: [_main, _game]));

            var panelMap = new Dictionary<string, IEditorPanel>(StringComparer.Ordinal)
            {
                [PanelIds.Console] = _logPanel,
                [PanelIds.Hierarchy] = _hierarchy,
                [PanelIds.Inspector] = _inspector,
                [PanelIds.Assets] = _assetBrowser,
                [PanelIds.VfxGraph] = _vfxGraph,
                [PanelIds.AnimGraph] = _animGraph,
                [PanelIds.Profiler] = _profiler,
                [PanelIds.Viewport] = _viewport,
                [PanelIds.Timeline] = _timeline,
                [PanelIds.Game] = _gameView,
                [PanelIds.ThemeEditor] = _themeEditor,
                [PanelIds.FieldGallery] = _gallery,
            };

            var dockPanels = new List<DockPanel>(PanelCatalog.All.Length);
            foreach (var spec in PanelCatalog.All)
            {
                dockPanels.Add(new DockPanel(
                    spec,
                    new BoundaryPanel(
                        spec.Id,
                        panelMap[spec.Id],
                        () => _ui,
                        () => _shared,
                        () => _own.GetValueOrDefault(spec.Id),
                        () => _play.State)));
            }

            _dock = new DockView(new DockOptions(
                Panels: dockPanels,
                Play: () => _play.State,
                Surface: () => _ui,
                Rebuild: RebuildShell,
                Status: SetStatus,
                RequestFrame: RequestFrame,
                Menus: _menus,
                Store: () => _opened?.Layout));
            _dock.Register(_registry);

            _layouts = new LayoutsController(
                _dock,
                options.Preferences,
                PanelCatalog.IsKnown,
                _palette.QuickPickAsync,
                (id, args) => _pump.TrackOnPump(_registry.RunAsync(id, args, CommandSource.Button, interactive: true), $"cmd:{id}"));
            _layouts.Register(_registry);

            // Register commands for every panel (ViewportPanel already registers viewport.upscaling).
            _logPanel.Register(_registry);
            _hierarchy.Register(_registry);
            _inspector.Register(_registry);
            _assetBrowser.Register(_registry);
            _vfxGraph.Register(_registry);
            _animGraph.Register(_registry);
            _profiler.Register(_registry);
            _viewport.Register(_registry);
            _timeline.Register(_registry);
            _gameView.Register(_registry);

            _selection.RegisterCommands(
                _registry,
                async () => (await CurrentWorld().IndexAsync().ConfigureAwait(false)).Selectable,
                () => _hierarchy.Shown());

            DndCommands.Register(_registry, new DndCommandOptions(
                Main: _main,
                Assets: _assets,
                Index: () => CurrentWorld().CurrentAsync()));

            if (options.Projects is not null)
            {
                _projects = new ProjectController(new ProjectsHostAdapter(this, options.Projects));
                _projects.Register(_registry);
            }

            RegisterTopLevelCommands();

            _mainMenuButton = _menus.Button(MainMenuEntries);
            _projectMenuButton = _menus.Button(() =>
            {
                var items = new List<MenuEntry>(ProjectMenuCommands.Length + 2)
                {
                    new MenuSubmenu("recent-projects", static m => m.Get(I18nKeys.MenusRecentProjects), _projects?.Menu() ?? []),
                    MenuEntry.Separator,
                };
                foreach (var cmd in ProjectMenuCommands)
                    items.Add(new MenuCommand(cmd));
                return items;
            });
        }

        public PluginDefinition BuildPlugin() => new(
            PluginId,
            requires: [UiPlugin.Plugin],
            register:
            [
                SystemDefinition.Define(
                    "icicle.editor.dock",
                    on: CoreSchedules.Update,
                    edit: EditPolicy.Run,
                    paramsMap: new() { ["world"] = SystemParam.World() },
                    run: ctx =>
                    {
                        _pump.Drain();
                        _pump.RunScoped(() =>
                        {
                            var timeWords = ctx.World.GetResourceWords(CoreResources.Time);
                            var dt = timeWords.Length > 0 ? BitConverter.UInt32BitsToSingle(timeWords[0]) : 0f;
                            _menus.Frame();
                            if (OnStart()) return;
                            _dock.Frame(h => h - _chrome);
                            var nowMs = Now();
                            _logPanel.Frame();
                            _hierarchy.Frame();
                            _inspector.Frame();
                            _assetBrowser.Frame();
                            _vfxGraph.Frame();
                            _animGraph.Frame();
                            _profiler.Frame(dt, nowMs);
                            _viewport.Frame(dt, nowMs);
                            _timeline.Frame(dt);
                            _gameView.Frame(dt, nowMs);
                            _themeEditor.Frame();
                            // Drops write to the Edit App, so they name its Windows.
                            _drops.Frame(
                                i => ViewportPanel.Windows[i],
                                (i, x, y) => _viewport.DropPointAsync(i, x, y),
                                async (i, x, y) =>
                                {
                                    var pick = await _viewport.PickAtAsync(i, x, y);
                                    if (pick.Entity is not { } entity) return null;
                                    var index = await CurrentWorld().IndexAsync();
                                    return new ViewportDropHit(entity, index.Promoted(entity) != entity);
                                });
                        });
                    }),
                SystemDefinition.Define(
                    "icicle.editor.feedback",
                    on: CoreSchedules.Update,
                    edit: EditPolicy.Run,
                    paramsMap: new() { ["log"] = SystemParam.Log() },
                    run: ctx =>
                    {
                        _pump.DrainFailures(failure =>
                            ctx.Logger.Error($"[{failure.Context}] {failure.Exception.GetType().Name}: {failure.Exception.Message}"));
                        if (_toWarn.Count > 0)
                        {
                            var warnings = _toWarn.ToArray();
                            _toWarn.Clear();
                            foreach (var warning in warnings)
                                ctx.Logger.Warn(warning(MessageCatalog.EnUs));
                        }
                        if (_toLog.Count > 0)
                        {
                            var toasts = _toLog.ToArray();
                            _toLog.Clear();
                            foreach (var t in toasts)
                            {
                                var detail = t.LocalizedDetail?.Invoke(MessageCatalog.EnUs) ?? t.Detail;
                                var text = t.Text(MessageCatalog.EnUs);
                                var message = detail is null ? text : $"{text}\n{detail}";
                                switch (t.Kind)
                                {
                                    case ToastKind.Error:
                                        ctx.Logger.Error(message);
                                        break;
                                    case ToastKind.Warning:
                                        ctx.Logger.Warn(message);
                                        break;
                                    default:
                                        ctx.Logger.Info(message);
                                        break;
                                }
                            }
                        }
                        if (_feedback.Tick())
                            RebuildShell();
                    }),
                InspectionMethodDefinition.DefineSync(
                    EditorRpcMethods.State,
                    "Reads the Editor's client state: selection, project, scene, play state, viewport tools, locale, theme, focus, undo, status, toasts, dock groups, and panel snapshots in en-US.",
                    InspectionEffect.Read,
                    JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>()),
                    new JsonObject { ["type"] = "object" },
                    (_, _) => BuildState().ToJson()),
                InspectionMethodDefinition.DefineSync(
                    EditorRpcMethods.Commands,
                    "Lists the Editor Commands in registration order with en-US titles, descriptions, categories, effective shortcuts, when clauses, enabled states, and argument schemas.",
                    InspectionEffect.Read,
                    JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>()),
                    new JsonObject { ["type"] = "array" },
                    (_, _) => BuildCommandsJson()),
                InspectionMethodDefinition.DefineSync(
                    EditorRpcMethods.Theme,
                    "Reads a Theme in full (active theme unless id is specified), including seeds, overrides, resolved color tokens, contrast report, and diagnostics; fails with editor.unknown_theme.",
                    InspectionEffect.Read,
                    JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                    {
                        ["id"] = JsonSchemaValidator.StringSchema(),
                    }),
                    new JsonObject { ["type"] = "object" },
                    (p, _) => HandleTheme(p)),
                InspectionMethodDefinition.DefineSync(
                    EditorRpcMethods.UiTree,
                    "Reads the laid-out Editor UI tree in logical pixels (multiply by scale for editor.input coordinates), optionally scoped by root id and depth.",
                    InspectionEffect.Read,
                    JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                    {
                        ["root"] = JsonSchemaValidator.StringSchema(),
                        ["depth"] = JsonSchemaValidator.IntegerSchema(min: 0),
                    }),
                    new JsonObject { ["type"] = "object" },
                    (p, _) => HandleUiTree(p)),
                InspectionMethodDefinition.DefineSync(
                    EditorRpcMethods.Input,
                    "Queues host input events for the Editor's next frame (pointer coordinates in window pixels; window defaults to main; pointer press buttons default to its button). Returns queued count.",
                    InspectionEffect.Control,
                    JsonSchemaValidator.ObjectSchema(
                        new Dictionary<string, JsonObject>
                        {
                            ["events"] = JsonSchemaValidator.ArraySchema(new JsonObject { ["type"] = "object" }),
                        },
                        required: ["events"]),
                    JsonSchemaValidator.ObjectSchema(
                        new Dictionary<string, JsonObject>
                        {
                            ["queued"] = JsonSchemaValidator.IntegerSchema(),
                        },
                        required: ["queued"]),
                    (p, _) => HandleInput(p)),
                InspectionMethodDefinition.DefineAsync(
                    EditorRpcMethods.RunCommand,
                    "Runs an Editor Command by id with optional args, ignoring its when clause; fails with editor.unknown_command, editor.command_disabled, editor.invalid_args, or editor.command_failed.",
                    InspectionEffect.Control,
                    JsonSchemaValidator.ObjectSchema(
                        new Dictionary<string, JsonObject>
                        {
                            ["id"] = JsonSchemaValidator.StringSchema(),
                            ["args"] = new JsonObject(),
                            ["interactive"] = JsonSchemaValidator.BoolSchema(),
                        },
                        required: ["id"]),
                    new JsonObject { ["type"] = "object" },
                    async (p, _) => await HandleRunCommandAsync(p).ConfigureAwait(false)),
            ],
            start: StartAsync,
            disposeSync: (_, _) =>
            {
                _wakeTimer?.Dispose();
                _unwatch?.Invoke();
                _dock.Dispose();
            });

        private void RegisterTopLevelCommands()
        {
            _registry.Register(new EditorCommand(
                Id: "project.reveal",
                Title: static m => m.Get(I18nKeys.CommandsProjectReveal),
                Run: async (ctx, _) =>
                {
                    await ctx.CallAsync(PanelCatalog.EditedApp, "host.reveal", new JsonObject { ["path"] = string.Empty }).ConfigureAwait(false);
                    return null;
                })
            {
                Icon = IconName.Reveal,
                Enabled = _ => _opened?.Path is null
                    ? static m => m.Get(I18nKeys.CommandsRequiresProject)
                    : _hostCan.Contains("host.reveal")
                        ? null
                        : static m => m.Get(I18nKeys.CommandsRequiresFileManager),
            });

            _registry.Register(new EditorCommand(
                Id: "view.open-themes-folder",
                Title: static m => m.Get(I18nKeys.SettingsOpenThemesFolder),
                Run: async (ctx, _) =>
                {
                    await ctx.CallAsync(PanelCatalog.EditedApp, "host.reveal", new JsonObject
                    {
                        ["path"] = string.Empty,
                        ["root"] = "themes",
                    }).ConfigureAwait(false);
                    return null;
                })
            {
                Icon = IconName.Reveal,
                Enabled = _ => _hostCan.Contains("host.reveal")
                    ? null
                    : static m => m.Get(I18nKeys.CommandsRequiresFileManager),
            });

            _registry.Register(new EditorCommand(
                Id: "app.quit",
                Title: static m => m.Get(I18nKeys.CommandsAppQuit),
                Run: async (_, _) =>
                {
                    await _main.CallAsync("host.window_control", new JsonObject { ["action"] = "close" }).ConfigureAwait(false);
                    return null;
                })
            {
                Ask = async ctx => await _sceneSession.ConfirmAsync(ctx).ConfigureAwait(false)
                    ? (true, new JsonObject())
                    : (false, null),
            });

            _registry.Register(new EditorCommand(
                Id: "window.toggle-fullscreen",
                Title: static m => m.Get(I18nKeys.CommandsWindowToggleFullscreen),
                Run: async (ctx, _) =>
                {
                    var win = await ctx.CallAsync(PanelCatalog.EditedApp, "host.window", new JsonObject()).ConfigureAwait(false) as JsonObject;
                    var isFullscreen = win is not null && JsonNodeHelpers.TryGetBool(win["fullscreen"], out var fs) && fs;
                    await ctx.CallAsync(PanelCatalog.EditedApp, "host.window_control", new JsonObject
                    {
                        ["action"] = isFullscreen ? "restore" : "fullscreen",
                    }).ConfigureAwait(false);
                    await ReadWindowAsync().ConfigureAwait(false);
                    return null;
                })
            {
                Enabled = _ => _nativeWindow is not null ? null : static m => m.Get(I18nKeys.CommandsRequiresNativeWindow),
                Checked = _ => _nativeWindow?.Fullscreen == true,
            });

            UndoCommands.Register(
                _registry,
                _main.Undo,
                () => _play.State != PlayState.Stopped,
                () => _inspector.MarkStale());

            _appearance.Register(_registry);

            _registry.Register(new EditorCommand(
                Id: "palette.open",
                Title: static m => m.Get(I18nKeys.CommandsPaletteOpen),
                Run: (_, args) =>
                {
                    var query = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["query"], out var q)
                        ? q
                        : string.Empty;
                    _palette.Open(query, ComputeContextKeys());
                    return Task.FromResult<JsonNode?>(null);
                })
            {
                Icon = IconName.Search,
                ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["query"] = JsonSchemaValidator.StringSchema(),
                }),
            });

            _registry.Register(new EditorCommand(
                Id: "menu.open",
                Title: static m => m.Get(I18nKeys.CommandsMenuOpen),
                Run: (_, args) =>
                {
                    List<string>? path = null;
                    if (args is JsonObject obj && obj["path"] is JsonArray arr)
                    {
                        path = new List<string>(arr.Count);
                        foreach (var item in arr)
                        {
                            if (JsonNodeHelpers.TryGetString(item, out var seg))
                                path.Add(seg);
                        }
                    }
                    _menus.Open(new MenuSpec(
                        Entries: MainMenuEntries(),
                        Anchor: MainMenuButtonId,
                        Keyboard: true,
                        Source: CommandSource.Menu,
                        Path: path));
                    return Task.FromResult<JsonNode?>(null);
                })
            {
                ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["path"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
                }),
            });

            _play.Register(_registry);

            _registry.Register(new EditorCommand(
                Id: "lightmap.bake",
                Title: static m => m.Get(I18nKeys.CommandsLightmapBake),
                Run: async (ctx, args) =>
                {
                    var parameters = args is JsonObject obj ? (JsonObject)obj.DeepClone() : new JsonObject();
                    var res = await ctx.CallAsync(PanelCatalog.EditedApp, "lightmap.bake", parameters).ConfigureAwait(false) as JsonObject
                        ?? new JsonObject();
                    var entities = JsonNodeHelpers.TryGetInt64(res["bakedEntities"], out var be) ? be : 0;
                    var probes = JsonNodeHelpers.TryGetInt64(res["probeCount"], out var pc) ? pc : 0;
                    ctx.Status(m => m.Format(I18nKeys.CommandsLightmapBaked, ("entities", entities), ("probes", probes)));
                    return res.DeepClone();
                })
            {
                Icon = IconName.LightPoint,
                ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["bounces"] = JsonSchemaValidator.IntegerSchema(),
                    ["samples"] = JsonSchemaValidator.IntegerSchema(),
                    ["texelsPerUnit"] = JsonSchemaValidator.NumberSchema(),
                    ["atlasSize"] = JsonSchemaValidator.IntegerSchema(),
                    ["bakeDirect"] = JsonSchemaValidator.BoolSchema(),
                    ["intensity"] = JsonSchemaValidator.NumberSchema(),
                    ["probeSpacing"] = JsonSchemaValidator.NumberSchema(),
                    ["denoise"] = JsonSchemaValidator.BoolSchema(),
                    ["includeAllStatic"] = JsonSchemaValidator.BoolSchema(),
                }),
            });

            _registry.Register(new EditorCommand(
                Id: "lightmap.clear",
                Title: static m => m.Get(I18nKeys.CommandsLightmapClear),
                Run: async (ctx, _) =>
                {
                    var res = await ctx.CallAsync(PanelCatalog.EditedApp, "lightmap.clear", new JsonObject()).ConfigureAwait(false) as JsonObject
                        ?? new JsonObject();
                    ctx.Status(static m => m.Get(I18nKeys.CommandsLightmapCleared));
                    return res.DeepClone();
                })
            {
                Icon = IconName.Delete,
            });

            _settings.Register(_registry);
            _shortcuts.Register();
        }

        private async ValueTask StartAsync(PluginContext ctx, JsonObject config, CancellationToken cancellationToken)
        {
            _ = config;
            _ = cancellationToken;
            var settingsTask = ReadPrefsOrEmptyAsync(PreferenceFile.Settings);
            var historyTask = ReadPrefsOrEmptyAsync(PreferenceFile.History);
            var shortcutsTask = _shortcuts.LoadAsync();
            await Task.WhenAll(settingsTask, historyTask, shortcutsTask).ConfigureAwait(false);

            var settings = await settingsTask.ConfigureAwait(false);
            var history = await historyTask.ConfigureAwait(false);
            if (history["palette"] is JsonObject paletteTable && paletteTable["recent"] is JsonArray ids)
            {
                var recent = new List<string>(ids.Count);
                foreach (var item in ids)
                {
                    if (JsonNodeHelpers.TryGetString(item, out var s))
                        recent.Add(s);
                }
                _recent = recent;
            }
            if (settings.Count > 0)
                Configure(settings);

            _redraw = () => ctx.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();

            await Task.WhenAll(
                _appearance.LoadAsync(settings),
                _dock.LoadAsync(),
                _layouts.LoadAsync(),
                NotifyPanelsOpenedAsync()).ConfigureAwait(false);

            if (_options.Preferences is { } prefStore)
            {
                try
                {
                    _unwatch = prefStore.Watch(() => _pump.Post(() => _pump.RunBackground(() => ReloadPreferencesAsync(prefStore), "prefs.reload")));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AddToast(new EditorToast(ToastKind.Error, static m => m.Get(I18nKeys.SettingsNotWatched), Detail: ex.Message));
                }
            }

            var hudCamera = UiPlugin.UiHudCamera(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["clear"] = "color",
                ["clearColor"] = new float[] { 0f, 0f, 0f, 1f },
            });
            var cameraComponents = new ComponentInit[hudCamera.Length + 1];
            Array.Copy(hudCamera, cameraComponents, hudCamera.Length);
            cameraComponents[^1] = new ComponentInit(CoreComponents.Transform);
            ctx.World.Spawn(cameraComponents);

            var tree = new UiTree(
                buildCtx => _ui is not null ? BuildUi(_ui, buildCtx) : new UiNode { Key = "shell" },
                width: 0.0,
                height: 0.0,
                scale: _appearance.Current.UiScale);
            tree.TooltipView = tip => Tooltip.TooltipView(_tokens ?? ResolveTokens(), tip);

            _runtime = ctx.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)
                ?? throw new InvalidOperationException("UiRuntime resource is not available.");
            _ui = _runtime.SetWindowUi("main", tree);
            _ui.KeyRouting = _shortcuts.ToKeyRouting();

            if (_options.NotAProject is not null)
                _projects?.Failed(_options.NotAProject);

            Rebuild();
            tree.Build();

            if (_projects is not null) _pump.RunBackground(_projects.LoadAsync, "projects.load");
            _pump.RunBackground(_sceneSession.StartAsync, "scene.start");
            _pump.RunBackground(ReadWindowAsync, "host.window");
            _pump.RunBackground(ReadHostAsync, "host.discover");

            var polled = double.NegativeInfinity;
            ctx.OnStep(() =>
            {
                _pump.Drain();
                _pump.RunScoped(() =>
                {
                    var nowMs = Now();
                    if (!OnStart() && !_moving)
                    {
                        _pump.RunBackground(_main.Cache.PullAsync, "main.cache.pull");
                        if (nowMs - polled >= AppSession.StatsMs)
                        {
                            polled = nowMs;
                            _pump.RunBackground(_feed.PullAsync, "feed.pull");
                            _pump.RunBackground(_assets.PullAsync, "assets.pull");
                        }
                        _sceneSession.Frame(nowMs);
                        _code.Frame(nowMs);
                    }

                    _play.Frame(nowMs);
                    if (_play.State != PlayState.Stopped)
                        _pump.RunBackground(_game.Cache.PullAsync, "game.cache.pull");
                    if (_logPanel.Source == LogSource.Editor)
                        _pump.RunBackground(_self.Cache.PullAsync, "editor.cache.pull");

                    if (_pressedAsset is not null && (_ui?.State.Drag is not null || _ui?.State.ActiveId is null))
                    {
                        if (_ui?.State.Drag is null)
                        {
                            _activeAsset = _pressedAsset.Active;
                            _assetsLast = true;
                            Rebuild();
                        }
                        _pressedAsset = null;
                    }

                    var copies = DragCopies();
                    if (_ui?.State.Drag is not null && copies != _previewCopies)
                        _ui.RefreshDragPreview();
                    _previewCopies = copies;

                    if (_nativeWindow is not null && Math.Abs(tree.Width - _builtWidth) > 0.0)
                        _pump.RunBackground(ReadWindowAsync, "host.window");
                    if (!string.Equals(ReceiptPhase(), _builtPhase, StringComparison.Ordinal) ||
                        Math.Abs(tree.Width - _builtWidth) > 0.0)
                    {
                        RebuildShell();
                    }
                    ScheduleWake(nowMs);
                });
            });
        }

        // The Editor App steps only when asked, so it asks for the frames that only the passing of time would need.
        private void ScheduleWake(double now)
        {
            static double After(double at, double now) => at > now ? at : double.PositiveInfinity;

            // After the last activity, one frame lets the throttled polls see its outcome, and one more after
            // render.frame_stats' one-second window lets the frame rate read Idle.
            if (!_woke) _activeAt = now;
            _woke = false;
            var next = Math.Min(After(_activeAt + AppSession.StatsMs, now), After(_activeAt + 1000.0 + AppSession.StatsMs, now));
            next = Math.Min(next, After(_feedback.NextExpiry(), now));
            next = Math.Min(next, After(_sceneSession.NextRecoveryAt, now));
            if (_feedback.Receipt is not null && _tokens is { } tokens)
                next = Math.Min(next, After(_receiptAt + tokens.Motion.Delay.StatusReceipt - tokens.Motion.Hover.T95Ms, now));

            _wakeTimer ??= new Timer(_ => _pump.Post(() => _woke = true));
            _wakeTimer.Change(
                double.IsPositiveInfinity(next) ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(Math.Ceiling(next - now) + 1.0),
                Timeout.InfiniteTimeSpan);
        }

        private AppSession CreateAppSession(string id, UndoStack? files)
        {
            AppSession? session = null;
            session = new AppSession(new AppSessionOptions(
                Id: id,
                Connect: _options.Connect,
                Selection: _selection,
                Now: Now,
                Files: files,
                Changed: (gone, components) => HandleAppChanged(session!, gone, components),
                Indexed: (from, to) =>
                {
                    if (from is not null)
                        HandleAppRenamed(session!, s => SelectionOps.WithRenamed(s, eid => EntityIndex.IdIn(eid, from, to), StringComparer.Ordinal));
                    Rebuild();
                },
                Post: _pump.Post));
            session.OnReplaced(() =>
            {
                _pump.RunBackground(CancelGesturesAsync, "gestures.cancel");
                _inspector.Replaced(session);
                var current = ReferenceEquals(session, CurrentWorld()) ? _selection.Current : _mainSelection;
                HandleAppChanged(session, NumberedIds(current), components: null);
            });
            return session;
        }

        private void HandleAppChanged(AppSession app, IReadOnlyList<string> gone, IReadOnlySet<string>? components)
        {
            if (ReferenceEquals(app, _main))
            {
                _timeline.Changed(components);
                _vfxGraph.Changed(components);
                _animGraph.Changed(components);
            }

            if (ReferenceEquals(app, CurrentWorld()))
            {
                _pump.RunBackground(app.IndexAsync, "world.index");
                _selection.Prune(gone);
                _inspector.MarkStale();
                if (components is null) _viewport.MarkStale();
                else _viewport.MarkWorldChanged();
            }
            else if (ReferenceEquals(app, _main))
            {
                _mainSelection = SelectionOps.WithRemoved(_mainSelection, gone, StringComparer.Ordinal);
            }

            if (components is not null)
                PanelRebuild(PanelIds.Console)();
            else
                Rebuild();
        }

        private void HandleAppRenamed(AppSession app, Func<Selection<string>, Selection<string>> follow)
        {
            _inspector.Renamed(app, follow);
            if (ReferenceEquals(app, CurrentWorld()))
            {
                var current = _selection.Current;
                var next = follow(current);
                var wasAsset = _assetsLast;
                if (!next.SequenceEquals(current, StringComparer.Ordinal))
                    _selection.Set(next);
                _assetsLast = wasAsset;
            }
            else if (ReferenceEquals(app, _main))
            {
                _mainSelection = follow(_mainSelection);
            }
        }

        private static IReadOnlyList<string> NumberedIds(Selection<string> sel)
        {
            var list = new List<string>();
            foreach (var id in sel.Ids)
            {
                if (SelectionIds.TryParseEntityNumber(id, out _))
                    list.Add(id);
            }
            return list;
        }

        private void HandleAppearanceChanged()
        {
            _ui?.Tree.Motion.SnapAll();
            _ui?.Tree.SetScale(_appearance.Current.UiScale);
            Rebuild();
        }

        private bool IsCodeRebuildReady() => _play.State == PlayState.Stopped && !_moving && !IsGestureActive();

        private Func<MessageCatalog, string>? CodeRebuildRefused() =>
            OnStart()
                ? static m => m.Get(I18nKeys.CommandsRequiresProject)
                : _play.State == PlayState.Stopped
                    ? null
                    : static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying);

        private void HandlePlayStarted()
        {
            _pump.RunBackground(CancelGesturesAsync, "play.start.cancel");
            _mainSelection = _selection.Current;
            _selection.Prune(NumberedIds(_mainSelection));
            _inspector.MarkStale();
            var sharedGroup = SharedViewportGameGroup();
            if (!_play.FocusGameView || sharedGroup is null || sharedGroup.Active == PanelIds.Game)
                return;
            _dock.Show(PanelIds.Game);
            _broughtGame = true;
        }

        private void HandlePlayStopped()
        {
            _pump.RunBackground(CancelGesturesAsync, "play.stop.cancel");
            _game.Forget();
            _selection.Set(_mainSelection);
            _inspector.MarkStale();
            if (_broughtGame && SharedViewportGameGroup()?.Active == PanelIds.Game)
                _dock.Show(PanelIds.Viewport);
            _broughtGame = false;
        }

        private Task<EntityAddPoint> ViewportAddPointAsync() => _viewport.AddPointAsync();
        private Task<(double X, double Y, double Z)> ViewportDropPointAsync(int cell, double x, double y) => _viewport.DropPointAsync(cell, x, y);
        private Task ImportDroppedFilesAsync(IReadOnlyList<string> paths, string folder) => _drops.ImportFilesAsync(paths, folder);
        private bool IsThemeEditorOpen() => _dock.Layout is null || DockModel.GroupOf(_dock.Layout, PanelIds.ThemeEditor) is not null;

        private bool IsPanelVisible(string panel)
        {
            var layout = _dock.Layout;
            if (layout is null) return false;
            var group = DockModel.GroupOf(layout, panel);
            return group is not null
                && group.Active == panel
                && (layout.Maximized is null || layout.Maximized == group.Id);
        }

        private AppSession CurrentWorld() => _play.State == PlayState.Stopped ? _main : _game;
        private bool OnStart() => _options.Projects is not null && _opened is null;
        private double Now() => _runtime?.Clock() ?? 0.0;
        private void RequestFrame() => _redraw?.Invoke();
        private bool IsGestureActive() => _ui?.State.CapturedId is not null || _ui?.State.Drag is not null;

        private bool DragCopies()
        {
            var keys = _ui?.State.PressedKeys;
            return keys is not null && (keys.Contains("ControlLeft") || keys.Contains("ControlRight"));
        }

        private DockGroup? SharedViewportGameGroup()
        {
            var layout = _dock.Layout;
            if (layout is null) return null;
            var group = DockModel.GroupOf(layout, PanelIds.Game);
            return group is not null && group == DockModel.GroupOf(layout, PanelIds.Viewport) ? group : null;
        }

        private void Rebuild()
        {
            _shared++;
            RebuildShell();
        }

        // The Editor App steps only on demand, so an invalidation from a continuation off the frame asks for the frame that draws it.
        private void RebuildShell()
        {
            _ui?.Tree.Invalidate();
            RequestFrame();
        }

        private Action PanelRebuild(params string[] ids) => () =>
        {
            foreach (var id in ids)
                _own[id] = _own.GetValueOrDefault(id) + 1;
            RebuildShell();
        };

        private string ReceiptPhase()
        {
            if (_feedback.Receipt is null) return "gone";
            if (_tokens is null) return "shown";
            var delay = _tokens.Motion.Delay;
            var hover = _tokens.Motion.Hover;
            return Now() - _receiptAt < delay.StatusReceipt - hover.T95Ms ? "shown" : "leaving";
        }

        private DesignTokens ResolveTokens()
        {
            var theme = _themeEditor.Shown();
            var density = _appearance.Current.Density;
            var reduceMotion = _appearance.Current.ReduceMotion;
            if (_tokens is null
                || !ReferenceEquals(_tokens.Theme, theme)
                || _tokens.Density != density
                || _tokens.ReduceMotion != reduceMotion)
            {
                _tokens = DesignTokens.Resolve(theme, density, reduceMotion);
            }
            return _tokens;
        }

        private UiNode BuildUi(UiSurface surface, IUiBuildContext buildCtx)
        {
            var tree = surface.Tree;
            var t = ResolveTokens();
            _chrome = t.Size.Header + t.Size.StatusBar + t.Size.Island.Gap;
            var locale = _appearance.Locale;
            tree.Motion.Tokens = t.Motion;
            tree.WheelStep = 3.0 * t.Size.Row;
            tree.Locale = locale;
            var msg = MessageCatalog.ForLocale(locale);

            var ctx = new BuildContext(
                Tokens: t,
                Messages: msg,
                CommandTooltip: id =>
                {
                    var command = _registry.Get(id)
                        ?? throw new InvalidOperationException($"No Editor Command \"{id}\" for a Tooltip.");
                    return Tooltip.CommandTooltip(
                        command,
                        msg,
                        _shortcuts.KeysOf(command),
                        _registry.CreateContext(CommandSource.Button, interactive: false));
                },
                Ui: buildCtx,
                RequestFocus: id =>
                {
                    if (id is not null && _ui?.Tree.FindLayout(id) is not null)
                        _ui.Focus(id, _ui.State.Modality);
                },
                Rebuild: RebuildShell);

            surface.DragPreview = payload =>
                DragPreview.Build(ctx, payload, _assets, payload.Kind == DragPayloadKinds.Entities && DragCopies());
            surface.RefreshDragPreview();

            var phase = ReceiptPhase();
            _builtPhase = phase;
            _builtWidth = tree.Width;

            var shownReceipt = _feedback.Receipt;
            var statusVm = new StatusBarViewModel(
                Play: _play.State,
                Receipt: shownReceipt is not null ? new StatusReceipt(_receiptId, shownReceipt, phase == "leaving") : null,
                Feed: _feed,
                Selected: _selection.Current.Ids.Length,
                Entities: _apps[CurrentWorld().Id].Cache.Hierarchy.Length,
                UiScale: _appearance.Current.UiScale,
                Run: (id, args) => _pump.TrackOnPump(_registry.RunAsync(id, args, CommandSource.Button, interactive: true), $"cmd:{id}"),
                CodeError: _code.LastError);

            var engine = _runtime?.Atlas.Engine;
            Func<UiText, double>? measure = engine is not null && tree.Width > 0.0
                ? text => UiText.LayoutUiText(engine, text, null, locale).MaxContentWidth
                : null;
            var statusFit = measure is not null ? new StatusBarFit(tree.Width, measure) : null;

            var start = OnStart();
            var hasProjectMenu = ProjectMenuCommands.Any(id => _registry.Get(id) is not null);
            var top = HeaderView.Build(
                ctx,
                new HeaderViewModel(
                    Scene: _sceneSession.View(),
                    Play: _play.State,
                    Clock: _play.Clock,
                    WindowMaximized: _nativeWindow?.Maximized,
                    MainMenu: _mainMenuButton,
                    ProjectMenu: hasProjectMenu ? _projectMenuButton : null,
                    HasCommand: id => _registry.Get(id) is not null,
                    Run: (id, anchor) => _pump.TrackOnPump(_registry.RunAsync(id, null, CommandSource.Button, interactive: true, anchor: anchor), $"cmd:{id}"),
                    Layout: _layouts.View(msg),
                    OpenLayouts: anchor => _pump.RunBackground(() => _layouts.PickAsync(anchor), "layouts.pick"),
                    Control: action => HandleWindowControl(action, edge: null),
                    IsStartScreen: start),
                new HeaderFit(tree.Width, measure));

            var children = new List<UiNode> { top };
            if (start && _projects is not null)
            {
                children.Add(_projects.Build(ctx, measure));
            }
            else
            {
                var builtDock = _dock.Build(ctx);
                children.Add(builtDock.Dock);
                children.Add(StatusBarView.Build(ctx, statusVm, statusFit));
                foreach (var ov in builtDock.Overlay)
                    children.Add(ov);
            }

            if (_nativeWindow is { Maximized: false, Fullscreen: false })
            {
                foreach (var edge in HeaderView.WindowEdges(e => HandleWindowControl(WindowAction.StartResize, e)))
                    children.Add(edge);
            }

            if (_settings.Node(ctx) is { } settingsNode)
                children.Add(settingsNode);
            foreach (var menuNode in _menus.Nodes(ctx))
                children.Add(menuNode);
            if (_palette.Node(ctx) is { } paletteNode)
                children.Add(paletteNode);
            if (_feedback.BuildToastStack(
                ctx,
                id => _registry.Get(id)?.Title,
                id => _pump.TrackOnPump(_registry.RunAsync(id, null, CommandSource.Button, interactive: true), $"cmd:{id}"),
                RebuildShell,
                id => _ = _ui?.Tree.Motion.Presence(id, false)) is { } toastNode)
            {
                children.Add(toastNode);
            }

            return new UiNode
            {
                Key = "shell",
                Drop = _drops.Files,
                Style = new UiStyle
                {
                    Width = DimensionValue.Percent(100),
                    Height = DimensionValue.Percent(100),
                    FlexDirection = FlexDirection.Column,
                    Background = t.Color.Surface.App,
                },
                Children = children,
            };
        }

        private void HandleWindowControl(WindowAction action, WindowEdge? edge)
        {
            if (action == WindowAction.Close)
            {
                _pump.TrackOnPump(_registry.RunAsync("app.quit", null, CommandSource.Button, interactive: true), "cmd:app.quit");
                return;
            }
            var payload = new JsonObject { ["action"] = action.ToProtocolName() };
            if (edge is { } e)
                payload["edge"] = e.ToProtocolName();
            _pump.RunBackground(() => SendWindowControlAsync(payload), "host.window_control");
        }

        private async Task SendWindowControlAsync(JsonObject payload)
        {
            try
            {
                await _main.CallAsync("host.window_control", payload);
                await ReadWindowAsync();
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("host.window_control", ex);
            }
        }

        private async Task ReadHostAsync()
        {
            try
            {
                var discovered = await _main.CallAsync("rpc.discover") as JsonObject;
                if (discovered?["methods"] is not JsonArray methods) return;
                var next = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in methods)
                {
                    if (item is JsonObject obj &&
                        JsonNodeHelpers.TryGetString(obj["name"], out var name) &&
                        name.StartsWith("host.", StringComparison.Ordinal))
                    {
                        next.Add(name);
                    }
                }
                _hostCan = next;
                Rebuild();
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("host.discover", ex);
            }
        }

        private async Task ReadWindowAsync()
        {
            try
            {
                var win = await _main.CallAsync("host.window", new JsonObject()) as JsonObject;
                if (win is null) return;
                if (!JsonNodeHelpers.TryGetBool(win["maximized"], out var maximized) ||
                    !JsonNodeHelpers.TryGetBool(win["fullscreen"], out var fullscreen))
                {
                    return;
                }
                _nativeWindow = new NativeWindowState(maximized, fullscreen);
                RebuildShell();
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("host.window", ex);
            }
        }

        private async Task<JsonObject> ReadPrefsOrEmptyAsync(PreferenceFile file)
        {
            if (_options.Preferences is null) return new JsonObject();
            try { return await _options.Preferences.ReadSettingsAsync(file); }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpectedParseOrIo("prefs.read", ex);
                return new JsonObject();
            }
        }

        private async Task ReloadPreferencesAsync(IUserPreferenceStore store)
        {
            var settingsTask = ReadPrefsOrEmptyAsync(PreferenceFile.Settings);
            await Task.WhenAll(settingsTask, _shortcuts.LoadAsync(), _layouts.LoadAsync());
            var settings = await settingsTask;
            var hasSettings = settings.Count > 0;
            if (hasSettings)
                Configure(settings);
            await _appearance.LoadAsync(hasSettings ? settings : null);
        }

        private void Configure(JsonObject settings)
        {
            _play.Configure(settings);
            _inspector.Configure(settings);
            _viewport.Configure(settings);
        }

        private void CommitField()
        {
            if (_committing || _ui is null) return;
            _committing = true;
            try { _ui.SubmitText(); }
            finally { _committing = false; }
        }

        private async Task CancelGesturesAsync()
        {
            _ui?.CancelGesture();
            await Task.WhenAll(
                _viewport.CancelGrabAsync(),
                _inspector.CancelGesturesAsync(),
                _main.Undo.CancelAsync(),
                _game.Undo.CancelAsync()).ConfigureAwait(false);
        }

        private Task NotifyPanelsOpenedAsync()
        {
            _inspector.Opened();
            _viewport.Opened();
            _gameView.Opened();
            _profiler.Opened();
            _timeline.Opened();
            return Task.WhenAll(
                _hierarchy.OpenedAsync(),
                _assetBrowser.OpenedAsync(),
                _vfxGraph.OpenedAsync(),
                _animGraph.OpenedAsync());
        }

        private async Task MoveToAsync(Func<Task<OpenedProject?>> swap)
        {
            await CancelGesturesAsync().ConfigureAwait(false);
            _moving = true;
            OpenedProject? next;
            try
            {
                next = await swap().ConfigureAwait(false);
            }
            finally
            {
                _moving = false;
            }

            _opened = next is null
                ? null
                : new OpenedSlot(next.Path, next.Layout, next.Hierarchy, next.VfxGraph, next.Assets, next.Recovery, next.CodeDir, next.AnimGraph);
            _startedFrom = null;
            _menus.Close();
            _selection.Set(SelectionOps.Empty);
            _mainSelection = SelectionOps.Empty;
            _assets.Reset();
            var loading = Task.WhenAll(_dock.LoadAsync(), NotifyPanelsOpenedAsync());
            _main.Forget();
            await loading.ConfigureAwait(false);
            await _sceneSession.StartAsync().ConfigureAwait(false);
            Rebuild();
        }

        private async Task<bool> SaveSettingAsync(string table, string key, JsonNode? value, PreferenceFile file)
        {
            if (_options.Preferences is null) return false;
            var saved = await _options.Preferences.WriteSettingAsync(table, key, value, file).ConfigureAwait(false);
            if (!saved && !_toldNotSaved)
            {
                _toldNotSaved = true;
                AddToast(new EditorToast(ToastKind.Error, static m => m.Get(I18nKeys.SettingsNotSaved)));
            }
            return saved;
        }

        private void AddToast(EditorToast given) => OnPump(() =>
        {
            _feedback.Toast(given);
            _toLog.Add(given);
            RebuildShell();
        });

        private void SetStatus(Func<MessageCatalog, string> receipt) => OnPump(() =>
        {
            _feedback.Status(receipt);
            _receiptId++;
            _receiptAt = Now();
            RebuildShell();
        });

        // Toasts and receipts also come from command continuations off the frame thread; those reach the shell through the pump.
        private void OnPump(Action write)
        {
            if (EditorTaskPump.Current == _pump) write();
            else _pump.Post(write);
        }

        private IReadOnlyList<MenuEntry> MainMenuEntries() =>
            MainMenu.Build(
                _hierarchy.CreateMenu(),
                _appearance.Languages(),
                _layouts.Menu(),
                _projects?.Menu());

        private string? OpenedOverPanel()
        {
            if (_palette.Keys is { } keys &&
                keys.TryGetValue(ContextKeyNames.FocusedPanel, out var value) &&
                value.TryGetString(out var panel) &&
                !string.Equals(panel, "none", StringComparison.Ordinal))
            {
                return panel;
            }
            return null;
        }

        private EditorContextSnapshot ComputeContextSnapshot()
        {
            var input = _ui?.State;
            var focused = input?.FocusedId is { } fid ? _ui?.Tree.FindNode(fid) : null;
            var role = focused?.Role;
            var isListRole = role is UiRole.List or UiRole.ListItem or UiRole.Tree or UiRole.TreeItem or UiRole.Grid or UiRole.GridCell;
            var shownUndo = CurrentWorld().Undo;
            var (projectOpen, sceneOpen, sceneDirty) = _sceneSession.ContextKeys();
            var (flying, viewportTool) = _viewport.ContextKeys();

            return new EditorContextSnapshot(
                FocusedPanel: OpenedOverPanel() ?? _ui?.FocusedPanel() ?? "none",
                TextInputFocus: focused?.TextInput is not null,
                ListFocus: isListRole,
                PopupOpen: _palette.Popup is not null || _menus.Popup is not null,
                ModalOpen: _settings.IsOpen,
                Gesture: IsGestureActive(),
                ProjectOpen: projectOpen,
                SceneOpen: !OnStart() && sceneOpen,
                SceneDirty: sceneDirty,
                PlayState: _play.State.ToProtocolString(),
                InputToGame: _gameView.InputToGame,
                SelectionCount: _selection.Current.Ids.Length,
                Flying: flying,
                ViewportTool: viewportTool,
                CanUndo: shownUndo.CanUndo,
                CanRedo: shownUndo.CanRedo);
        }

        private Dictionary<string, ContextValue> ComputeContextKeys() =>
            ComputeContextSnapshot().ToDictionary();

        private EditorState BuildState()
        {
            var en = MessageCatalog.EnUs;
            var (project, scene) = _sceneSession.State();
            var vp = _viewport.State();
            var (locale, theme) = _appearance.State();
            var undo = _main.Undo;

            var toasts = ImmutableArray.CreateBuilder<EditorToastState>(_feedback.Toasts.Count);
            foreach (var shown in _feedback.Toasts)
            {
                var detail = shown.Toast.LocalizedDetail?.Invoke(en) ?? shown.Toast.Detail;
                var kind = shown.Toast.Kind switch
                {
                    ToastKind.Warning => "warning",
                    ToastKind.Error => "error",
                    _ => "info",
                };
                toasts.Add(new EditorToastState(
                    Id: shown.Id,
                    Kind: kind,
                    Text: shown.Toast.Text(en),
                    Actions: shown.Toast.Actions is null ? [] : [.. shown.Toast.Actions],
                    Detail: detail,
                    Count: shown.Count > 1 ? shown.Count : null));
            }

            var groups = ImmutableArray<EditorDockGroupState>.Empty;
            if (_dock.Layout is { } layout)
            {
                var rawGroups = DockModel.GroupsOf(layout.Root);
                var builder = ImmutableArray.CreateBuilder<EditorDockGroupState>(rawGroups.Length);
                foreach (var g in rawGroups)
                    builder.Add(new EditorDockGroupState(g.Id, g.Panels, g.Active));
                groups = builder.MoveToImmutable();
            }

            return new EditorState(
                Selection: new EditorSelectionState(_selection.Current.Ids, _selection.Current.Active),
                Project: project,
                RecentProjects: _projects?.State() ?? [],
                Scene: scene,
                Layout: _layouts.State(),
                Play: _play.State.ToProtocolString(),
                Tool: vp.Tool,
                Space: vp.Space,
                Pivot: vp.Pivot,
                Snap: vp.Snap,
                Show: vp.Show,
                FocusedCell: vp.FocusedCell,
                Viewports: vp.Viewports,
                Locale: locale,
                Theme: theme,
                Focus: new EditorFocusState(
                    Panel: OpenedOverPanel() ?? _ui?.FocusedPanel(),
                    Popup: _palette.Popup ?? _menus.Popup ?? (_settings.IsOpen ? "modal" : null)),
                AssetSelection: [.. _assetBrowser.Selected()],
                Undo: new EditorUndoState(
                    CanUndo: undo.CanUndo,
                    CanRedo: undo.CanRedo,
                    Depth: undo.Depth,
                    UndoLabel: undo.UndoLabel?.Invoke(en),
                    RedoLabel: undo.RedoLabel?.Invoke(en)),
                Status: _feedback.Receipt?.Invoke(en),
                Context: ComputeContextKeys(),
                Toasts: toasts.MoveToImmutable(),
                DockGroups: groups,
                InspectorLocked: _inspector.IsLocked,
                RecoveryPending: _sceneSession.RecoveryPending,
                Profiler: _profiler.State(),
                Timeline: _timeline.State(),
                Vfx: _vfxGraph.State(),
                Assets: _assetBrowser.State(),
                GameView: _gameView.State(),
                AnimGraph: _animGraph.State());
        }

        private JsonArray BuildCommandsJson()
        {
            var en = MessageCatalog.EnUs;
            var ctx = _registry.CreateContext(CommandSource.Protocol, interactive: false);
            var arr = new JsonArray();
            foreach (var command in _registry.List())
            {
                var disabled = command.Enabled?.Invoke(ctx);
                var checkedState = command.Checked?.Invoke(ctx);
                var info = new EditorCommandInfo(
                    Id: command.Id,
                    Title: command.Title(en),
                    Category: EditorCommandRegistry.GetCategory(command.Id) ?? string.Empty,
                    Keys: _shortcuts.KeysOf(command),
                    Enabled: disabled is null,
                    Description: command.Description?.Invoke(en),
                    When: command.When,
                    DisabledReason: disabled?.Invoke(en),
                    Checked: checkedState,
                    Params: command.ParamsSchema);
                arr.Add((JsonNode)info.ToJson());
            }
            return arr;
        }

        private JsonObject HandleTheme(JsonObject parameters)
        {
            var id = JsonNodeHelpers.TryGetString(parameters["id"], out var given)
                ? given
                : _appearance.Theme.Id;
            var entry = _appearance.Find(id);
            var draft = _themeEditor.Shown();
            if (entry is not null && string.Equals(id, draft.Id, StringComparison.Ordinal) && _themeEditor.Unsaved)
            {
                return EditorThemes.ThemeInfo(entry with { Name = draft.Name, Definition = draft }, unsaved: true).ToJson();
            }
            if (entry is null)
            {
                throw new IcicleError(
                    UnknownThemeErrorCode,
                    $"No Theme \"{id}\"; editor.state lists them.");
            }
            return EditorThemes.ThemeInfo(entry).ToJson();
        }

        private JsonObject HandleUiTree(JsonObject parameters)
        {
            if (_ui is null || _runtime is null)
                throw new IcicleError(IcicleErrorCodes.BadState, "The Editor has not started.");

            var root = JsonNodeHelpers.TryGetString(parameters["root"], out var r) ? r : null;
            int? depth = JsonNodeHelpers.TryGetInt64(parameters["depth"], out var d) ? (int)d : null;
            _ui.Tree.Layout(_runtime.Atlas.Engine);
            var tree = EditorUiTree.FromSurface(_ui, root, depth);
            if (tree is null)
            {
                throw new IcicleError(
                    IcicleErrorCodes.NotFound,
                    $"No UI node \"{root}\"; editor.ui_tree lists them.");
            }
            return tree.ToJson();
        }

        private JsonObject HandleInput(JsonObject parameters)
        {
            if (_runtime is null)
                throw new IcicleError(IcicleErrorCodes.BadState, "The Editor has not started.");
            if (parameters["events"] is not JsonArray rawEvents)
                throw IcicleError.InvalidParams("events", "must be an array");

            var parsed = new List<HostInputEvent>(rawEvents.Count);
            foreach (var item in rawEvents)
            {
                if (item is not JsonObject evObj)
                    throw IcicleError.InvalidParams("events[]", "must be an object");
                parsed.Add(EditorInputEvent.Parse(evObj));
            }
            return new JsonObject { ["queued"] = _runtime.QueueInput(parsed) };
        }

        private async ValueTask<JsonObject> HandleRunCommandAsync(JsonObject parameters)
        {
            if (!JsonNodeHelpers.TryGetString(parameters["id"], out var id))
                throw IcicleError.InvalidParams("id", "must be a string");
            var args = parameters.TryGetPropertyValue("args", out var rawArgs) ? rawArgs : null;
            var interactive = JsonNodeHelpers.TryGetBool(parameters["interactive"], out var iv) && iv;
            var outcome = await _registry.RunAsync(id, args, CommandSource.Protocol, interactive).ConfigureAwait(false);
            if (!outcome.Ok)
            {
                throw new IcicleError(
                    outcome.Code ?? CommandErrorCodes.CommandFailed,
                    outcome.Message ?? $"Editor Command \"{id}\" failed.");
            }
            var obj = new JsonObject();
            if (outcome.Result is not null)
                obj["result"] = outcome.Result.DeepClone();
            return obj;
        }

        private async Task SelectAndFrameEntityAsync(string sceneId)
        {
            await _registry.RunAsync(
                "selection.set",
                new JsonObject { ["entities"] = new JsonArray(sceneId) },
                CommandSource.Palette,
                interactive: true);
            if (!OnStart())
                _pump.TrackOnPump(_registry.RunAsync("viewport.frame-selection", null, CommandSource.Palette, interactive: true), "cmd:viewport.frame-selection");
        }

        private sealed class ServicesAdapter(EditorShellSession owner, string worldId) : IEditorServices
        {
            public ISelectionStore Selection => owner._selection;
            public string World => worldId;

            public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null)
            {
                if (!owner._apps.TryGetValue(appId, out var app))
                    throw new InvalidOperationException($"The Editor has no App \"{appId}\".");
                return app.CallAsync(method, parameters);
            }

            public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec) =>
                owner._palette.QuickPickAsync(spec);

            public Task<string?> InputBoxAsync(InputBoxSpec spec) =>
                owner._palette.InputBoxAsync(spec);

            public void Status(Func<MessageCatalog, string> receipt) => owner.SetStatus(receipt);
            public void Toast(EditorToast toast) => owner.AddToast(toast);
        }

        private sealed class PaletteHostAdapter(EditorShellSession owner) : IPaletteHost
        {
            public EditorCommandRegistry Registry => owner._registry;
            public ImmutableArray<string> KeysOf(EditorCommand command) => owner._shortcuts.KeysOf(command);
            public IReadOnlyList<string> Recent() => owner._recent;

            public void Run(string commandId)
            {
                var next = new List<string>(50) { commandId };
                foreach (var r in owner._recent)
                {
                    if (!string.Equals(r, commandId, StringComparison.Ordinal))
                        next.Add(r);
                    if (next.Count >= 50) break;
                }
                owner._recent = next;
                if (owner._options.Preferences is { } prefs)
                    owner._pump.RunBackground(() => prefs.WriteSettingAsync("palette", "recent", JsonUtil.StringArray(next), PreferenceFile.History), "palette.save_recent");
                owner._pump.TrackOnPump(owner._registry.RunAsync(commandId, null, CommandSource.Palette, interactive: true), $"cmd:{commandId}");
            }

            public void Rebuild() => owner.RebuildShell();
            public void Reveal(int index) => owner._ui?.Tree.ScrollToIndex(CommandPalette.PaletteList, index);
            public double? WidthOf(string nodeId) => owner._ui?.Tree.FindLayout(nodeId)?.Width;

            public void Focus(string nodeId)
            {
                if (owner._ui?.Tree.FindLayout(nodeId) is not null)
                    owner._ui.Focus(nodeId, owner._ui.State.Modality);
            }

            public IReadOnlyList<QuickPickItem<Action>> Prefixed(PalettePrefix prefix)
            {
                if (prefix == PalettePrefix.Asset)
                {
                    var items = owner._assets.AllItems();
                    var result = new QuickPickItem<Action>[items.Count];
                    for (var i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        result[i] = new QuickPickItem<Action>(
                            Id: item.Id,
                            Value: () => owner._pump.TrackOnPump(owner._registry.RunAsync("assets.quick-open", item.Value, CommandSource.Palette, interactive: true), "cmd:assets.quick-open"),
                            Label: item.Label,
                            Icon: item.Icon,
                            Keys: item.Keys,
                            DisabledReason: item.DisabledReason,
                            Tooltip: item.Tooltip,
                            Group: item.Group,
                            Separator: item.Separator);
                    }
                    return result;
                }

                var index = owner.CurrentWorld().LastIndex;
                if (index is null) return [];
                var entities = new QuickPickItem<Action>[index.Selectable.Length];
                for (var i = 0; i < index.Selectable.Length; i++)
                {
                    var sceneId = index.Selectable[i];
                    var entity = index.EntityOf(sceneId);
                    var icon = entity.HasValue ? Icons.EntityIcon(index.ComponentsOf(entity.Value)) : IconName.Entity;
                    entities[i] = new QuickPickItem<Action>(
                        Id: sceneId,
                        Value: () => owner._pump.RunBackground(() => owner.SelectAndFrameEntityAsync(sceneId), "palette.frame_entity"),
                        Label: _ => sceneId,
                        Icon: icon);
                }
                return entities;
            }
        }

        private sealed class MenuHostAdapter(EditorShellSession owner) : IMenuHost
        {
            public EditorCommandRegistry Registry => owner._registry;
            public ImmutableArray<string> KeysOf(EditorCommand command) => owner._shortcuts.KeysOf(command);
            public void Rebuild() => owner.RebuildShell();
            public void Focus(string id) => owner._ui?.Focus(id, UiInputModality.Pointer);
            public string? Pick(double x, double y) => owner._ui?.Pick(x, y)?.Id;
            public double Now() => owner.Now();
            public void Fade(string id, bool open) => _ = owner._ui?.Tree.Motion.Presence(id, open);
        }

        private sealed class SettingsHostAdapter(EditorShellSession owner) : ISettingsHost
        {
            public EditorCommandRegistry Registry => owner._registry;
            public IMenuController Menus => owner._menus;
            public AppearanceController Appearance => owner._appearance;
            public UiSurface? Surface() => owner._ui;
            public ImmutableArray<string> KeysOf(EditorCommand command) => owner._shortcuts.KeysOf(command);
            public bool Rebound(string id) => owner._shortcuts.IsRebound(id);
            public ViewportSettingsSnapshot Viewport() => owner._viewport.SettingsSnapshot();
            public bool FocusGameView() => owner._play.FocusGameView;
            public IStatusFeedSnapshot Feed => owner._feed;
            public string? UpscalingError() => owner._viewport.UpscalingError;
            public void Rebuild() => owner.RebuildShell();
        }

        private sealed class ProjectsHostAdapter(EditorShellSession owner, IProjectSession session) : IProjectsHost
        {
            public IProjectSession Session => session;
            public IUserPreferenceStore? Preferences => owner._options.Preferences;
            public string? Current() => owner._opened?.Path;
            public string? CodeDir() => owner._opened?.CodeDir;
            public Task MoveToAsync(Func<Task<OpenedProject?>> swap) => owner.MoveToAsync(swap);
            public Task<bool> GoOnAsync(CommandContext ctx) => owner._sceneSession.ConfirmAsync(ctx);
            public void Toast(EditorToast toast) => owner.AddToast(toast);

            public string? Keys(string commandId)
            {
                var cmd = owner._registry.Get(commandId);
                if (cmd is null) return null;
                var keys = owner._shortcuts.KeysOf(cmd);
                return keys.Length > 0 ? keys[0] : null;
            }

            public void Run(string commandId, JsonObject? args = null) =>
                owner._pump.TrackOnPump(owner._registry.RunAsync(commandId, args, CommandSource.Button, interactive: true), $"cmd:{commandId}");

            public void Rebuild() => owner.RebuildShell();

            public Task<string?>? NativeFolder() =>
                owner._hostCan.Contains("host.pick_files")
                    ? PickFolderAsync()
                    : null;

            private async Task<string?> PickFolderAsync()
            {
                var answer = await owner._main.CallAsync("host.pick_files", new JsonObject { ["folder"] = true }).ConfigureAwait(false) as JsonObject;
                if (answer?["paths"] is JsonArray arr && arr.Count > 0 && JsonNodeHelpers.TryGetString(arr[0], out var first))
                    return first;
                return null;
            }
        }
    }

    private sealed class DelegatingLayoutStore(Func<ILayoutStore?> target) : ILayoutStore
    {
        public Task<string?> ReadAsync() =>
            target()?.ReadAsync() ?? Task.FromResult<string?>(null);

        public Task WriteAsync(string text) =>
            target()?.WriteAsync(text) ?? Task.CompletedTask;
    }

    private sealed class DelegatingRecoveryStore(Func<IRecoveryStore?> target) : IRecoveryStore
    {
        public Task<string?> ReadAsync() =>
            target()?.ReadAsync() ?? Task.FromResult<string?>(null);

        public Task WriteAsync(string text) =>
            target()?.WriteAsync(text) ?? Task.CompletedTask;

        public Task RemoveAsync() =>
            target()?.RemoveAsync() ?? Task.CompletedTask;
    }

    /// <summary>Tracks shared, panel-own, focus, play, drag, and box-size changes so DockView's <c>panel:&lt;id&gt;</c> memo stays exact.</summary>
    private sealed class BoundaryPanel(
        string id,
        IEditorPanel inner,
        Func<UiSurface?> surface,
        Func<int> shared,
        Func<int> own,
        Func<PlayState> play) : IEditorPanel
    {
        private readonly string _bodyKey = $"body-{id}";
        private (int Inner, int Shared, int Own, PlayState Play, bool Focused, string? DragTarget, double? Width, double? Height) _last;
        private bool _hasLast;
        private int _version;

        public int Version
        {
            get
            {
                var s = surface();
                var at = s?.Tree.FindKey(_bodyKey);
                var current = (
                    inner.Version,
                    shared(),
                    own(),
                    play(),
                    string.Equals(s?.FocusedPanel(), id, StringComparison.Ordinal),
                    s?.State.Drag?.TargetId,
                    at?.Width,
                    at?.Height);
                if (!_hasLast || !current.Equals(_last))
                {
                    _last = current;
                    _hasLast = true;
                    _version++;
                }
                return _version;
            }
        }

        public UiNode Build(BuildContext ctx) => inner.Build(ctx);
        public IReadOnlyList<UiNode>? Actions(BuildContext ctx) => inner.Actions(ctx);
    }

    /// <summary>Manages preset and saved user Named Layouts (<c>layout.*</c> commands, header badge, Window menu).</summary>
    private sealed class LayoutsController(
        DockView dock,
        IUserPreferenceStore? preferences,
        Func<string, bool> isKnown,
        Func<QuickPickSpec<Action>, Task<(bool Picked, Action? Value)>> quickPick,
        Action<string, JsonObject?> run)
    {
        private readonly List<(string Name, DockLayout Layout)> _named = [];

        public async Task LoadAsync()
        {
            _named.Clear();
            if (preferences is null) return;
            JsonObject doc;
            try { doc = await preferences.ReadSettingsAsync(PreferenceFile.Layouts); }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpectedParseOrIo("layouts.load", ex);
                return;
            }
            foreach (var entry in NamedLayouts.ReadLayouts(doc, isKnown))
                _named.Add(entry);
        }

        public EditorLayoutState State()
        {
            var applied = dock.Applied;
            var names = ImmutableArray.CreateBuilder<string>(_named.Count);
            foreach (var (name, _) in _named) names.Add(name);
            return new EditorLayoutState(
                Base: applied.Base.Id,
                Preset: applied.Base.Kind == LayoutBaseKind.Preset,
                Modified: applied.Modified,
                Named: names.MoveToImmutable());
        }

        public HeaderLayoutBadge View(MessageCatalog msg)
        {
            var applied = dock.Applied;
            var preset = LayoutPreset.Default;
            var isPreset = applied.Base.Kind == LayoutBaseKind.Preset &&
                           LayoutPresetExtensions.TryParseId(applied.Base.Id, out preset);
            var name = isPreset
                ? PresetTitle(preset)(msg)
                : applied.Base.Id;
            return new HeaderLayoutBadge(name, IsUser: !isPreset, applied.Modified);
        }

        public async Task PickAsync(string? anchor)
        {
            var reset = ResetTo();
            var items = new List<QuickPickItem<Action>>();
            foreach (var item in ApplyItems())
            {
                items.Add(new QuickPickItem<Action>(
                    Id: item.Id,
                    Value: () => run("layout.apply", item.Value),
                    Label: item.Label,
                    Group: item.Group));
            }
            items.Add(new QuickPickItem<Action>(
                Id: "save-as",
                Value: () => run("layout.save-as", null),
                Label: static m => m.Get(I18nKeys.DockLayoutSaveAs),
                Separator: true));
            items.Add(new QuickPickItem<Action>(
                Id: "reset",
                Value: () => run("layout.reset", null),
                Label: m => m.Format(I18nKeys.DockLayoutResetTo, ("name", PresetTitle(reset)(m)))));
            if (_named.Count > 0)
            {
                items.Add(new QuickPickItem<Action>(
                    Id: "delete",
                    Value: () => run("layout.delete", null),
                    Label: static m => m.Get(I18nKeys.DockLayoutDelete)));
            }

            var (picked, action) = await quickPick(new QuickPickSpec<Action>(
                Placeholder: static m => m.Get(I18nKeys.CommandsSearchLayouts),
                Items: items,
                ActiveId: ActiveId(),
                Anchor: anchor)).ConfigureAwait(false);
            if (picked) action?.Invoke();
        }

        public IReadOnlyList<MenuEntry> Menu()
        {
            var entries = new List<MenuEntry>(LayoutPresetExtensions.All.Length + _named.Count + 4);
            foreach (var preset in LayoutPresetExtensions.All)
            {
                var id = preset.ToId();
                entries.Add(new MenuCommand(
                    Command: "layout.apply",
                    Args: new JsonObject { ["id"] = id },
                    Key: $"preset:{id}",
                    Label: PresetTitle(preset),
                    Checked: () => dock.Applied.Base.Kind == LayoutBaseKind.Preset &&
                                   string.Equals(dock.Applied.Base.Id, id, StringComparison.Ordinal)));
            }
            foreach (var (name, _) in _named)
            {
                var captured = name;
                entries.Add(new MenuCommand(
                    Command: "layout.apply",
                    Args: new JsonObject { ["name"] = captured },
                    Key: $"named:{captured}",
                    Label: _ => captured,
                    Checked: () => dock.Applied.Base.Kind == LayoutBaseKind.Named &&
                                   string.Equals(dock.Applied.Base.Id, captured, StringComparison.Ordinal)));
            }
            entries.Add(MenuEntry.Separator);
            entries.Add(new MenuCommand("layout.save-as"));
            entries.Add(new MenuCommand("layout.reset"));
            entries.Add(new MenuCommand("layout.delete"));
            return entries;
        }

        public void Register(EditorCommandRegistry registry)
        {
            registry.Register(new EditorCommand(
                Id: "layout.apply",
                Title: static m => m.Get(I18nKeys.DockLayoutApply),
                Run: (_, args) =>
                {
                    var obj = args as JsonObject ?? new JsonObject();
                    var hasId = JsonNodeHelpers.TryGetString(obj["id"], out var id);
                    var hasName = JsonNodeHelpers.TryGetString(obj["name"], out var name);
                    if (hasId == hasName)
                        throw new InvalidOperationException("Give either a preset id or the name of a saved layout.");
                    if (hasId)
                    {
                        dock.Apply(new LayoutBase(LayoutBaseKind.Preset, id!));
                    }
                    else
                    {
                        var found = FindNamed(name!);
                        dock.Apply(new LayoutBase(LayoutBaseKind.Named, name!), found);
                    }
                    return Task.FromResult<JsonNode?>(null);
                })
            {
                ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["id"] = JsonSchemaValidator.EnumSchema([.. LayoutPresetExtensions.AllIds]),
                    ["name"] = JsonSchemaValidator.StringSchema(),
                }),
                CustomArgsValidator = CommandArgs.CheckedProperty("name", NotNamedReason, optional: true),
                Ask = async ctx =>
                {
                    var (picked, chosen) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                        Placeholder: static m => m.Get(I18nKeys.CommandsSearchLayouts),
                        Items: ApplyItems(),
                        ActiveId: ActiveId())).ConfigureAwait(false);
                    return picked && chosen is not null ? (true, chosen) : (false, null);
                },
            });

            registry.Register(new EditorCommand(
                Id: "layout.save-as",
                Title: static m => m.Get(I18nKeys.DockLayoutSaveAs),
                Run: async (ctx, args) =>
                {
                    var given = ((JsonObject)args!)["name"]!.GetValue<string>();
                    var name = NamedLayouts.ValidateName(given)!;
                    var layout = dock.Layout ?? throw new InvalidOperationException("The Dock has no Layout yet.");
                    if (preferences is not null)
                    {
                        var written = await preferences.WriteSettingAsync("layouts", name, DockModel.ToDoc(layout), PreferenceFile.Layouts).ConfigureAwait(false);
                        if (!written)
                            throw new InvalidOperationException("layouts.toml does not parse, so the layout was not saved to it.");
                    }
                    SetNamed(name, layout);
                    dock.Apply(new LayoutBase(LayoutBaseKind.Named, name), layout);
                    ctx.Status(m => m.Format(I18nKeys.DockLayoutSaved, ("name", name)));
                    return null;
                })
            {
                ParamsSchema = JsonSchemaValidator.ObjectSchema(
                    new Dictionary<string, JsonObject> { ["name"] = JsonSchemaValidator.StringSchema() },
                    required: ["name"]),
                CustomArgsValidator = CommandArgs.CheckedProperty("name", BadNameReason),
                Ask = async ctx =>
                {
                    var current = dock.Applied.Base;
                    var name = await ctx.InputBoxAsync(new InputBoxSpec(
                        Placeholder: static m => m.Get(I18nKeys.DockLayoutNamePrompt),
                        Value: current.Kind == LayoutBaseKind.Named ? current.Id : null,
                        Validate: text => NamedLayouts.ValidateName(text) is null
                            ? static m => m.Get(I18nKeys.DockLayoutNameInvalid)
                            : null)).ConfigureAwait(false);
                    return name is null ? (false, null) : (true, new JsonObject { ["name"] = name });
                },
            });

            registry.Register(new EditorCommand(
                Id: "layout.reset",
                Title: static m => m.Get(I18nKeys.DockLayoutReset),
                Run: (_, _) =>
                {
                    dock.Apply(new LayoutBase(LayoutBaseKind.Preset, ResetTo().ToId()));
                    return Task.FromResult<JsonNode?>(null);
                }));

            registry.Register(new EditorCommand(
                Id: "layout.delete",
                Title: static m => m.Get(I18nKeys.DockLayoutDelete),
                Run: async (_, args) =>
                {
                    var name = ((JsonObject)args!)["name"]!.GetValue<string>();
                    if (preferences is not null)
                    {
                        var written = await preferences.WriteSettingAsync("layouts", name, null, PreferenceFile.Layouts).ConfigureAwait(false);
                        if (!written)
                            throw new InvalidOperationException("layouts.toml does not parse, so the layout was not deleted from it.");
                    }
                    RemoveNamed(name);
                    var current = dock.Applied.Base;
                    if (current.Kind == LayoutBaseKind.Named && string.Equals(current.Id, name, StringComparison.Ordinal))
                        dock.Rebase(new LayoutBase(LayoutBaseKind.Preset, LayoutPreset.Default.ToId()));
                    return null;
                })
            {
                Enabled = _ => _named.Count == 0 ? static m => m.Get(I18nKeys.DockRequiresNamedLayout) : null,
                ParamsSchema = JsonSchemaValidator.ObjectSchema(
                    new Dictionary<string, JsonObject> { ["name"] = JsonSchemaValidator.StringSchema() },
                    required: ["name"]),
                CustomArgsValidator = CommandArgs.CheckedProperty("name", NotNamedReason),
                Ask = async ctx =>
                {
                    var items = new QuickPickItem<JsonObject>[_named.Count];
                    for (var i = 0; i < _named.Count; i++)
                    {
                        var n = _named[i].Name;
                        items[i] = new QuickPickItem<JsonObject>(
                            Id: n,
                            Value: new JsonObject { ["name"] = n },
                            Label: _ => n);
                    }
                    var (picked, chosen) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                        Placeholder: static m => m.Get(I18nKeys.DockSearchNamedLayouts),
                        Items: items)).ConfigureAwait(false);
                    return picked && chosen is not null ? (true, chosen) : (false, null);
                },
            });
        }

        private static Func<MessageCatalog, string> PresetTitle(LayoutPreset preset) => preset switch
        {
            LayoutPreset.Animate => static m => m.Get(I18nKeys.ShellLayoutAnimate),
            LayoutPreset.Vfx => static m => m.Get(I18nKeys.ShellLayoutVfx),
            _ => static m => m.Get(I18nKeys.ShellLayoutDefault),
        };

        private LayoutPreset ResetTo()
        {
            var b = dock.Applied.Base;
            return b.Kind == LayoutBaseKind.Preset && LayoutPresetExtensions.TryParseId(b.Id, out var preset)
                ? preset
                : LayoutPreset.Default;
        }

        private string ActiveId()
        {
            var b = dock.Applied.Base;
            return $"{(b.Kind == LayoutBaseKind.Preset ? "preset" : "named")}:{b.Id}";
        }

        private IReadOnlyList<QuickPickItem<JsonObject>> ApplyItems()
        {
            var items = new List<QuickPickItem<JsonObject>>(LayoutPresetExtensions.All.Length + _named.Count);
            foreach (var preset in LayoutPresetExtensions.All)
            {
                var id = preset.ToId();
                items.Add(new QuickPickItem<JsonObject>(
                    Id: $"preset:{id}",
                    Value: new JsonObject { ["id"] = id },
                    Label: PresetTitle(preset),
                    Group: static m => m.Get(I18nKeys.DockLayoutPresets)));
            }
            foreach (var (name, _) in _named)
            {
                var captured = name;
                items.Add(new QuickPickItem<JsonObject>(
                    Id: $"named:{captured}",
                    Value: new JsonObject { ["name"] = captured },
                    Label: _ => captured,
                    Group: static m => m.Get(I18nKeys.DockLayoutNamed)));
            }
            return items;
        }

        private string? NotNamedReason(string name) =>
            FindNamed(name) is not null ? null : $"must be the name of a saved layout, not \"{name}\"";

        private static string? BadNameReason(string name) =>
            NamedLayouts.ValidateName(name) is not null
                ? null
                : $"must be 1 to {NamedLayouts.MaxNameLength} characters once trimmed";

        private DockLayout? FindNamed(string name)
        {
            foreach (var (n, layout) in _named)
            {
                if (string.Equals(n, name, StringComparison.Ordinal))
                    return layout;
            }
            return null;
        }

        private void SetNamed(string name, DockLayout layout)
        {
            for (var i = 0; i < _named.Count; i++)
            {
                if (string.Equals(_named[i].Name, name, StringComparison.Ordinal))
                {
                    _named[i] = (name, layout);
                    return;
                }
            }
            _named.Add((name, layout));
        }

        private void RemoveNamed(string name) =>
            _named.RemoveAll(e => string.Equals(e.Name, name, StringComparison.Ordinal));
    }
}
