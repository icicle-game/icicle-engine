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
        "project.settings",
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
        private readonly AppSession[] _otherGames;
        private readonly AppSession _self;
        private readonly Dictionary<string, AppSession> _apps;
        private readonly AssetCatalogue _assets;
        private readonly StatusFeed _feed;
        private readonly AppPoll _window;
        private readonly DesignTokens _defaults;
        private readonly FeedbackController _feedback;
        private readonly EditorCommandRegistry _registry;
        private readonly Shortcuts _shortcuts;
        private readonly CommandPalette _palette;
        private readonly Menus.Menus _menus;
        private readonly SettingsModal _settings;
        private readonly ProjectSettingsModal _projectSettings;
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
        private readonly ThemeEditorPanel _themeEditor;
        private readonly VfxGraphPanel _vfxGraph;
        private readonly AnimGraphPanel _animGraph;
        private readonly DockView _dock;
        private readonly EditorPanels _panels;
        private readonly LayoutsController _layouts;
        private readonly ProjectController? _projects;
        private readonly MenuButtonHandlers _mainMenuButton;
        private readonly MenuButtonHandlers _projectMenuButton;
        private readonly List<EditorToast> _toLog = [];
        private readonly List<Func<MessageCatalog, string>> _toWarn = [];
        private readonly EditorTaskPump _pump;
        private readonly IUserPreferenceStore? _preferences;

        private string? _startedFrom;
        private OpenedSlot? _opened;
        private readonly HashSet<PreferenceFile> _toldNotSaved = [];
        private UiSurface? _ui;
        // Taken anew in each Step: frames are asked for from other threads, also once the App and its World are gone.
        private IRedrawRequest? _redraw;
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

            var overrides = options.Theme is not null || options.Density is not null || options.UiScale is not null
                ? new AppearancePatch(Theme: options.Theme, Density: options.Density, UiScale: options.UiScale)
                : null;

            _preferences = options.Preferences is { } preferences ? new SavingPreferenceStore(preferences, SaveSettingAsync) : null;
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
            _otherGames = [.. Enumerable.Range(2, 3).Select(player => CreateAppSession($"{PlaySession.PlayApp}{player}", files: null))];
            _self = CreateAppSession(EditorApp, files: null);
            _apps = new Dictionary<string, AppSession>(StringComparer.Ordinal)
            {
                [_main.Id] = _main,
                [_game.Id] = _game,
                [_self.Id] = _self,
            };

            // The Viewport draws the GPU warning the feed reads.
            _feed = new StatusFeed(_main, () => _viewport?.Invalidate());
            _window = _main.Poll("host.window", AppSession.StatsMs, () => _main.CallAsync("host.window", new JsonObject()), ShowWindow);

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
                Preferences: _preferences,
                Toast: AddToast,
                Warn: text => _toWarn.Add(text),
                Rebuild: Rebuild,
                ContextSnapshot: ComputeContextSnapshot));

            _settings = new SettingsModal(new SettingsHostAdapter(this));

            _sceneSession = new SceneSession(new SceneSessionOptions(
                Project: _opened?.Path,
                Recovery: () => _opened?.Recovery,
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
                Dismiss: _feedback.DismissByKey));
            _code.Register(_registry);
            _projectSettings = new ProjectSettingsModal(new ProjectSettingsOptions(
                Registry: _registry,
                Main: _main,
                Code: _code,
                ProjectOpen: () => !OnStart(),
                Surface: () => _ui,
                Rebuild: RebuildShell,
                Play: () => _play!,
                Measure: MeasureText));

            _play = new PlaySession(new PlaySessionOptions(
                Main: _main,
                Game: _game,
                Others: _otherGames,
                Save: SaveSettingAsync,
                Changed: RebuildShell,
                Leaving: LeavingAsync,
                Toast: AddToast,
                Surface: () => _ui));
            _main.OnReplaced(() => _pump.RunBackground(_play.ReadProjectAsync, "play.read_project"));
            _play.OnEntered(HandlePlayStarted);
            _play.OnLeft(HandlePlayStopped);

            var statGroups = new StatGroups();
            _gameView = new GameViewPanel(new GameViewOptions(
                Play: _play,
                Surface: () => _ui,
                Rebuild: RebuildShell,
                Stats: statGroups));

            _logPanel = new ConsolePanel(new ConsoleOptions(
                Cache: source => source switch
                {
                    LogSource.Play => _game.Cache,
                    LogSource.Editor => _self.Cache,
                    _ => _main.Cache,
                },
                Playing: () => _play.Playing,
                Surface: () => _ui,
                Menus: _menus,
                Rebuild: RebuildShell,
                RequestFrame: RequestFrame));

            _hierarchy = new HierarchyPanel(new HierarchyPanelOptions(
                Selection: _selection,
                Main: _main,
                Game: _game,
                World: CurrentWorld,
                Surface: () => _ui,
                Menus: _menus,
                AddPoint: ViewportAddPointAsync,
                Rebuild: RebuildShell,
                RequestFrame: RequestFrame,
                Toast: AddToast,
                Store: () => _opened?.Hierarchy,
                MakeGround: () => GroundFiles.CreateAsync(_assets, _sceneSession.State().Scene?.Path is { } scene ? Paths.FolderOf(scene) : _assetBrowser!.Folder(),
                    shape => InspectorPanel.ShapeName(MessageCatalog.ForLocale(_appearance.Locale), shape)),
                TakeBrush: () => _viewport!.TakeBrush()));

            _assetBrowser = new AssetsPanel(new AssetsPanelOptions(
                Main: _main,
                Assets: _assets,
                Messages: () => MessageCatalog.ForLocale(_appearance.Locale),
                Surface: () => _ui,
                Menus: _menus,
                Rebuild: RebuildShell,
                RequestFrame: RequestFrame,
                Toast: AddToast,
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
                Store: () => _opened?.Assets,
                ThumbnailTexture: options.ThumbnailTexture,
                EditedInInspector: path => _inspector!.Edits(path)));

            _drops = new Drops(new DropOptions(
                App: _main,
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

            var ground = new GroundFiles(_assets, AddToast, () =>
            {
                _inspector?.Invalidate();
                _viewport?.Invalidate();
            });
            var cutscenes = new CutsceneSession(_main, _assets, _play.AppOf, AddToast, RebuildShell);
            _viewport = new ViewportPanel(new ViewportPanelOptions(
                Play: _play,
                Selection: _selection,
                Surface: () => _ui,
                Rebuild: RebuildShell,
                RequestFrame: RequestFrame,
                Feed: _feed,
                Drop: i => _drops.Viewport(
                    i,
                    (x, y) => ViewportDropPointAsync(i, x, y),
                    () =>
                    {
                        var cell = _ui?.Tree.FindKey(string.Create(CultureInfo.InvariantCulture, $"viewport-cell-{i}"));
                        if (cell is not null) _ui?.Focus(cell.Id, UiInputModality.Pointer);
                    }),
                Preferences: _preferences,
                Stats: statGroups,
                Ground: ground,
                Assets: _assets,
                Cutscenes: cutscenes));

            _sharedFields = new EditorFields(new FieldsOptions(
                Rebuild: () =>
                {
                    _gallery?.Invalidate();
                    _inspector?.Invalidate();
                    RebuildShell();
                },
                Surface: () => _ui,
                Reverted: TellReverted,
                Measure: MeasureText,
                ResizableLabels: true));

            _gallery = new FieldGalleryPanel(_sharedFields, RebuildShell);

            _inspector = new InspectorPanel(new InspectorPanelOptions(
                Main: _main,
                Assets: _assets,
                World: CurrentWorld,
                Selection: () => _selection.Current,
                Asset: () => _assetsLast ? _activeAsset : null,
                Fields: _sharedFields,
                Menus: _menus,
                Surface: () => _ui,
                Rebuild: RebuildShell,
                Now: Now,
                Preferences: _preferences,
                SceneName: msg => _sceneSession.Name(msg),
                ThumbnailTexture: options.ThumbnailTexture,
                Ground: ground,
                Cutscenes: cutscenes));

            var timeline = new TimelinePanel(new TimelineOptions(
                Main: _main,
                Assets: _assets,
                Play: _play,
                Cutscenes: cutscenes,
                Menus: _menus,
                Camera: _viewport.FocusedCamera,
                Selection: () => _selection.Current,
                Surface: () => _ui,
                Toast: AddToast,
                Rebuild: RebuildShell,
                RequestFrame: RequestFrame));

            var themeFields = new EditorFields(new FieldsOptions(
                Rebuild: () =>
                {
                    _themeEditor?.Invalidate();
                    RebuildShell();
                },
                Surface: () => _ui,
                Reverted: TellReverted,
                Measure: MeasureText,
                LabelWidth: ThemeEditorPanel.LabelWidth,
                PadSides: true));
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
                Rebuild: RebuildShell));

            _vfxGraph = new VfxGraphPanel(new VfxGraphOptions(
                Main: _main,
                Assets: _assets,
                Fields: new EditorFields(new FieldsOptions(
                    Rebuild: () =>
                    {
                        _vfxGraph?.Invalidate();
                        RebuildShell();
                    },
                    Surface: () => _ui,
                    Reverted: TellReverted,
                    Measure: MeasureText,
                    PadSides: true)),
                Menus: _menus,
                Surface: () => _ui,
                Run: (id, source) => _pump.TrackOnPump(_registry.RunAsync(id, null, source, interactive: true), $"cmd:{id}"),
                Status: SetStatus,
                Toast: AddToast,
                Rebuild: RebuildShell,
                Now: Now,
                Store: () => _opened?.VfxGraph,
                Selection: () => _selection.Current,
                Play: _play,
                AssetsDir: () => _assetBrowser.AssetsDir));

            _animGraph = new AnimGraphPanel(new AnimGraphOptions(
                Main: _main,
                Assets: _assets,
                Fields: new EditorFields(new FieldsOptions(
                    Rebuild: () =>
                    {
                        _animGraph?.Invalidate();
                        RebuildShell();
                    },
                    Surface: () => _ui,
                    Reverted: TellReverted,
                    Measure: MeasureText)),
                Menus: _menus,
                Surface: () => _ui,
                Run: (id, source) => _pump.TrackOnPump(_registry.RunAsync(id, null, source, interactive: true), $"cmd:{id}"),
                Status: SetStatus,
                Toast: AddToast,
                Rebuild: RebuildShell,
                Now: Now,
                Store: () => _opened?.AnimGraph,
                Selection: () => _selection.Current,
                Play: _play,
                AssetsDir: () => _assetBrowser.AssetsDir));

            var profiler = new ProfilerPanel(new ProfilerOptions(
                World: CurrentWorld,
                Rebuild: RebuildShell,
                Sessions: [_main, _game]));

            // Dispatch order: the order panels register their Commands, frame, and answer lifecycle events in.
            DockPanel[] listed =
            [
                new(PanelCatalog.Get(PanelIds.Console), _logPanel),
                new(PanelCatalog.Get(PanelIds.Hierarchy), _hierarchy),
                new(PanelCatalog.Get(PanelIds.Inspector), _inspector),
                new(PanelCatalog.Get(PanelIds.Assets), _assetBrowser),
                new(PanelCatalog.Get(PanelIds.VfxGraph), _vfxGraph),
                new(PanelCatalog.Get(PanelIds.AnimGraph), _animGraph),
                new(PanelCatalog.Get(PanelIds.Profiler), profiler),
                new(PanelCatalog.Get(PanelIds.Viewport), _viewport),
                new(PanelCatalog.Get(PanelIds.Timeline), timeline),
                new(PanelCatalog.Get(PanelIds.Game), _gameView),
                new(PanelCatalog.Get(PanelIds.ThemeEditor), _themeEditor),
                new(PanelCatalog.Get(PanelIds.FieldGallery), _gallery),
            ];


            _dock = new DockView(new DockOptions(
                Panels: [.. PanelCatalog.All.Select(spec => listed.Single(p => p.Spec == spec))],
                Play: () => _play.ShownState,
                Surface: () => _ui,
                Rebuild: RebuildShell,
                Toast: AddToast,
                RequestFrame: RequestFrame,
                Menus: _menus,
                Store: () => _opened?.Layout,
                Shared: () => _shared));
            _dock.Register(_registry);
            _panels = new EditorPanels(listed, _dock.Shows);

            _layouts = new LayoutsController(
                _dock,
                options.Preferences,
                AddToast,
                PanelCatalog.IsKnown,
                _palette.QuickPickAsync,
                (id, args) => _pump.TrackOnPump(_registry.RunAsync(id, args, CommandSource.Button, interactive: true), $"cmd:{id}"));
            _layouts.Register(_registry);

            _panels.Register(_registry);

            _selection.RegisterCommands(
                _registry,
                async () => (await CurrentWorld().IndexAsync()).Selectable,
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
                        _redraw = ctx.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest);
                        _pump.Drain();
                        _pump.RunScoped(() =>
                        {
                            _menus.Frame();
                            _projectSettings.Frame();
                            if (OnStart()) return;
                            _dock.Frame(h => h - _chrome);
                            _panels.Frame(ctx.World.GetResource(CoreResources.Time).Dt, Now());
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
                    (_, _) => BuildState()),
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
                            ["interactive"] = JsonSchemaValidator.BoolSchema().WithDefault(false),
                        },
                        required: ["id"]),
                    new JsonObject { ["type"] = "object" },
                    async (p, _) => await HandleRunCommandAsync(p)),
            ],
            start: StartAsync,
            dispose: async (_, _) =>
            {
                _wakeTimer?.Dispose();
                _unwatch?.Invoke();
                // No frame runs any more, so nothing here may wait for one.
                await Task.WhenAll(
                    _dock.FlushAsync(),
                    _panels.FlushAsync(),
                    _projects?.FlushAsync() ?? Task.CompletedTask).ConfigureAwait(false);
            });

        private void RegisterTopLevelCommands()
        {
            _registry.Register(new EditorCommand(
                Id: "project.reveal",
                Title: static m => m.Get(I18nKeys.CommandsProjectReveal),
                Run: async (ctx, _) =>
                {
                    await ctx.CallAsync(PanelCatalog.EditedApp, "host.reveal", new JsonObject { ["path"] = string.Empty });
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
                    });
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
                    await _main.CallAsync("host.window_control", new JsonObject { ["action"] = "close" });
                    return null;
                })
            {
                Ask = async ctx => await _sceneSession.ConfirmAsync(ctx)
                    ? (true, new JsonObject())
                    : (false, null),
            });

            _registry.Register(new EditorCommand(
                Id: "window.toggle-fullscreen",
                Title: static m => m.Get(I18nKeys.CommandsWindowToggleFullscreen),
                Run: async (ctx, _) =>
                {
                    var win = await ctx.CallAsync(PanelCatalog.EditedApp, "host.window", new JsonObject()) as JsonObject;
                    var isFullscreen = win is not null && JsonNodeHelpers.TryGetBool(win["fullscreen"], out var fs) && fs;
                    await ctx.CallAsync(PanelCatalog.EditedApp, "host.window_control", new JsonObject
                    {
                        ["action"] = isFullscreen ? "restore" : "fullscreen",
                    });
                    await _window.PullAsync();
                    return null;
                })
            {
                Enabled = _ => _nativeWindow is not null ? null : static m => m.Get(I18nKeys.CommandsRequiresNativeWindow),
                Checked = _ => _nativeWindow?.Fullscreen == true,
            });

            UndoCommands.Register(
                _registry,
                _main.Undo,
                () => _play.Playing,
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
                    var res = await CallWithLightingAsync(ctx, "lightmap.bake", parameters);
                    var entities = JsonNodeHelpers.TryGetInt64(res["bakedEntities"], out var be) ? be : 0;
                    var probes = JsonNodeHelpers.TryGetInt64(res["probeCount"], out var pc) ? pc : 0;
                    ctx.Status(m => m.Format(I18nKeys.CommandsLightmapBaked, ("entities", entities), ("probes", probes)));
                    return res.DeepClone();
                })
            {
                Icon = IconName.LightPoint,
                Enabled = NeedsSavedScene,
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
                    var res = await CallWithLightingAsync(ctx, "lightmap.clear", new JsonObject());
                    ctx.Status(static m => m.Get(I18nKeys.CommandsLightmapCleared));
                    return res.DeepClone();
                })
            {
                Icon = IconName.Delete,
                Enabled = NeedsSavedScene,
            });

            _registry.Register(new EditorCommand(
                Id: "lightmap.bake-reflections",
                Title: static m => m.Get(I18nKeys.CommandsReflectionsBake),
                Run: async (ctx, _) =>
                {
                    var res = await CallWithLightingAsync(ctx, "render.bake_reflection_probes", new JsonObject());
                    var probes = JsonNodeHelpers.TryGetInt64(res["bakedCount"], out var count) ? count : 0;
                    ctx.Status(m => m.Format(I18nKeys.CommandsReflectionsBaked, ("probes", probes)));
                    return res.DeepClone();
                })
            {
                Icon = IconName.LightPoint,
                Enabled = NeedsSavedScene,
            });

            _registry.Register(new EditorCommand(
                Id: "lightmap.clear-reflections",
                Title: static m => m.Get(I18nKeys.CommandsReflectionsClear),
                Run: async (ctx, _) =>
                {
                    var res = await CallWithLightingAsync(ctx, "render.clear_reflection_probes", new JsonObject());
                    ctx.Status(static m => m.Get(I18nKeys.CommandsReflectionsCleared));
                    return res.DeepClone();
                })
            {
                Icon = IconName.Delete,
                Enabled = NeedsSavedScene,
            });

            _settings.Register(_registry);
            _projectSettings.Register(_registry);
            _shortcuts.Register();
        }

        // Baked light is kept in a file beside that of the Scene.
        private Func<MessageCatalog, string>? NeedsSavedScene(CommandContext ctx) =>
            _sceneSession.State().Scene?.Path is null ? static m => m.Get(I18nKeys.CommandsRequiresSavedScene) : null;

        /// <summary>Calls a method that changes the baked light of the open Scene; its undo also puts back the file that holds the light.</summary>
        private async Task<JsonObject> CallWithLightingAsync(CommandContext ctx, string method, JsonObject parameters)
        {
            var scene = _sceneSession.State().Scene!.Path!;
            var file = scene[..^AssetSuffixes.Scene.Length] + AssetSuffixes.Lighting;

            async Task<string?> ReadAsync()
            {
                try
                {
                    var read = await _main.CallAsync("asset.read", new JsonObject { ["path"] = file, ["encoding"] = "base64" });
                    return read!["base64"]!.GetValue<string>();
                }
                catch (IcicleError ex) when (ex.Code == IcicleErrorCodes.UnknownName)
                {
                    return null;
                }
            }

            // shortcut: each bake that can be undone keeps the whole file in memory; keep it on disk once bakes take hundreds of MB.
            var other = await ReadAsync();
            async Task SwapAsync()
            {
                var now = await ReadAsync();
                if (other is null) await _main.CallAsync("lightmap.clear", new JsonObject { ["scene"] = scene });
                else await _main.CallAsync("asset.write", new JsonObject { ["path"] = file, ["base64"] = other });
                other = now;
            }

            parameters["scene"] = scene;
            var result = await ctx.CallAsync(PanelCatalog.EditedApp, method, parameters) as JsonObject ?? new JsonObject();
            ctx.Group.Record(UndoWrite.FromAction(new DelegateUndoAction(SwapAsync, SwapAsync)));
            return result;
        }

        private async ValueTask StartAsync(PluginContext ctx, JsonObject config, CancellationToken cancellationToken)
        {
            _ = config;
            _ = cancellationToken;
            var settingsTask = ReadPrefsAsync(PreferenceFile.Settings);
            var historyTask = ReadPrefsAsync(PreferenceFile.History);
            var shortcutsTask = _shortcuts.LoadAsync();
            await Task.WhenAll(settingsTask, historyTask, shortcutsTask);

            var settings = await settingsTask ?? [];
            var history = await historyTask;
            if (history?["palette"] is JsonObject paletteTable && paletteTable["recent"] is JsonArray ids)
            {
                var recent = new List<string>(ids.Count);
                foreach (var item in ids)
                {
                    if (JsonNodeHelpers.TryGetString(item, out var s))
                        recent.Add(s);
                }
                _recent = recent;
            }
            Configure(settings);

            await Task.WhenAll(
                _appearance.LoadAsync(settings),
                _dock.LoadAsync(),
                _layouts.LoadAsync(),
                _panels.OpenedAsync());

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
                scale: _appearance.Current.UiScale,
                // Painting builds too, outside of a Step; what a Panel starts then is the Editor's work all the same.
                scope: _pump.RunScoped);
            tree.TooltipView = tip => Tooltip.TooltipView(_tokens ?? ResolveTokens(), tip);

            _runtime = ctx.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)
                ?? throw new InvalidOperationException("UiRuntime resource is not available.");
            _ui = _runtime.SetWindowUi("main", tree, new UiSurfaceOptions(HandlerContext: _pump.Context));
            _ui.KeyRouting = _shortcuts.ToKeyRouting();

            if (_options.NotAProject is not null)
                _projects?.Failed(_options.NotAProject);

            Rebuild();
            tree.Build();

            if (_projects is not null) _pump.RunBackground(_projects.LoadAsync, "projects.load");
            _pump.RunBackground(_sceneSession.StartAsync, "scene.start");
            _pump.RunBackground(_window.PullAsync, "host.window");
            _pump.RunBackground(ReadHostAsync, "host.discover");
            _pump.RunBackground(_play.ReadProjectAsync, "play.read_project");

            ctx.OnStep(() =>
            {
                _pump.Drain();
                _pump.RunScoped(() =>
                {
                    var nowMs = Now();
                    if (!OnStart() && !_moving)
                    {
                        _pump.RunBackground(_main.Cache.PullAsync, "main.cache.pull");
                        _feed.Frame(nowMs);
                        _assets.Frame(nowMs);
                        _sceneSession.Frame(nowMs);
                        _code.Frame(nowMs);
                    }

                    _play.Frame(nowMs);
                    // The Play world is read only once the panels show the Play App, so its first read reaches them there.
                    if (_play.Playing)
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

                    // Again and again: a window manager may maximize the window some time after it was asked to or gave it its size.
                    if (_nativeWindow is not null) _window.Tick(nowMs);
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
                }));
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
            _panels.WorldChanged(app, components);

            if (ReferenceEquals(app, CurrentWorld()))
            {
                _pump.RunBackground(app.IndexAsync, "world.index");
                _selection.Prune(gone);
            }
            else if (ReferenceEquals(app, _main))
            {
                _mainSelection = SelectionOps.WithRemoved(_mainSelection, gone, StringComparer.Ordinal);
            }

            if (components is null) Rebuild();
            else RebuildShell();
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

        private bool IsCodeRebuildReady() => _play.Stopped && !_moving && !IsGestureActive();

        private Func<MessageCatalog, string>? CodeRebuildRefused() =>
            OnStart()
                ? static m => m.Get(I18nKeys.CommandsRequiresProject)
                : _play.Stopped
                    ? null
                    : static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying);

        private async Task LeavingAsync()
        {
            // Only a start clones main, so only a start waits for main to run the latest code, and may be refused.
            var starting = _play.Stopped;
            await CancelGesturesAsync();
            if (starting) await _code.CurrentAsync();
        }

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
            foreach (var other in _otherGames) other.Forget();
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

        private AppSession CurrentWorld() => _play.Shown;
        private bool OnStart() => _options.Projects is not null && _opened is null;
        private double Now() => _runtime?.Clock() ?? 0.0;
        private void RequestFrame() => _redraw?.Request();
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
                CodeError: _code.LastError,
                Publishing: _projects?.Publish.Progress?.Share);

            var engine = _runtime?.Atlas.Engine;
            Func<UiText, double>? measure = engine is not null && tree.Width > 0.0 ? text => MeasureText(text)!.Value : null;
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
                    IsStartScreen: start,
                    Players: _play.ForSeveral ? _play.Players : null),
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
            if (_projectSettings.Node(ctx) is { } projectSettingsNode)
                children.Add(projectSettingsNode);
            if (_projects?.Publish.Node(ctx, tree.Width) is { } publishNode)
                children.Add(publishNode);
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
                await _window.PullAsync();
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

        private void ShowWindow(JsonNode? answer)
        {
            if (answer is not JsonObject win
                || !JsonNodeHelpers.TryGetBool(win["maximized"], out var maximized)
                || !JsonNodeHelpers.TryGetBool(win["fullscreen"], out var fullscreen)
                || new NativeWindowState(maximized, fullscreen) is var now && now == _nativeWindow)
            {
                return;
            }
            _nativeWindow = now;
            RebuildShell();
        }

        // Nothing of a file that cannot be read.
        private async Task<JsonObject?> ReadPrefsAsync(PreferenceFile file)
        {
            if (_options.Preferences is null) return null;
            try { return await _options.Preferences.ReadSettingsAsync(file); }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpectedParseOrIo("prefs.read", ex);
                return null;
            }
        }

        private async Task ReloadPreferencesAsync(IUserPreferenceStore store)
        {
            var settingsTask = ReadPrefsAsync(PreferenceFile.Settings);
            await Task.WhenAll(settingsTask, _shortcuts.LoadAsync(), _layouts.LoadAsync());
            var settings = await settingsTask;
            if (settings is not null)
                Configure(settings);
            await _appearance.LoadAsync(settings);
        }

        private void Configure(JsonObject settings)
        {
            _play.Configure(settings);
            _panels.Configure(settings);
        }

        private double? MeasureText(UiText text) =>
            _runtime?.Atlas.Engine is { } engine ? UiText.LayoutUiText(engine, text, null, _appearance.Locale).MaxContentWidth : null;

        private void TellReverted(string field) =>
            SetStatus(m => m.Format(I18nKeys.InspectorReverted, ("field", field)));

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
                _panels.CancelGesturesAsync(),
                _main.Undo.CancelAsync(),
                _game.Undo.CancelAsync());
        }

        private async Task MoveToAsync(Func<Task<OpenedProject?>> swap)
        {
            // Text being typed belongs to the Project that is left, never to the next one.
            _ui?.Focus(null);
            await CancelGesturesAsync();
            _moving = true;
            OpenedProject? next;
            try
            {
                next = await swap();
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
            var loading = Task.WhenAll(_dock.LoadAsync(), _panels.OpenedAsync());
            _main.Forget();
            await loading;
            await _sceneSession.StartAsync();
            Rebuild();
        }

        private async Task<bool> SaveSettingAsync(string table, string key, JsonNode? value, PreferenceFile file)
        {
            if (_options.Preferences is null) return false;
            var toast = new EditorToast(ToastKind.Error, m => m.Format(I18nKeys.SettingsNotSaved, ("file", file.ToFileName())));
            try
            {
                if (await _options.Preferences.WriteSettingAsync(table, key, value, file))
                {
                    _toldNotSaved.Remove(file);
                    return true;
                }
            }
            catch (Exception ex)
            {
                toast = EditorFile.Unwritable(file.ToFileName(), ex);
            }
            if (_toldNotSaved.Add(file)) AddToast(toast);
            return false;
        }

        private void AddToast(EditorToast given)
        {
            _feedback.Toast(given);
            _toLog.Add(given);
            RebuildShell();
        }

        private void SetStatus(Func<MessageCatalog, string> receipt)
        {
            _feedback.Status(receipt);
            _receiptId++;
            _receiptAt = Now();
            RebuildShell();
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

        private bool ModalOpen => _settings.IsOpen || _projectSettings.IsOpen || _projects?.Publish.IsOpen == true;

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
                ModalOpen: ModalOpen,
                Gesture: IsGestureActive(),
                ProjectOpen: projectOpen,
                SceneOpen: !OnStart() && sceneOpen,
                SceneDirty: sceneDirty,
                PlayState: _play.ShownState.ToProtocolString(),
                InputToGame: _gameView.InputToGame,
                SelectionCount: _selection.Current.Ids.Length,
                Flying: flying,
                ViewportTool: viewportTool,
                CanUndo: shownUndo.CanUndo,
                CanRedo: shownUndo.CanRedo);
        }

        private Dictionary<string, ContextValue> ComputeContextKeys() =>
            ComputeContextSnapshot().ToDictionary();

        private JsonObject BuildState()
        {
            var en = MessageCatalog.EnUs;
            var (project, scene) = _sceneSession.State();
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

            var state = new EditorState(
                Selection: new EditorSelectionState(_selection.Current.Ids, _selection.Current.Active),
                Project: project,
                RecentProjects: _projects?.State() ?? [],
                Scene: scene,
                Layout: _layouts.State(),
                Play: _play.State.ToProtocolString(),
                Locale: locale,
                Theme: theme,
                Focus: new EditorFocusState(
                    Panel: OpenedOverPanel() ?? _ui?.FocusedPanel(),
                    Popup: _palette.Popup ?? _menus.Popup ?? (ModalOpen ? "modal" : null)),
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
                RecoveryPending: _sceneSession.RecoveryPending).ToJson();
            _panels.State(state);
            return state;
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

        private JsonObject HandleTheme(JsonFields parameters)
        {
            var id = parameters.StringOrNull("id") ?? _appearance.Theme.Id;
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

        private JsonObject HandleUiTree(JsonFields parameters)
        {
            if (_ui is null || _runtime is null)
                throw new IcicleError(IcicleErrorCodes.BadState, "The Editor has not started.");

            var root = parameters.StringOrNull("root");
            var depth = parameters.IntegerOrNull("depth");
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

        private JsonObject HandleInput(JsonFields parameters)
        {
            if (_runtime is null)
                throw new IcicleError(IcicleErrorCodes.BadState, "The Editor has not started.");
            return new JsonObject { ["queued"] = _runtime.QueueInput([.. parameters.Objects("events").Select(HostInputCodec.Decode)]) };
        }

        private async ValueTask<JsonObject> HandleRunCommandAsync(JsonFields parameters)
        {
            var id = parameters.String("id");
            var args = parameters.Json("args");
            var interactive = parameters.Bool("interactive");
            var outcome = await _pump.RunAsync(() => _registry.RunAsync(id, args, CommandSource.Protocol, interactive));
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
                if (owner._preferences is { } prefs)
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
                    return [.. owner._assets.AllItems().Select(item => item.With<Action>(() =>
                        owner._pump.TrackOnPump(owner._registry.RunAsync("assets.quick-open", item.Value, CommandSource.Palette, interactive: true), "cmd:assets.quick-open")))];
                }

                var world = owner.CurrentWorld();
                if (world.LastIndex is not { } index) return [];
                var entities = new QuickPickItem<Action>[index.Selectable.Length];
                for (var i = 0; i < index.Selectable.Length; i++)
                {
                    var sceneId = index.Selectable[i];
                    var entity = index.EntityOf(sceneId);
                    var icon = entity.HasValue ? world.Icons.OfEntity(index.ComponentsOf(entity.Value)) : IconName.Entity;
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
            public void Dismiss(string key) => owner._feedback.DismissByKey(key);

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
                var answer = await owner._main.CallAsync("host.pick_files", new JsonObject { ["folder"] = true }) as JsonObject;
                if (answer?["paths"] is JsonArray arr && arr.Count > 0 && JsonNodeHelpers.TryGetString(arr[0], out var first))
                    return first;
                return null;
            }
        }
    }

    /// <summary>
    /// Manages preset and saved user Named Layouts (<c>layout.*</c> commands, header badge, Window menu). The
    /// preference store refuses to write one into a <c>layouts.toml</c> that does not parse, and the command says so.
    /// </summary>
    private sealed class LayoutsController(
        DockView dock,
        IUserPreferenceStore? preferences,
        Action<EditorToast> toast,
        Func<string, bool> isKnown,
        Func<QuickPickSpec<Action>, Task<(bool Picked, Action? Value)>> quickPick,
        Action<string, JsonObject?> run)
    {
        private readonly List<(string Name, DockLayout Layout)> _named = [];
        private EditorFile? _file;

        public Task LoadAsync()
        {
            _file ??= new EditorFile(new EditorFileOptions(
                "layouts.toml",
                () => EditorFileStore.Of(preferences, PreferenceFile.Layouts),
                doc => _named.AddRange(NamedLayouts.ReadLayouts(doc, isKnown).Where(entry => FindNamed(entry.Name) is null)),
                Write: null,
                toast,
                static m => m.Get(I18nKeys.SettingsLayoutsUnreadable)));
            _named.Clear();
            return _file.LoadAsync();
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
                Anchor: anchor));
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
                        ActiveId: ActiveId()));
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
                        var written = await preferences.WriteSettingAsync("layouts", name, DockModel.ToDoc(layout), PreferenceFile.Layouts);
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
                            : null));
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
                        var written = await preferences.WriteSettingAsync("layouts", name, null, PreferenceFile.Layouts);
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
                        Items: items));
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
