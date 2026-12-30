using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Viewport;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor;

/// <summary>Result of fitting the Play App's window and logical picture inside the Game panel box.</summary>
public readonly record struct GameFitResult(
    int WindowWidth,
    int WindowHeight,
    double PictureWidth,
    double PictureHeight);

/// <summary>Configuration options for <see cref="GameViewPanel"/>.</summary>
public sealed record GameViewOptions(
    PlaySession Play,
    Func<UiSurface?> Surface,
    Action Rebuild,
    StatGroups? Stats = null);

/// <summary>
/// The Game panel: renders the Play App's <c>main</c> Window Texture at the chosen resolution/aspect and pixel scale,
/// routes native window input on pointer press until released (including <c>Shift+F1</c> and <c>host.window</c> polling),
/// and toggles the frame-stats overlay.
/// </summary>
public sealed class GameViewPanel : IEditorPanel
{
    /// <summary>Supported Game window sizing modes: free fit, fixed aspect ratios, or fixed pixel resolutions.</summary>
    public static readonly ImmutableArray<string> Sizes =
        ["free", "16:9", "16:10", "4:3", "1920x1080", "1280x720"];

    /// <summary>Supported device-pixels-per-window-pixel scales.</summary>
    public static readonly ImmutableArray<double> Scales = [0.5, 1.0, 2.0];

    private const double FocusPollMs = 250.0;
    private const double ShortStatsHeight = 400.0;

    private readonly GameViewOptions _options;
    private readonly StatGroups _statGroups;
    private readonly FrameStatsOverlay _stats;
    private readonly PlayTimeline _timeline;

    private string _size = "free";
    private double _scale = 1.0;
    private bool _showStats;
    private bool _inputToGame;
    private double _boxWidth;
    private double _boxHeight;
    private readonly AppPoll _focusPoll;
    private int _version;
    private BuildContext? _built;
    private EditorCommandRegistry? _registry;

    public int Version => _version;

    /// <summary>Whether the Play App currently holds native window input focus.</summary>
    public bool InputToGame => _inputToGame;

    public GameViewPanel(GameViewOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _statGroups = options.Stats ?? new StatGroups();
        _stats = new FrameStatsOverlay(options.Play.Game, "game.stats", _statGroups, Bump);
        _timeline = new PlayTimeline(options.Play, options.Surface, RunCommand, Bump);
        _focusPoll = options.Play.Main.Poll("game_view.poll_focus", FocusPollMs, ReadInputFocusAsync, ApplyInputFocus);
        options.Play.OnEntered(Bump);
        options.Play.OnLeft(() =>
        {
            _inputToGame = false;
            Bump();
        });
    }

    /// <summary>
    /// Computes the Play App Window pixel size and logical picture size for a logical <paramref name="boxWidth"/> ×
    /// <paramref name="boxHeight"/> area at display scale <paramref name="dpr"/>.
    /// </summary>
    public static GameFitResult Fit(string size, double scale, double boxWidth, double boxHeight, double dpr)
    {
        ArgumentException.ThrowIfNullOrEmpty(size);
        var xIdx = size.IndexOf('x', StringComparison.Ordinal);
        if (xIdx > 0)
        {
            var fw = int.Parse(size[..xIdx], CultureInfo.InvariantCulture);
            var fh = int.Parse(size[(xIdx + 1)..], CultureInfo.InvariantCulture);
            return new GameFitResult(fw, fh, (fw * scale) / dpr, (fh * scale) / dpr);
        }

        var w = boxWidth;
        var h = boxHeight;
        var cIdx = size.IndexOf(':', StringComparison.Ordinal);
        if (cIdx > 0)
        {
            var a = double.Parse(size[..cIdx], CultureInfo.InvariantCulture);
            var b = double.Parse(size[(cIdx + 1)..], CultureInfo.InvariantCulture);
            w = Math.Min(boxWidth, (boxHeight * a) / b);
            h = (w * b) / a;
        }

        var winW = (int)Math.Floor((w * dpr) / scale);
        var winH = (int)Math.Floor((h * dpr) / scale);
        return new GameFitResult(winW, winH, (winW * scale) / dpr, (winH * scale) / dpr);
    }

    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!_options.Play.Playing) return BuildEmpty(ctx);

        var t = ctx.Tokens;
        var m = ctx.Messages;
        _built = ctx;
        var fitted = CurrentFit();

        var game = new UiNode
        {
            Key = "game",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexBasis = 0.0,
                MinWidth = 0.0,
                MinHeight = 0.0,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Overflow = OverflowMode.Clip,
            },
            Children =
            [
                new UiNode
                {
                    Key = "game-picture",
                    Role = UiRole.Image,
                    Name = m.Get(I18nKeys.PanelsGame),
                    Focusable = true,
                    DefaultFocus = true,
                    Image = new UiImage(UiImageSource.FromWindowTexture(_options.Play.Game.Id, "main"), UiImageFit.Cover),
                    Style = new UiStyle
                    {
                        Position = PositionMode.Relative,
                        Width = fitted.PictureWidth,
                        Height = fitted.PictureHeight,
                        FlexShrink = 0.0,
                        Radius = t.Size.Island.Radius,
                        Overflow = OverflowMode.Clip,
                        Outline = ViewportPanel.PlayEdge(t, _options.Play.ShownState),
                    },
                    OnPointerDown = _ => HandInput(),
                    OnKeyDown = e =>
                    {
                        if (_inputToGame && e.Code == "F1" && e.Modifiers.HasFlag(InputModifier.Shift))
                        {
                            e.Stop();
                            ReleaseInput();
                        }
                    },
                },
                new UiNode
                {
                    Key = "top-left",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = FrameStatsOverlay.ChromeInset,
                        Top = FrameStatsOverlay.ChromeInset,
                    },
                    Children =
                    [
                        EditorControls.ChromeGroup(t, "game-size", m.Get(I18nKeys.ViewportGameGroup),
                        [
                            EditorControls.ChromeButton(t, new ChromeButtonSpec(
                                Key: "size",
                                Label: SizeLabel(m, _size),
                                Chevron: true,
                                Tooltip: ctx.CommandTooltip("game.size") with { Title = m.Get(I18nKeys.ViewportGameSize) },
                                OnClick: () => RunCommand("game.size"))),
                            EditorControls.ChromeButton(t, new ChromeButtonSpec(
                                Key: "scale",
                                Label: m.Format(I18nKeys.ViewportGameRatio, ("ratio", FormatScale(_scale))),
                                Chevron: true,
                                Tooltip: ctx.CommandTooltip("game.scale") with { Title = m.Get(I18nKeys.ViewportGameScale) },
                                OnClick: () => RunCommand("game.scale"))),
                        ]),
                    ],
                },
                new UiNode
                {
                    Key = "top-right",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Right = FrameStatsOverlay.ChromeInset,
                        Top = FrameStatsOverlay.ChromeInset,
                    },
                    Children =
                    [
                        EditorControls.ChromeGroup(t, "game-display", m.Get(I18nKeys.ViewportGroupDisplay),
                        [
                            EditorControls.ChromeButton(t, new ChromeButtonSpec(
                                Key: "stats",
                                Label: m.Get(I18nKeys.ViewportGameStats),
                                On: _showStats,
                                Tooltip: ctx.CommandTooltip("game.toggle-stats"),
                                OnClick: () => RunCommand("game.toggle-stats"))),
                        ]),
                    ],
                },
                .. _stats.BuildPlaced(
                    t,
                    m,
                    fitted.PictureHeight < ShortStatsHeight,
                    FrameStatsOverlay.ChromeInset + t.Size.Toolbar + FrameStatsOverlay.ChromeInset,
                    FrameStatsOverlay.ChromeInset,
                    Math.Min(fitted.PictureWidth, _boxWidth),
                    Math.Min(fitted.PictureHeight, _boxHeight)),
            ],
        };
        return new UiNode
        {
            Key = "game-and-timeline",
            Style = new UiStyle { FlexDirection = FlexDirection.Column, FlexGrow = 1.0, FlexBasis = 0.0, MinWidth = 0.0, MinHeight = 0.0 },
            Children = [game, _timeline.Build(ctx)],
        };
    }

    /// <summary>Displays the <c>Shift+F1 to release</c> hint in the tab strip while the game holds input.</summary>
    public IReadOnlyList<UiNode>? Actions(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!_inputToGame) return [];
        return
        [
            new UiNode
            {
                Key = "release",
                Text = new UiText(ctx.Messages.Get(I18nKeys.ViewportGameRelease), EditorControls.TextStyleOf(ctx.Tokens.Type.Caption)),
                Style = new UiStyle
                {
                    Color = ctx.Tokens.Color.Text.Tertiary,
                    Padding = new Edges(0.0, 8.0, 0.0, 0.0),
                },
            },
        ];
    }

    /// <summary>Clears held input focus when a new Project opens.</summary>
    public Task OpenedAsync()
    {
        if (_inputToGame)
        {
            _inputToGame = false;
            Bump();
        }
        return Task.CompletedTask;
    }

    /// <summary>Releases native input focus back to the Editor host.</summary>
    public void ReleaseInput()
    {
        if (!_inputToGame) return;
        _inputToGame = false;
        Bump();
        EditorAsync.Track(ReleaseFocusAsync(), "game_view.release_focus");
    }

    /// <summary>Tracks panel size, stops the Play App's <c>main</c> Window while the panel is hidden, syncs its size and screen layout, updates frame stats, and polls input release.</summary>
    public void Frame(PanelFrame frame)
    {
        var now = frame.Now;
        _options.Play.GameViewSeen = frame.Visible;
        _timeline.Frame();
        if (!_options.Play.Playing)
        {
            _stats.Hide();
            if (_inputToGame)
            {
                _inputToGame = false;
                Bump();
            }
            return;
        }

        var area = _options.Surface()?.Tree.FindKey("game");
        if (area is not null && (area.Rect.Width != _boxWidth || area.Rect.Height != _boxHeight))
        {
            _boxWidth = area.Rect.Width;
            _boxHeight = area.Rect.Height;
            Bump();
        }

        var window = _options.Play.Game.LeaseWindow(PanelIds.Game, "main");
        window.Enable(frame.Visible);

        var fitted = CurrentFit();
        if (area is not null && fitted.WindowWidth > 0 && fitted.WindowHeight > 0)
            window.Size(fitted.WindowWidth, fitted.WindowHeight);

        if (_built is { } b)
        {
            var ratio = (_options.Surface()?.Tree.Scale ?? 1.0) / _scale;
            var (top, right, bottom, left) = ScreenInsets(b.Tokens.Size.Toolbar, fitted);
            window.Screen(ratio, top, right, bottom, left);
            _stats.Frame(now, _showStats && frame.Visible);
        }

        if (_inputToGame) _focusPoll.Tick(now);
    }

    private (double Top, double Right, double Bottom, double Left) ScreenInsets(double toolbar, GameFitResult fitted)
    {
        var hasBox = _boxWidth > 0.0 && _boxHeight > 0.0;
        var cropX = hasBox ? (fitted.PictureWidth - _boxWidth) * 0.5 : 0.0;
        var cropY = hasBox ? (fitted.PictureHeight - _boxHeight) * 0.5 : 0.0;
        var side = Math.Max(FrameStatsOverlay.ChromeInset, cropX + FrameStatsOverlay.ChromeInset);
        var top = Math.Max(FrameStatsOverlay.ChromeInset, cropY + FrameStatsOverlay.ChromeInset + toolbar + FrameStatsOverlay.ChromeInset);
        var bottom = Math.Max(FrameStatsOverlay.ChromeInset, cropY + FrameStatsOverlay.ChromeInset);
        return (top, side, bottom, side);
    }

    /// <summary>Returns the <c>editor.state.gameView</c> snapshot.</summary>
    public EditorGameViewState State() => new(_size, _scale, _showStats);

    /// <inheritdoc />
    public void State(JsonObject state) => state["gameView"] = State().ToJson();

    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _registry = commands;

        commands.Register(new EditorCommand(
            "game.size",
            m => m.Get(I18nKeys.ViewportGameSetSize),
            (_, args) =>
            {
                var obj = (JsonObject)args!;
                if (JsonNodeHelpers.TryGetString(obj["size"], out var s))
                {
                    _size = s;
                    Bump();
                }
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["size"] = JsonSchemaValidator.EnumSchema([.. Sizes]),
                },
                required: ["size"]),
            Ask = async ctx =>
            {
                var items = Sizes.Select(id => new QuickPickItem<JsonNode>(
                    id,
                    new JsonObject { ["size"] = id },
                    m => SizeLabel(m, id))).ToArray();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonNode>(
                    m => m.Get(I18nKeys.ViewportGameSearchSizes),
                    items,
                    ActiveId: _size));
                return (picked, value);
            },
        });

        commands.Register(new EditorCommand(
            "game.toggle-stats",
            m => m.Get(I18nKeys.ViewportShowStats),
            (_, args) =>
            {
                _showStats = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["visible"], out var v)
                    ? v
                    : !_showStats;
                if (_showStats && !StatGroups.All.Any(_statGroups.Has)) _statGroups.Set(StatGroups.Unit, true);
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["visible"] = JsonSchemaValidator.BoolSchema(),
            }),
            Checked = _ => _showStats,
        });

        commands.Register(new EditorCommand(
            "game.dev-console",
            m => m.Get(I18nKeys.ViewportDevConsole),
            async (_, _) =>
            {
                await DevConsoleLoan.OpenAsync(_options.Play.Main, _options.Play.Game, "main");
                return null;
            })
        {
            Enabled = _ => _options.Play.Playing ? null : static m => m.Get(I18nKeys.CommandsAvailableWhilePlaying),
        });

        commands.Register(new EditorCommand(
            "game.scale",
            m => m.Get(I18nKeys.ViewportGameSetScale),
            (_, args) =>
            {
                var obj = (JsonObject)args!;
                if (JsonNodeHelpers.TryGetDouble(obj["scale"], out var sc))
                {
                    _scale = sc;
                    Bump();
                }
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["scale"] = new JsonObject { ["enum"] = new JsonArray(0.5, 1.0, 2.0) },
                },
                required: ["scale"]),
            Ask = async ctx =>
            {
                var items = Scales.Select(ratio => new QuickPickItem<JsonNode>(
                    FormatScale(ratio),
                    new JsonObject { ["scale"] = ratio },
                    m => m.Format(I18nKeys.ViewportGameRatio, ("ratio", FormatScale(ratio))))).ToArray();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonNode>(
                    m => m.Get(I18nKeys.ViewportGameSearchScales),
                    items,
                    ActiveId: FormatScale(_scale)));
                return (picked, value);
            },
        });
    }

    private GameFitResult CurrentFit() =>
        Fit(_size, _scale, _boxWidth, _boxHeight, _options.Surface()?.Tree.Scale ?? 1.0);

    private UiNode BuildEmpty(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var m = ctx.Messages;
        var tooltip = ctx.CommandTooltip("play.toggle");
        var btnChildren = new List<UiNode>(3)
        {
            EditorControls.IconNode("icon", IconName.Play, t.Size.Icon),
            new() { Key = "label", Text = new UiText(tooltip.Title, EditorControls.TextStyleOf(t.Type.BodyStrong)) },
        };
        if (tooltip.Shortcut is { } sc)
            btnChildren.Add(new UiNode { Key = "keys", Text = new UiText(sc, EditorControls.TextStyleOf(t.Type.Caption)) });

        var playBtn = new UiNode
        {
            Key = "play",
            Role = UiRole.Button,
            Name = tooltip.Title,
            Tooltip = tooltip,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 6.0,
                Height = 24.0,
                Padding = Edges.Symmetric(0.0, 12.0),
                Radius = t.Radius.Sm,
                Background = t.Color.Accent.Solid,
                Color = t.Color.Text.OnAccent,
            },
            Children = btnChildren,
            OnClick = _ => RunCommand("play.toggle"),
        };
        return EditorControls.EmptyState(ctx, "game", m.Get(I18nKeys.ViewportGameNotPlaying), actions: [playBtn]);
    }

    private void HandInput()
    {
        var s = _options.Surface();
        var picture = s?.Tree.FindKey("game-picture");
        if (s is null || picture is null || _inputToGame || !_options.Play.Playing) return;
        var k = s.Tree.Scale;
        var r = picture.Rect;
        var rect = new JsonObject
        {
            ["x"] = r.X * k,
            ["y"] = r.Y * k,
            ["width"] = r.Width * k,
            ["height"] = r.Height * k,
        };
        EditorAsync.Track(RequestFocusAsync(rect), "game_view.request_focus");
    }

    private async Task RequestFocusAsync(JsonObject rect)
    {
        try
        {
            await _options.Play.Main.CallAsync("host.set_input_focus", new JsonObject
            {
                ["appId"] = _options.Play.Game.Id,
                ["window"] = "main",
                ["rect"] = rect,
            });
            _inputToGame = true;
            _focusPoll.Forget();
            Bump();
        }
        catch (Exception ex)
        {
            // A Host without a native window has no input to hand over.
            EditorAsync.ReportIfUnexpected("game_view.request_focus", ex);
        }
    }

    private async Task ReleaseFocusAsync()
    {
        try
        {
            await _options.Play.Main.CallAsync("host.set_input_focus", new JsonObject
            {
                ["appId"] = null,
            });
        }
        catch (Exception ex) { EditorAsync.ReportIfUnexpected("game_view.focus", ex); }
    }

    private async Task<string?> ReadInputFocusAsync()
    {
        var res = await _options.Play.Main.CallAsync("host.window", new JsonObject()) as JsonObject;
        return res?["inputFocus"] is JsonObject f && JsonNodeHelpers.TryGetString(f["appId"], out var id) ? id : null;
    }

    private void ApplyInputFocus(string? appId)
    {
        if (!_inputToGame || string.Equals(appId, _options.Play.Game.Id, StringComparison.Ordinal)) return;
        _inputToGame = false;
        Bump();
    }

    private void RunCommand(string id)
    {
        if (_registry is not null)
            EditorAsync.Track(_registry.RunAsync(id, null, CommandSource.Button, interactive: true), $"cmd:{id}");
    }

    private void Bump()
    {
        _version++;
        _options.Rebuild();
    }

    private static string SizeLabel(MessageCatalog m, string size)
    {
        if (size == "free") return m.Get(I18nKeys.ViewportGameFree);
        var cIdx = size.IndexOf(':', StringComparison.Ordinal);
        if (cIdx > 0)
        {
            return m.Format(I18nKeys.ViewportGameAspect,
                ("width", size[..cIdx]),
                ("height", size[(cIdx + 1)..]));
        }
        var xIdx = size.IndexOf('x', StringComparison.Ordinal);
        if (xIdx > 0)
        {
            return m.Format(I18nKeys.ViewportGameResolution,
                ("width", size[..xIdx]),
                ("height", size[(xIdx + 1)..]));
        }
        return size;
    }

    private static string FormatScale(double scale) =>
        scale.ToString("0.##", CultureInfo.InvariantCulture);
}
