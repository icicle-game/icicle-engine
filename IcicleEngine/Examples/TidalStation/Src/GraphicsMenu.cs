using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Icicle.Core;
using Icicle.Render;
using Icicle.Text;
using Icicle.UI;

[Flags]
public enum Effect
{
    Indirect = 1, Occlusion = 2, Reflections = 4, Shafts = 8, Bloom = 16, Fps = 32,
}

/// <summary>What the visitor has chosen in the menu, and the row that the arrow keys are at.</summary>
[IcicleResource("tide.Choices")]
public partial struct Choices
{
    /// <summary>0 without, 1 over several pictures of full size and 2 over several smaller ones.</summary>
    public int Antialiasing = 1;
    public Effect Effects;
    public int Row;
}

internal sealed class GraphicsMenu : IAsyncDisposable
{
    private static readonly (Effect Flag, string Name, string Hint)[] Rows =
    [
        (Effect.Indirect, "间接光照", "用反弹光照亮室内暗部。"),
        (Effect.Occlusion, "环境光遮蔽", "增加物体接触处和缝隙的阴影。"),
        (Effect.Reflections, "屏幕空间反射", "在湿润路面和金属上反射周围景物。"),
        (Effect.Shafts, "体积光", "显示穿过厂房窗户和水雾的光束。"),
        (Effect.Bloom, "辉光", "让亮部和仪表灯向周围柔和扩散。"),
        (Effect.Fps, "显示帧率", "在屏幕左上角显示实时帧率。"),
    ];
    private static readonly string[] Modes = ["关闭", "时域 TAA", "时域超分"];
    private static readonly string[] ModeHints =
        ["直接显示原始像素，边缘可能出现锯齿。", "融合多帧细节，减少远处细线和植被的闪烁。", "以较低分辨率绘制，再融合多帧放大，更流畅。"];
    private readonly World _world;
    private readonly RenderViews _views;
    private readonly UiRuntime _ui;
    private readonly UiTree _tree;
    private readonly Effect _defaults;
    private readonly SaveStore<JsonObject> _store;
    private readonly HostStorage _storage;
    private static readonly EcsSettings[] ThreadOptions =
    [
        new(), new(ExecutorMode.Single), new(ExecutorMode.Parallel, 2),
        new(ExecutorMode.Parallel, 4), new(ExecutorMode.Parallel, 6), new(ExecutorMode.Parallel, 8),
    ];
    private EcsSettings _threads = new();
    private readonly bool _hasThreads;
    private static int ThreadRow => Rows.Length + 1;
    public string ThreadPreference => _threads.Workers?.ToString() ?? _threads.Mode.ToString().ToLowerInvariant();
    private Task _write = Task.CompletedTask;
    private bool _closing, _dirty, _saveFailed;
    // What the menu shows.
    private Choices _shown;
    private int _antialiasing = -1;
    private long _countedFrom = Stopwatch.GetTimestamp();
    private int _frames, _fps;

    public bool Open { get; private set; }
    public TouchControls Touch { get; }
    public Choices Now
    {
        get => _world.Resource<Choices>();
        private set => _world.SetResource(value);
    }
    public bool Enabled(Effect flag) => (Now.Effects & flag) != 0;

    public GraphicsMenu(World world)
    {
        _world = world;
        _ui = world.Resource<UiRuntime>();
        _views = world.Resource<RenderViews>();
        _tree = new UiTree(Build, 1280, 720);
        Touch = new TouchControls(_tree);
        var baked = world.Resource<AssetStore>().FindSource("Assets/Station.scene")?.Source.IsBaked == true;
        _defaults = Effect.Indirect | Effect.Occlusion | Effect.Reflections | Effect.Shafts | Effect.Bloom;
        if (baked && !OperatingSystem.IsAndroid()) _defaults |= Effect.Fps;
        Now = new Choices { Effects = _defaults };
        _hasThreads = world.Resource<LaunchPolicy>().EcsPreference;
        _storage = world.GetObjectResource(CoreResources.Storage) ?? new MemoryStorage();
        var player = new PlayerStorage(_storage);
        _store = new(player.Settings, "tidal", 1, value => value, node => node!.AsObject());
    }

    public async ValueTask LoadAsync()
    {
        try
        {
            if (_hasThreads) _threads = await EcsSettings.LoadAsync(_storage);
            if ((await _store.LoadAsync("graphics"))?.Data is not { } data) return;
            int aa = data["aa"]!.GetValue<int>();
            int flags = data["effects"]!.GetValue<int>();
            if (aa is >= 0 and <= 2 && flags is >= 0 and <= 63)
                Now = new Choices { Antialiasing = aa, Effects = (Effect)flags };
        }
        catch (Exception) { _saveFailed = true; }
    }

    private async Task WriteAsync(Task previous, JsonObject data)
    {
        await previous;
        try
        {
            await _store.SaveAsync("graphics", data);
            _saveFailed = false;
        }
        catch (Exception) { _saveFailed = true; }
    }

    private void Save()
    {
        if (!_dirty) return;
        _dirty = false;
        _write = WriteAsync(_write, new JsonObject { ["aa"] = Now.Antialiasing, ["effects"] = (int)Now.Effects });
    }

    public async ValueTask DisposeAsync()
    {
        Save();
        await _write;
    }

    private void SelectMode(int mode)
    {
        Now = Now with { Antialiasing = mode, Row = 0 };
        _dirty = true;
    }

    private void Change(int row, int step = 0)
    {
        if (row == ThreadRow)
        {
            Now = Now with { Row = row };
            int index = Array.IndexOf(ThreadOptions, _threads);
            SetThreads(ThreadOptions[(index + (step < 0 ? -1 : 1) + ThreadOptions.Length) % ThreadOptions.Length]);
            return;
        }
        if (row == 0)
        {
            SelectMode((Now.Antialiasing + (step == 0 ? 1 : step) + Modes.Length) % Modes.Length);
            return;
        }
        var flag = Rows[row-1].Flag;
        var effects = Now.Effects;
        Now = Now with { Row = row, Effects = step switch { -1 => effects & ~flag, 1 => effects | flag, _ => effects ^ flag } };
        _dirty = true;
    }

    private void SetThreads(EcsSettings settings)
    {
        _threads = settings;
        _tree.Invalidate();
        _write = SaveThreadsAsync(_write, settings);
    }

    private async Task SaveThreadsAsync(Task previous, EcsSettings settings)
    {
        await previous;
        try { await settings.SaveAsync(_storage); _saveFailed = false; }
        catch (Exception) { _saveFailed = true; }
    }

    private void Reset()
    {
        Now = new Choices { Effects = _defaults, Row = Now.Row };
        if (_hasThreads) SetThreads(new());
        _dirty = true;
    }

    /// <summary>Whether the menu took the input. <paramref name="open"/> is what the World says of it, and changes with it.</summary>
    public bool HandleInput(InputStateStore input, InputFrameStore frame, float dt, ref bool open)
    {
        if (Open != open)
        {
            Open = open;
            _tree.Invalidate();
        }
        bool taken = TakeInput(input, frame, dt);
        open = Open;
        if (!Now.Equals(_shown))
        {
            _shown = Now;
            _tree.Invalidate();
        }
        if (_antialiasing != Now.Antialiasing)
        {
            _antialiasing = Now.Antialiasing;
            _views.SetUpscaling("main", _antialiasing switch
            {
                0 => null, 1 => new("tsr", UpscaleQuality.NativeAA), _ => new("tsr", UpscaleQuality.Quality),
            });
        }
        CountFrames();
        return taken;
    }

    private void CountFrames()
    {
        _frames++;
        double elapsed = Stopwatch.GetElapsedTime(_countedFrom).TotalSeconds;
        if (elapsed < .5) return;
        (_fps, _frames, _countedFrom) = ((int)Math.Round(_frames / elapsed), 0, Stopwatch.GetTimestamp());
        if (!Open && Enabled(Effect.Fps)) _tree.Invalidate();
    }

    private bool TakeInput(InputStateStore input, InputFrameStore frame, float dt)
    {
        if (!Open) Touch.Read(frame, dt);
        bool Press(string code) => input.IsKeyJustPressed(code);
        bool toggle = _closing || Press("F1") || Press("Escape") || (!Open && Touch.Settings);
        if (toggle)
        {
            _closing = false;
            Open = !Open;
            Touch.Cancel();
            Now = Now with { Row = 0 };
            _tree.Invalidate();
            if (!Open) Save();
        }
        bool shown = Open || Touch.Active || Enabled(Effect.Fps);
        var surface = _ui.WindowSurface("main");
        if (shown && surface is null) _ui.SetWindowUi("main", _tree);
        else if (!shown && surface?.Tree == _tree) _ui.RemoveWindowUi("main");
        if (toggle) return true;
        if (Press("KeyG")) Change(1);
        if (Press("F3")) Change(Rows.Length);
        if (!Open)
        {
            Save();
            return false;
        }
        if (Press("KeyR")) Reset();
        if (Press("ArrowDown") || Press("ArrowUp"))
        {
            int count = Rows.Length + (_hasThreads ? 2 : 1);
            Now = Now with { Row = (Now.Row + (Press("ArrowUp") ? -1 : 1) + count) % count };
        }
        if (Press("ArrowLeft")) Change(Now.Row, -1);
        if (Press("ArrowRight")) Change(Now.Row, 1);
        if (Press("Enter") || Press("Space")) Change(Now.Row);
        return true;
    }

    private UiNode FrameRate() => new()
    {
        Key = "fps", PointerEvents = UiPointerEvents.None,
        Style = new UiStyle
        {
            Position = PositionMode.Absolute, Left = DimensionValue.Px(14), Top = DimensionValue.Px(14), Width = DimensionValue.Px(92), Height = DimensionValue.Px(30),
            Background = new UiColor(.035, .076, .102, .86), Color = new UiColor(.93, .97, 1, 1), Radius = 4,
        },
        Text = new UiText($"{_fps} FPS", new TextStyle("mono", 14, 30, 600), Align: TextAlign.Center),
    };

    private UiNode Build(IUiBuildContext context)
    {
        if (!Open)
        {
            var seen = new List<UiNode>();
            if (Touch.Active) seen.Add(Touch.Build());
            if (Enabled(Effect.Fps)) seen.Add(FrameRate());
            return new UiNode { Key = "seen", Children = seen, PointerEvents = UiPointerEvents.None };
        }
        var now = Now;
        var nodes = new List<UiNode>();
        double w = _tree.Width, h = _tree.Height;
        bool mobile = Touch.Active, compact = (mobile || h < 460) && w > h;
        var (width, height) = (mobile, compact) switch
        {
            (true, true) => (540, 304),
            (true, false) => (348, 500),
            (false, true) => (570, 286),
            _ => (456, 552),
        };
        if (_hasThreads) height += 44;
        double scale = Math.Min(mobile ? 1 : 1.6, Math.Min(w / (width+32), h / (height+48)));
        double margin = (w-width*scale)*.5;
        double left = Math.Round(mobile ? margin : Math.Min(w*.045, margin)), top = Math.Round((h-height*scale)*.5);
        var ink = new UiColor(.035, .076, .102, .97);
        var white = new UiColor(.93, .97, 1, 1);
        var muted = new UiColor(.65, .74, .78, 1);
        var accent = new UiColor(.36, .91, .79, 1);
        var track = new UiColor(.13, .19, .22, 1);
        var active = new UiColor(.10, .24, .25, 1);

        void Box(string key, double x, double y, double dx, double dy, UiColor? fill = null,
            string? text = null, double size = 16, UiColor? color = null, double radius = 0,
            Action? click = null, string? name = null, TextAlign align = TextAlign.Center, string font = "ui")
        {
            nodes.Add(new UiNode
            {
                Key = key, Name = name ?? text, Role = click == null ? null : UiRole.Button,
                PointerEvents = click == null ? UiPointerEvents.None : UiPointerEvents.Auto,
                PrimaryButtonOnly = true, OnClick = click == null ? null : _ => click(),
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute, Left = DimensionValue.Px(left + x*scale),
                    Top = DimensionValue.Px(top + y*scale), Width = DimensionValue.Px(dx*scale),
                    Height = DimensionValue.Px(dy*scale), Background = fill, Color = color ?? white, Radius = radius*scale,
                },
                Variants = click == null ? null : new UiVariants
                {
                    Hover = new UiPaintStyle { Background = fill == accent ? white : new UiColor(.17,.33,.35,1) },
                    Press = new UiPaintStyle { Background = muted },
                },
                Text = text == null ? null : new UiText(text, new TextStyle(font, size*scale, dy*scale, 600), Align: align),
            });
        }

        Box("panel", 0, 0, width, height, ink, radius: mobile ? 20 : 14);
        if (mobile)
        {
            Box("title", 24, 8, 128, 40, text: "画面设置", size: 19, align: TextAlign.Start);
            Box("station", width-168, 8, 144, 40, text: "TIDAL STATION  /  07", size: 11, color: accent,
                align: TextAlign.End, font: "mono");
        }
        else if (!compact)
        {
            for (int i = 0; i < 3; i++) Box("bar"+i, 26+i*6, 32-i*4, 3, 6+i*4, accent, radius: 1);
            Box("station", 54, 20, 250, 22, text: "TIDAL STATION   /   07", size: 12, color: accent, align: TextAlign.Start, font: "mono");
            Box("size", width-162, 20, 136, 22, text: $"{w:0} × {h:0}", size: 12, color: muted, align: TextAlign.End, font: "mono");
        }
        if (!mobile)
        {
            Box("title", 24, compact ? 8 : 47, 180, 40, text: "画面设置", size: compact ? 22 : 26, align: TextAlign.Start);
            Box("keys", width-282, compact ? 8 : 47, 258, 40, text: "上下选择   左右调整", size: 13, color: muted, align: TextAlign.End);
        }
        double y = mobile ? 52 : compact ? 49 : 100;
        double col = compact ? width / 2 : width, dy = compact && !mobile ? 43 : 48;
        for (int i = 0; i <= Rows.Length; i++)
        {
            int index = i;
            double x = compact ? (i / 4)*col : 0, yy = y + (compact ? i%4 : i)*dy;
            bool focused = i == now.Row;
            string title = i == 0 ? "抗锯齿" : Rows[i-1].Name;
            Box("row"+i, x+12, yy, col-24, dy-3, focused ? active : null, radius: 6, click: () => Change(index), name: title);
            if (focused) Box("mark", x+12, yy+9, 3, dy-21, accent, radius: 1);
            Box("name"+i, x+24, yy, 160, dy-3, text: title, size: mobile ? 14 : 16, color: focused ? accent : white, align: TextAlign.Start);
            if (i == 0)
            {
                double cell = mobile ? 54 : compact ? 57 : 76;
                for (int j = 0; j < Modes.Length; j++)
                {
                    int mode = j;
                    bool selected = now.Antialiasing == j;
                    Box("aa"+j, col-20-cell*(3-j), yy+(dy-33)/2, cell-3, 30, selected ? accent : track,
                        (compact || mobile) && mode == 2 ? "超分" : Modes[j], mobile ? 13 : 14, selected ? ink : white, mobile ? 9 : 4, () => SelectMode(mode));
                }
                continue;
            }
            bool on = Enabled(Rows[i-1].Flag);
            if (!mobile) Box("state"+i, x+col-112, yy, 38, dy-3, text: on ? "开启" : "关闭", size: 13, color: on ? accent : muted);
            Box("switch"+i, x+col-64, yy+(dy-25)/2, 40, 22, on ? accent : track, radius: 11);
            Box("knob"+i, x+col-(on ? 43 : 61), yy+(dy-19)/2, 16, 16, on ? ink : muted, radius: 8);
        }

        if (_hasThreads)
        {
            bool focused = now.Row == ThreadRow;
            double yThread = y + (compact ? 4 : Rows.Length + 1)*dy;
            string label = _threads.Mode switch
            {
                ExecutorMode.Single => "单线程",
                ExecutorMode.Parallel => $"{_threads.Workers} 个工作线程",
                _ => "自动",
            };
            Box("threads", 12, yThread, width-24, 40, focused ? active : track, radius: 8,
                click: () => Change(ThreadRow), name: "ECS 线程");
            Box("threadsName", 24, yThread, width-162, 40, text: "ECS 线程 · 重启生效", size: 14,
                color: focused ? accent : white, align: TextAlign.Start);
            Box("threadsValue", width-158, yThread, 134, 40, text: label+"   ›", size: 14, color: accent, align: TextAlign.End);
        }
        if (!compact)
        {
            string hint = now.Row == ThreadRow ? "发布版下次启动时应用，启动参数和配置文件优先。" :
                now.Row == 0 ? ModeHints[now.Antialiasing] : Rows[now.Row-1].Hint;
            if (!mobile && now.Row > 0 && now.Row < ThreadRow)
                hint += Rows[now.Row-1].Flag switch { Effect.Indirect => "   G", Effect.Fps => "   F3", _ => "" };
            Box("hint", 24, height-116, width-48, 36, text: _saveFailed ? "设置暂时无法保存" : hint,
                size: mobile ? 12 : 14, color: muted, align: TextAlign.Start);
            Box("rule", 24, height-76, width-48, 1, track);
        }
        Box("reset", 22, height-58, mobile ? 112 : 142, 38, track, mobile ? "恢复默认" : "恢复默认   R", 15, white, mobile ? 19 : 6, Reset);
        Box("close", width-190, height-58, 168, 38, accent, mobile ? "返回游戏" : "返回游戏   Esc", 15, ink, mobile ? 19 : 6, () => _closing = true);
        return new UiNode { Key = "graphics", Children = nodes };
    }
}
