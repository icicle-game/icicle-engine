using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.AnimGraph;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Editor.Themes;
using Icicle.Editor.Timeline;
using Icicle.Editor.Undo;
using Icicle.Net;
using Icicle.Editor.Vfx;
using Icicle.Gpu;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using Xunit;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

/// <summary>Shared lightweight mocks for core panel unit tests.</summary>
internal static class CorePanelTestHarness
{
    internal sealed class StubMenuController : IMenuController
    {
        public List<IReadOnlyList<MenuEntry>> OpenedContexts { get; } = [];
        public MenuSpec? LastMenu { get; private set; }
        public string? Popup => LastMenu is null ? null : "menu";
        public void Open(MenuSpec spec) => LastMenu = spec;
        public void Close() => LastMenu = null;
        public void Context(IReadOnlyList<MenuEntry> entries, double x, double y, bool keyboard = false) =>
            OpenedContexts.Add(entries);
        public MenuButtonHandlers Button(Func<IReadOnlyList<MenuEntry>> entries) =>
            new(_ => OpenedContexts.Add(entries()), _ => { }, _ => { }, _ => { });
        public void Frame() { }
        public IReadOnlyList<UiNode> Nodes(BuildContext ctx) => [];
    }

    internal sealed class MemoryLayoutStore : ILayoutStore
    {
        public string? Text { get; set; }
        public Task<string?> ReadAsync() => Task.FromResult(Text);
        public Task WriteAsync(string text)
        {
            Text = text;
            return Task.CompletedTask;
        }
    }

    internal sealed class MemoryPreferences : IUserPreferenceStore
    {
        public Dictionary<(PreferenceFile File, string Table, string Key), JsonNode?> Written { get; } = [];
        public JsonObject Settings { get; set; } = new();
        public Task<JsonObject> ReadSettingsAsync(PreferenceFile file = PreferenceFile.Settings) =>
            Task.FromResult((JsonObject)Settings.DeepClone());
        public Task<bool> WriteSettingAsync(string table, string key, JsonNode? value, PreferenceFile file = PreferenceFile.Settings)
        {
            Written[(file, table, key)] = value?.DeepClone();
            if (Settings[table] is not JsonObject tbl)
            {
                tbl = new JsonObject();
                Settings[table] = tbl;
            }
            if (value is null) tbl.Remove(key);
            else tbl[key] = value.DeepClone();
            return Task.FromResult(true);
        }
        public Task WriteSettingsAsync(JsonObject doc, PreferenceFile file)
        {
            Settings = (JsonObject)doc.DeepClone();
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<UserThemeFile>> ListThemesAsync() => Task.FromResult<IReadOnlyList<UserThemeFile>>([]);
        public Task<string> WriteThemeAsync(string id, string text) => Task.FromResult(id);
        public Task DeleteThemeAsync(string id) => Task.CompletedTask;
    }

    internal sealed class StubFeed : IStatusFeedSnapshot
    {
        public int Errors { get; set; }
        public int Warnings { get; set; }
        public string? Problem { get; set; }
        public JobProgress? Jobs { get; set; }
        public double? Fps { get; set; } = 60.0;
        public GpuStatusInfo? Gpu { get; set; }
        public ActiveUpscalerInfo? Upscaler { get; set; }
        public WindowUpscalingInfo? Upscaling { get; set; }
        public string? MissingUpscaler { get; set; }
    }

    /// <summary>
    /// The Schemas the engine's own methods declare: a call the real App or Host would reject is rejected by a fake
    /// too, and a fake answers what the method says it answers.
    /// </summary>
    internal static class EngineSchemas
    {
        private static readonly Lazy<Dictionary<string, (JsonObject Params, JsonObject Result, InspectionEffect Effect)>> Declared = new(static () =>
        {
            return App.Assemble([InspectionPlugin.Instance, .. RealAppRig.EngineModules, UiPlugin.Plugin, PluginRef.From(NetPlugin.Instance), DevConsolePlugin.Instance]).Registry
                .GetEntries(InspectionMethodDefinition.Kind)
                .Select(static e => (e.Id, e.Value.ParamsSchema, e.Value.ResultSchema, e.Value.Effect))
                .Concat(Host(static (_, _) => null).Select(static m => (m.Id, m.ParamsSchema, m.ResultSchema, m.Effect)))
                .ToDictionary(static m => m.Id, static m => (m.ParamsSchema, m.ResultSchema, m.Effect), StringComparer.Ordinal);
        });

        /// <summary>The methods of a Host that can do everything, answered by <paramref name="answer"/>.</summary>
        public static IReadOnlyList<HostMethodDefinition> Host(Func<string, JsonObject, JsonNode?> answer)
        {
            Func<JsonFields, ValueTask<JsonNode?>> can = static _ => default;
            return [.. HostMethods.Create(new HostHandlers
            {
                Apps = can, Project = can, OpenProject = can, CloseProject = can, CreateApp = can, DisposeApp = can, RebuildApp = can, ContinueApp = can, Plugins = can, SetPlugins = can,
                Window = can, WindowControl = can, SetInputFocus = can, ImportFiles = can, Reveal = can, OpenCode = can, PickFiles = can,
            }).Select(m => new HostMethodDefinition(m.Id, m.Summary, m.Effect, m.ParamsSchema, m.ResultSchema, p => ValueTask.FromResult(answer(m.Id, new JsonObject(p.Names.Select(name => KeyValuePair.Create(name, p.Json(name)?.DeepClone())))))))];
        }

        public static void Check(string method, JsonObject? parameters)
        {
            if (Declared.Value.TryGetValue(method, out var schemas) &&
                JsonSchemaValidator.Validate(parameters ?? new JsonObject(), schemas.Params) is { } mismatch)
                throw IcicleError.InvalidParams(mismatch.Path, $"{mismatch.Message} ({method})");
        }

        public static InspectionEffect Effect(string method) => Declared.Value[method].Effect;

        /// <summary>What is wrong with <paramref name="answer"/> as a result of <paramref name="method"/>, if anything.</summary>
        public static string? Mismatch(string method, JsonNode? answer) =>
            JsonSchemaValidator.Validate(answer, Declared.Value[method].Result) is { } mismatch
                ? $"{method} never answers {JsonUtil.ToCompactJson(answer)}: {mismatch.Path} {mismatch.Message}"
                : null;
    }

    /// <summary>
    /// An App of which only what it draws, measures or asks its Host matters. <see cref="Handler"/> answers an empty object
    /// where it has nothing to say, and nothing the engine would not answer.
    /// </summary>
    internal sealed class RecordingRpc
    {
        public List<(string App, string Method, JsonObject? Params)> Calls { get; } = [];
        public List<string> Rejected { get; } = [];
        public Func<string, string, JsonObject?, Task<JsonNode?>> Handler { get; set; } =
            static (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject());

        public ProtocolSend Connect(string appId) => async (rawRequest, _) =>
        {
            var req = JsonNode.Parse(rawRequest)!.AsObject();
            var id = req["id"]?.DeepClone();
            var method = req["method"]!.GetValue<string>();
            var parameters = req["params"] as JsonObject;
            Calls.Add((appId, method, parameters is null ? null : (JsonObject)parameters.DeepClone()));
            try
            {
                try
                {
                    EngineSchemas.Check(method, parameters);
                }
                catch (IcicleError refused)
                {
                    lock (Rejected) Rejected.Add(refused.Message);
                    throw;
                }
                var result = await Handler(appId, method, parameters);
                if (result is JsonObject { Count: 0 } && EngineSchemas.Mismatch(method, null) is null) result = null;
                if (EngineSchemas.Mismatch(method, result) is { } impossible) throw new InvalidOperationException(impossible);
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = result?.DeepClone(),
                }.ToJsonString();
            }
            catch (IcicleError err)
            {
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject
                    {
                        ["code"] = err.JsonRpcCode,
                        ["message"] = err.Message,
                        ["data"] = new JsonObject { ["kind"] = err.Code },
                    },
                }.ToJsonString();
            }
            catch (Exception ex)
            {
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32000,
                        ["message"] = ex.Message,
                    },
                }.ToJsonString();
            }
        };
    }

    /// <summary>A Play session over <paramref name="main"/> and <paramref name="game"/>, stopped.</summary>
    internal static PlaySession Play(AppSession main, AppSession game) => new PlayDriver(main, game).Session;

    /// <summary>Starts and stops Play through <c>play.toggle</c>, like the Editor, then runs the frame that tells the panels.</summary>
    internal sealed class PlayDriver
    {
        private readonly EditorCommandRegistry _registry;
        private readonly Func<UiSurface?>? _surface;

        public PlayDriver(AppSession main, AppSession game, Func<UiSurface?>? surface = null, params IReadOnlyList<AppSession> others)
        {
            _surface = surface;
            Session = new PlaySession(new PlaySessionOptions(
                main,
                game,
                others,
                Save: (_, key, value, _) =>
                {
                    Saved.Add($"{key} = {value}");
                    return Task.FromResult(true);
                },
                Changed: static () => { },
                Leaving: static () => Task.CompletedTask,
                Toast: Toasts.Add,
                Surface: surface));
            var selection = new SelectionModel();
            var services = new StubServices(selection, (_, m, p) => main.CallAsync(m, p));
            _registry = new EditorCommandRegistry(() => services, () => main.Undo);
            Session.Register(_registry);
        }

        public PlaySession Session { get; }

        public List<EditorToast> Toasts { get; } = [];

        /// <summary>What it has written into the settings.</summary>
        public List<string> Saved { get; } = [];

        public void Register(GameViewPanel panel) => panel.Register(_registry);

        public Task<CommandOutcome> RunAsync(string id, JsonObject? args = null) => _registry.RunAsync(id, args, CommandSource.Protocol);

        public async Task ToggleAsync(double now = 0.0)
        {
            var outcome = await _registry.RunAsync("play.toggle", null, CommandSource.Protocol);
            Assert.True(outcome.Ok, outcome.Message);
            // The tree may be built again before the frame that tells the panels.
            if (_surface?.Invoke() is { } shown) BuildTwoFrames(shown.Tree);
            Session.Frame(now);
        }
    }

    internal sealed class StubServices(
        ISelectionStore selection,
        Func<string, string, JsonObject?, Task<JsonNode?>> call) : IEditorServices
    {
        public List<Func<MessageCatalog, string>> Receipts { get; private init; } = [];
        public IReadOnlyList<string> Statuses => [.. Receipts.Select(static r => r(MessageCatalog.EnUs))];
        public List<EditorToast> Toasts { get; private init; } = [];
        public Func<InputBoxSpec, string?>? OnInputBox { get; set; }
        public Func<object, (bool Picked, object? Value)>? OnQuickPick { get; set; }

        public ISelectionStore Selection => selection;
        public string World { get; private init; } = "default";

        /// <summary>The same services for a command that starts while the Editor shows <paramref name="app"/>.</summary>
        public StubServices For(string app) => new(selection, call)
        {
            World = app, Receipts = Receipts, Toasts = Toasts, OnInputBox = OnInputBox, OnQuickPick = OnQuickPick,
        };

        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            call(appId, method, parameters);
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec)
        {
            if (OnQuickPick is not null)
            {
                var (ok, val) = OnQuickPick(spec);
                return Task.FromResult((ok, (T?)val));
            }
            return Task.FromResult((false, default(T)));
        }
        public Task<string?> InputBoxAsync(InputBoxSpec spec) =>
            Task.FromResult(OnInputBox?.Invoke(spec));
        public void Status(Func<MessageCatalog, string> receipt) => Receipts.Add(receipt);
        public void Toast(EditorToast toast) => Toasts.Add(toast);
    }

    internal static DesignTokens DefaultTokens() =>
        DesignTokens.Resolve(UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!, Density.Default);

    internal static (UiTree Tree, UiSurface Surface) CreateMemoizedSurface(
        IEditorPanel panel,
        string panelId,
        double width = 960,
        double height = 600,
        DesignTokens? tokens = null,
        MessageCatalog? messages = null)
    {
        var t = tokens ?? DefaultTokens();
        var m = messages ?? MessageCatalog.EnUs;
        var tree = new UiTree(
            ui =>
            {
                var ctx = new BuildContext(t, m, id => new UiTooltip(id), ui);
                var body = ui.Memo($"panel:{panelId}", [t, m, panel.Version], () => panel.Build(ctx));
                var actions = panel.Actions(ctx) ?? [];
                return new UiNode
                {
                    Key = "root",
                    Style = new UiStyle { Width = DimensionValue.Percent(100.0), Height = DimensionValue.Percent(100.0), FlexDirection = FlexDirection.Column },
                    Children = [body, .. actions],
                };
            },
            width: width,
            height: height);
        tree.CheckBoundaries = true;
        return (tree, new UiSurface(tree));
    }

    internal static void BuildTwoFrames(UiTree tree)
    {
        for (var i = 0; i < 2; i++)
        {
            tree.Invalidate();
            tree.Build();
            tree.Layout();
        }
    }

    /// <summary>Encodes an 8-bit RGBA PNG with optional scanline filter byte per row (0=None, 1=Sub, 2=Up, 3=Average, 4=Paeth).</summary>
    internal static byte[] EncodeRgbaPng(int width, int height, byte[] rgba, byte filter = 0)
    {
        var stride = width * 4;
        var raw = new byte[height * (1 + stride)];
        for (var y = 0; y < height; y++)
        {
            var rowOff = y * (1 + stride);
            raw[rowOff] = filter;
            for (var x = 0; x < stride; x++)
            {
                var cur = rgba[y * stride + x];
                var a = x >= 4 ? rgba[y * stride + x - 4] : (byte)0;
                var b = y > 0 ? rgba[(y - 1) * stride + x] : (byte)0;
                var c = x >= 4 && y > 0 ? rgba[(y - 1) * stride + x - 4] : (byte)0;
                raw[rowOff + 1 + x] = filter switch
                {
                    1 => unchecked((byte)(cur - a)),
                    2 => unchecked((byte)(cur - b)),
                    3 => unchecked((byte)(cur - ((a + b) >> 1))),
                    4 => unchecked((byte)(cur - Paeth(a, b, c))),
                    _ => cur,
                };
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            compressed = ms.ToArray();
        }

        using var outMs = new MemoryStream();
        outMs.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        WriteBe32(ihdr, 0, (uint)width);
        WriteBe32(ihdr, 4, (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(outMs, "IHDR", ihdr);
        WriteChunk(outMs, "IDAT", compressed);
        WriteChunk(outMs, "IEND", []);
        return outMs.ToArray();
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void WriteBe32(byte[] buf, int offset, uint val)
    {
        buf[offset] = (byte)(val >> 24);
        buf[offset + 1] = (byte)(val >> 16);
        buf[offset + 2] = (byte)(val >> 8);
        buf[offset + 3] = (byte)val;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBe32(len, 0, (uint)data.Length);
        s.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        var crc = new byte[4];
        WriteBe32(crc, 0, 0);
        s.Write(crc);
    }
}

public sealed class AssetsPanelTests
{
    private const string Wood = "id = \"a1b2c3d4e5\"\nshadingModel = \"icicle.pbr@2\"\n";

    [Theory]
    [InlineData("Src/player-controller", "PlayerController")]
    [InlineData("class", "Class")]
    [InlineData("transform", "TransformComponent")]
    [InlineData("game", "GameComponent")]
    [InlineData("_", "Script")]
    public void ANewScriptNamesItsComponentAfterItsFile(string stem, string name)
    {
        var text = ScriptTemplate.Generate(stem);
        Assert.Contains($"[IcicleComponent(\"game.{name}\")]", text);
        Assert.Contains($"public partial struct {name}\n", text);
    }

    [Fact]
    public async Task AssetCatalogueResolvesKindsLongestClaimIdsDisambiguationAndEntries()
    {
        await using var rig = new RealAppRig(new Dictionary<string, string>
        {
            ["assets/scenes/main.scene"] = "format = \"icicle.scene@1\"\n",
            ["assets/materials/wood.material"] = Wood,
            ["assets/materials/sub/wood.material"] = "shadingModel = \"icicle.pbr@2\"\n",
            ["assets/textures/wood.png"] = "",
            ["assets/textures/wood.jpg"] = "",
            ["assets/models/hero.glb"] = "",
            ["scripts/mover.cs"] = "",
        });
        await rig.StartAsync();
        var catalogue = rig.Assets;

        Assert.Equal("icicle.scene", catalogue.KindOf("assets/scenes/main.scene"));
        Assert.Equal("icicle.texture", catalogue.KindOf("assets/textures/wood.png"));
        Assert.Equal("icicle.gltf", catalogue.KindOf("assets/models/hero.glb"));
        Assert.Equal("icicle.script", catalogue.KindOf("scripts/mover.cs"));

        // AssetId ref and reverse lookup
        var woodRef = catalogue.RefOf("icicle.material", "assets/materials/wood.material");
        Assert.Equal("icicle.material:a1b2c3d4e5", woodRef);
        Assert.Equal("assets/materials/wood.material", catalogue.PathOf(woodRef));
        Assert.Equal("a1b2c3d4e5", catalogue.IdOf("assets/materials/wood.material"));

        // Same-kind duplicate stem disambiguation keeps extension within the same folder
        Assert.Equal("wood.png", catalogue.NameOf("assets/textures/wood.png"));
        Assert.Equal("wood.jpg", catalogue.NameOf("assets/textures/wood.jpg"));
        Assert.Equal("wood", catalogue.NameOf("assets/materials/wood.material"));
        Assert.Equal("main", catalogue.NameOf("assets/scenes/main.scene"));

        // Missing reference reported cleanly
        var missing = catalogue.ShownDetailed("icicle.material:does-not-exist");
        Assert.True(missing.Missing);

        // Text that refers to files by id reads with their names
        Assert.Equal("{\"a\":\"wood\",\"b\":[\"wood › Bark\",\"icicle.material:z9zzzzzzzz\",\"icicle.material:a1b2c3d4e5.material\"]}",
            catalogue.Named("{\"a\":\"icicle.material:a1b2c3d4e5\",\"b\":[\"icicle.mesh:a1b2c3d4e5#mesh/Bark\",\"icicle.material:z9zzzzzzzz\",\"icicle.material:a1b2c3d4e5.material\"]}"));

        // Reference menu contains copy/reveal entries when present
        var present = catalogue.ShownDetailed(woodRef);
        Assert.False(present.Missing);
        Assert.NotEmpty(AssetReferenceMenu.Entries(present, woodRef));

        // Folder listing places folders before files and includes empty made folders
        var msg = MessageCatalog.EnUs;
        var entries = AssetEntries.In(catalogue, msg, "assets", new AssetEntriesOptions(Made: ["assets/empty-dir"]));
        Assert.True(entries.All(e => e.Folder));
        Assert.Contains(entries, e => e.Path == "assets/empty-dir");

        // Recursive text and t: filter
        var filtered = AssetEntries.In(catalogue, msg, "assets", new AssetEntriesOptions(Text: "wood t:texture"));
        Assert.Equal(2, filtered.Count);
        Assert.Contains(filtered, e => e.Path == "assets/textures/wood.png");
        Assert.Contains(filtered, e => e.Path == "assets/textures/wood.jpg");

        // TypesIn returns distinct sorted asset type labels
        Assert.NotEmpty(AssetEntries.TypesIn(catalogue, msg, "assets"));

        // AssetLooks metadata resolution, fallback & token color mapping
        var tokens = CorePanelTestHarness.DefaultTokens();
        var look = AssetLooks.ForKind("icicle.material", new AssetLook("Material", "material", "material"));
        Assert.Equal(IconName.Material, look.Icon);
        Assert.Equal(tokens.Color.AssetType.Material, AssetLooks.ColorOf(look.Hue, tokens));
        Assert.Equal(IconName.File, AssetLooks.ForKind("custom.unknown").Icon);
    }

    [Fact]
    public async Task AssetThumbnailsDecodesPngAndEvictsOnChange()
    {
        var png = CorePanelTestHarness.EncodeRgbaPng(2, 2, [
            255, 0, 0, 255, 0, 255, 0, 255,
            0, 0, 255, 255, 255, 255, 255, 255,
        ]);
        var b64 = Convert.ToBase64String(png);
        var drawn = 0;
        await using var rig = new RealAppRig(new Dictionary<string, string> { ["assets/mat.material"] = Wood });
        rig.Faked["render.thumbnail"] = _ => ++drawn == 1
            ? throw new IcicleError(IcicleErrorCodes.BadState, "still loading")
            : new JsonObject { ["preview"] = new JsonObject { ["base64"] = b64 }, ["pixelHash"] = "h1" };
        await rig.StartAsync();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thumbs = new AssetThumbnails(rig.Main, rig.Assets, () => ready.TrySetResult(), maxTries: 3, retryDelayMs: 0);

        Assert.Null(thumbs.Get("icicle.script", "scripts/a.cs"));
        Assert.Null(thumbs.Get("icicle.material", "assets/mat.material"));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var img = thumbs.Get("icicle.material", "assets/mat.material");
        Assert.NotNull(img);
        Assert.Equal(2, img!.Pixels.Width);
        Assert.Equal(2, img.Pixels.Height);
        Assert.Equal(255, img.Pixels.Pixels[0]);
        Assert.Equal(2, drawn);

        rig.Files.SetText("assets/mat.material", Wood + "\n");
        rig.Files.NotifyChanged("assets/mat.material");
        await rig.UntilAsync(() => thumbs.Get("icicle.material", "assets/mat.material") is null);
        await rig.UntilAsync(() => thumbs.Get("icicle.material", "assets/mat.material") is not null);
        Assert.Equal(3, drawn);

        // App replacement clears cache
        rig.Main.Forget();
        Assert.Null(thumbs.Get("icicle.material", "assets/mat.material"));
    }

    [Fact]
    public async Task AThumbnailThatWaitsForATextureLetsOthersPassAndIsDrawnInTheEnd()
    {
        var b64 = Convert.ToBase64String(CorePanelTestHarness.EncodeRgbaPng(1, 1, [255, 0, 0, 255]));
        var asked = new List<string>();
        await using var rig = new RealAppRig(new Dictionary<string, string> { ["assets/slow.material"] = Wood, ["assets/quick.material"] = Wood.Replace("a1b2c3d4e5", "a1b2c3d4e6", StringComparison.Ordinal) });
        rig.Faked["render.thumbnail"] = request =>
        {
            asked.Add(request["ref"]!.GetValue<string>().Split('/')[1]);
            return asked.Count(static name => name == "slow.material") <= 5 && asked[^1] == "slow.material"
                ? throw new IcicleError("icicle.thumbnail_pending", "A Texture is loading.")
                : new JsonObject { ["preview"] = new JsonObject { ["base64"] = b64 }, ["pixelHash"] = "h1" };
        };
        await rig.StartAsync();
        var thumbs = new AssetThumbnails(rig.Main, rig.Assets, static () => { }, maxTries: 2, retryDelayMs: 20);

        // On the thread of the Editor, where it goes on too.
        rig.Run(() =>
        {
            Assert.Null(thumbs.Get("icicle.material", "assets/slow.material"));
            Assert.Null(thumbs.Get("icicle.material", "assets/quick.material"));
        });
        await rig.UntilAsync(() => thumbs.Get("icicle.material", "assets/slow.material") is not null);
        Assert.Equal((6, 1), (asked.Count(static name => name == "slow.material"), asked.Count(static name => name == "quick.material")));
        Assert.True(asked.IndexOf("quick.material") < 5, string.Join(' ', asked));
    }

    private sealed class FakeGpuTexture(uint width, uint height) : IGpuTexture
    {
        public string Label { get; set; } = "fake-thumb";
        public uint Width { get; } = width;
        public uint Height { get; } = height;
        public uint DepthOrArrayLayers => 1;
        public uint MipLevelCount => 1;
        public uint SampleCount => 1;
        public GpuTextureDimension Dimension => GpuTextureDimension.D2;
        public GpuTextureFormat Format => GpuTextureFormat.Rgba8Unorm;
        public GpuTextureUsage Usage => GpuTextureUsage.TextureBinding;
        public bool Destroyed { get; private set; }
        public bool Disposed { get; private set; }
        public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) => throw new NotSupportedException();
        public void Destroy() => Destroyed = true;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task AssetThumbnailsReusesSharedGpuTextureWithoutPngRpcRoundTrip()
    {
        await using var rig = new RealAppRig(new Dictionary<string, string> { ["assets/tex.png"] = "" });
        await rig.StartAsync();
        var shared = new FakeGpuTexture(64, 64);
        var thumbs = new AssetThumbnails(
            rig.Main,
            rig.Assets,
            () => { },
            sharedTexture: r => r == "icicle.texture:assets/tex.png" ? shared : null);

        var img = thumbs.Get("icicle.texture", "assets/tex.png");
        Assert.NotNull(img);
        Assert.Same(shared, img!.Texture);
        // The picture names the App that has the texture, and does not hold on to a texture that a rebuild destroys.
        Assert.Equal(new UiWindowTextureRef("main", "thumbnail:icicle.texture:assets/tex.png"), img.ToImageSource().WindowTexture);
        Assert.Empty(rig.Sent("render.thumbnail"));
    }

    [Fact]
    public async Task AssetThumbnailsRequestsSkipPngAndConsumesProducedSharedTextureWithoutDecoding()
    {
        const string assetRef = "icicle.material:assets/mat.material";
        var published = new Dictionary<string, IGpuTexture>(StringComparer.Ordinal);
        var rendered = new List<FakeGpuTexture>();
        await using var rig = new RealAppRig(new Dictionary<string, string> { ["assets/mat.material"] = Wood });
        rig.Faked["render.thumbnail"] = _ =>
        {
            var tex = new FakeGpuTexture(128, 128);
            rendered.Add(tex);
            published[$"thumbnail:{assetRef}"] = tex;
            return new JsonObject { ["ref"] = assetRef, ["generation"] = rendered.Count, ["width"] = 128, ["height"] = 128, ["shared"] = true };
        };
        await rig.StartAsync();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thumbs = new AssetThumbnails(
            rig.Main,
            rig.Assets,
            () => ready.TrySetResult(),
            maxTries: 2,
            retryDelayMs: 0,
            sharedTexture: r => published.TryGetValue($"thumbnail:{r}", out var t) ? t : null);

        Assert.Null(thumbs.Get("icicle.material", "assets/mat.material"));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var first = thumbs.Get("icicle.material", "assets/mat.material");
        Assert.NotNull(first);
        Assert.Same(rendered[0], first!.Texture);
        Assert.Empty(first.Pixels.Pixels);
        var asked = Assert.Single(rig.Sent("render.thumbnail"));
        Assert.True(asked["skipPng"]?.GetValue<bool>());
        Assert.False(asked["file"]?.GetValue<bool>());
        Assert.Null(asked["inline"]);

        // Simulate bounded GPU LRU eviction: Get must not return the evicted texture and must re-request.
        ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        published.Clear();
        Assert.Null(thumbs.Get("icicle.material", "assets/mat.material"));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = thumbs.Get("icicle.material", "assets/mat.material");
        Assert.NotNull(second);
        Assert.Same(rendered[1], second!.Texture);
        Assert.Equal(2, rig.Sent("render.thumbnail").Count);
    }

    [Fact]
    public async Task AssetThumbnailsFallsBackToInlinePngWhenSharedTextureRemainsNull()
    {
        const string assetRef = "icicle.material:assets/mat.material";
        var png = CorePanelTestHarness.EncodeRgbaPng(2, 2, [
            10, 20, 30, 255, 40, 50, 60, 255,
            70, 80, 90, 255, 100, 110, 120, 255,
        ]);
        var b64 = Convert.ToBase64String(png);
        await using var rig = new RealAppRig(new Dictionary<string, string> { ["assets/mat.material"] = Wood });
        rig.Faked["render.thumbnail"] = asked => asked["skipPng"]?.GetValue<bool>() == true
            ? new JsonObject { ["ref"] = assetRef, ["width"] = 2, ["height"] = 2, ["shared"] = false }
            : new JsonObject { ["preview"] = new JsonObject { ["base64"] = b64 }, ["pixelHash"] = "fallback1" };
        await rig.StartAsync();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thumbs = new AssetThumbnails(
            rig.Main,
            rig.Assets,
            () => ready.TrySetResult(),
            maxTries: 2,
            retryDelayMs: 0,
            sharedTexture: static _ => null);

        Assert.Null(thumbs.Get("icicle.material", "assets/mat.material"));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var img = thumbs.Get("icicle.material", "assets/mat.material");
        Assert.NotNull(img);
        Assert.Null(img!.Texture);
        Assert.Equal(2, img.Pixels.Width);
        Assert.Equal(10, img.Pixels.Pixels[0]);
        var requests = rig.Sent("render.thumbnail");
        Assert.Equal(2, requests.Count);
        Assert.True(requests[0]["skipPng"]?.GetValue<bool>());
        Assert.Equal("preview", requests[1]["inline"]?.GetValue<string>());
    }

    [Fact]
    public async Task ThumbnailTextureCacheEvictsLeastRecentlyUsedAndDisposesOnOverwriteAndClear()
    {
        var app = App.Create(new AppOptions(Plugins: []));
        await app.StartAsync();
        var store = app.Assets;
        var h1 = store.Create("icicle.texture:a.png", "v1");
        var h2 = store.Create("icicle.texture:b.png", "v1");
        var h3 = store.Create("icicle.texture:c.png", "v1");
        app.Step(1.0 / 60.0);

        var t1 = new FakeGpuTexture(64, 64);
        var t2 = new FakeGpuTexture(64, 64);
        var t2New = new FakeGpuTexture(64, 64);
        var t3 = new FakeGpuTexture(64, 64);

        using var cache = new Icicle.Render.ThumbnailTextureCache(capacity: 2);
        cache.Publish("thumbnail:icicle.texture:a.png", [(h1, store.GetInfo(h1)!.Generation)], 64, t1);
        cache.Publish("thumbnail:icicle.texture:b.png", [(h2, store.GetInfo(h2)!.Generation)], 64, t2);
        // Touch a.png so b.png becomes least-recently-used.
        Assert.Same(t1, cache.TryGet("thumbnail:icicle.texture:a.png", store));

        // Overwriting b.png destroys and disposes old t2 and promotes b.png above a.png.
        cache.Publish("thumbnail:icicle.texture:b.png", [(h2, store.GetInfo(h2)!.Generation)], 64, t2New);
        Assert.True(t2.Destroyed && t2.Disposed);
        Assert.False(t2New.Disposed);

        // Inserting c.png evicts least-recently-used a.png and disposes t1.
        cache.Publish("thumbnail:icicle.texture:c.png", [(h3, store.GetInfo(h3)!.Generation)], 64, t3);
        Assert.True(t1.Destroyed && t1.Disposed);
        Assert.Null(cache.TryGet("thumbnail:icicle.texture:a.png", store));
        Assert.Same(t2New, cache.TryGet("thumbnail:icicle.texture:b.png", store));
        Assert.Same(t3, cache.TryGet("thumbnail:icicle.texture:c.png", store));

        // Bumping asset generation invalidates lookup even before overwrite.
        store.Replace("icicle.texture:b.png", "v2");
        app.Step(1.0 / 60.0);
        Assert.Null(cache.TryGet("thumbnail:icicle.texture:b.png", store));

        cache.Dispose();
        Assert.True(t2New.Destroyed && t2New.Disposed);
        Assert.True(t3.Destroyed && t3.Disposed);
    }

    [Fact]
    public async Task AssetsPanelCommandsNavigationAuthoringAndMemoBoundariesWork()
    {
        await using var rig = new RealAppRig(new Dictionary<string, string>
        {
            ["assets/hero.scene"] = "format = \"icicle.scene@1\"\n",
            ["assets/mat.material"] = Wood,
            ["scripts/boot.cs"] = "",
        });
        rig.Faked["host.project"] = static _ => RealAppRig.ProjectInfo("scripts");
        var imported = new List<(IReadOnlyList<string> Paths, string Folder)>();
        var store = new CorePanelTestHarness.MemoryLayoutStore();
        var panel = new AssetsPanel(new AssetsPanelOptions(
            Main: rig.Main,
            Assets: rig.Assets,
            Messages: () => MessageCatalog.EnUs,
            Surface: () => rig.Surface,
            Menus: rig.Menus,
            Rebuild: () => { },
            RequestFrame: () => { },
            Toast: rig.Services.Toast,
            Can: _ => true,
            ProjectName: () => "Demo",
            ImportFiles: (ps, folder) => { imported.Add((ps, folder)); return Task.CompletedTask; },
            Store: () => store));
        await rig.StartAsync();
        rig.Show((PanelIds.Assets, panel));
        await rig.SettleAsync();

        // Toggle view & sort
        await rig.RunAsync("assets.toggle-view");
        Assert.Equal("list", panel.State().View);
        await rig.RunAsync("assets.sort-type");
        Assert.Equal("type", panel.State().Sort);
        await rig.RunAsync("assets.sort-name");
        Assert.Equal("name", panel.State().Sort);

        // Select, copy id/ref/path
        async Task<string> CopiedAsync(string command) => (await rig.RunAsync(command))!["text"]!.GetValue<string>();
        await rig.RunAsync("assets.select", new JsonObject { ["paths"] = new JsonArray("assets/mat.material") });
        Assert.Equal(["assets/mat.material"], panel.Selected());
        Assert.Equal("a1b2c3d4e5", await CopiedAsync("assets.copy-id"));
        Assert.Equal("assets/mat.material", await CopiedAsync("assets.copy-path"));
        Assert.Equal("icicle.material:a1b2c3d4e5", await CopiedAsync("assets.copy-reference"));

        // Create folder, navigate, back/forward/parent
        await rig.RunAsync("assets.new-folder", new JsonObject { ["name"] = "props" });
        await rig.RunAsync("assets.open", new JsonObject { ["path"] = "assets/props" });
        Assert.Equal("assets/props", panel.State().Folder);
        await rig.RunAsync("assets.back");
        await rig.RunAsync("assets.forward");
        await rig.RunAsync("assets.parent-folder");
        Assert.Equal("assets", panel.State().Folder);

        // A script goes to the folder of the code, wherever it is made.
        await rig.RunAsync("assets.new-script", new JsonObject { ["name"] = "spinner" });
        Assert.Contains("public partial struct Spinner", rig.Text("scripts/spinner.cs"));
        Assert.Equal("scripts", panel.State().Folder);

        await rig.RunAsync("assets.open", new JsonObject { ["path"] = "assets" });
        await rig.RunAsync("assets.new-material", new JsonObject { ["name"] = "gold" });
        await rig.RunAsync("assets.new-scene", new JsonObject { ["name"] = "level2" });
        Assert.Contains("icicle.scene@", rig.Text("assets/level2.scene"));
        var ctx = rig.Registry.CreateContext(CommandSource.Protocol, interactive: false);
        Assert.Equal("assets/spark.vfx", await panel.CreateAuthoredAsync(ctx, "effect", AssetSuffixes.Vfx, VfxGraphModel.DefaultDocument(), name: "spark"));

        await rig.RunAsync("assets.duplicate", new JsonObject { ["paths"] = new JsonArray("assets/gold.material") });
        await rig.RunAsync("assets.rename", new JsonObject { ["path"] = "assets/gold-2.material", ["name"] = "silver" });
        Assert.False(rig.Files.ContainsFile("assets/gold-2.material"));
        var (gold, silver) = (TomlParser.Parse(rig.Text("assets/gold.material")), TomlParser.Parse(rig.Text("assets/silver.material")));
        Assert.NotEqual(gold["id"]!.GetValue<string>(), silver["id"]!.GetValue<string>());
        await rig.RunAsync("assets.delete", new JsonObject { ["paths"] = new JsonArray("assets/silver.material") });
        Assert.False(rig.Files.ContainsFile("assets/silver.material"));

        await rig.RunAsync("assets.import", new JsonObject { ["paths"] = new JsonArray("/tmp/a.png") });
        Assert.Equal("/tmp/a.png", Assert.Single(Assert.Single(imported).Paths));
        Assert.Empty(rig.Toasts);
        await rig.SettleAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStateTreeIsMadeOnlyForAGameThatRunsThem(bool runs)
    {
        await using var rig = new RealAppRig([], runs ? [StateTreePlugin.Instance] : []);
        var panel = new AssetsPanel(new AssetsPanelOptions(
            Main: rig.Main, Assets: rig.Assets, Messages: () => MessageCatalog.EnUs, Surface: () => rig.Surface, Menus: rig.Menus, Rebuild: () => { }, RequestFrame: () => { },
            Toast: rig.Services.Toast, Can: _ => true, ProjectName: () => "Demo", ImportFiles: (_, _) => Task.CompletedTask, Store: () => new CorePanelTestHarness.MemoryLayoutStore()));
        await rig.StartAsync();
        rig.Show((PanelIds.Assets, panel));
        await rig.SettleAsync();
        Assert.Equal(runs, rig.Offers("assets.new-state-tree"));
        if (!runs) return;
        var made = await rig.RunAsync("assets.new-state-tree", new JsonObject { ["name"] = "guard" });
        Assert.Contains("[[states]]\nname = \"idle\"", rig.Text(made!["path"]!.GetValue<string>()));
    }

    [Fact]
    public async Task TheFocusStaysInTheListWhenTheItemThatHadItIsRenamedOrDeleted()
    {
        await using var rig = new RealAppRig(new Dictionary<string, string> { ["assets/a.txt"] = "", ["assets/b.txt"] = "", ["assets/c.txt"] = "" });
        var panel = new AssetsPanel(new AssetsPanelOptions(
            Main: rig.Main,
            Assets: rig.Assets,
            Messages: () => MessageCatalog.EnUs,
            Surface: () => rig.Surface,
            Menus: rig.Menus,
            Rebuild: () => { },
            RequestFrame: () => { },
            Toast: rig.Services.Toast,
            Can: _ => true,
            ProjectName: () => "Demo",
            ImportFiles: (_, _) => Task.CompletedTask,
            Store: () => new CorePanelTestHarness.MemoryLayoutStore()));
        await rig.StartAsync(static world =>
        {
            for (var i = 0; i < 5; i++) world.Spawn(CoreComponents.SceneId.Init($"cube-{i}"), CoreComponents.Transform.Init());
        });
        var hierarchy = new HierarchyPanel(new HierarchyPanelOptions(
            rig.Selection, rig.Main, rig.Play.Shown, () => rig.Main, () => rig.Surface, rig.Menus,
            static () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))), static () => { }, static () => { }, rig.Services.Toast));
        rig.Show((PanelIds.Hierarchy, hierarchy), (PanelIds.Assets, panel));
        await rig.SettleAsync();
        rig.Click("asset:assets");
        rig.Click("asset:assets");
        await rig.SettleAsync();
        rig.Key("ArrowRight");
        await rig.SettleAsync();
        Assert.Contains("asset:assets/b.txt", rig.Surface!.State.FocusedId, StringComparison.Ordinal);

        Assert.True((await rig.Registry.RunAsync("assets.rename", interactive: true)).Ok);
        await rig.SettleAsync();
        rig.Type("bee");
        rig.Key("Enter");
        await rig.UntilAsync(() => rig.Tree.FindKey("asset:assets/bee.txt") is not null);
        await rig.SettleAsync();
        Assert.Equal(PanelIds.Assets, rig.Surface.FocusedPanel());
        rig.Key("ArrowRight");
        await rig.SettleAsync();
        Assert.Contains("asset:assets/c.txt", rig.Surface.State.FocusedId, StringComparison.Ordinal);

        await rig.RunAsync("assets.delete", new JsonObject { ["paths"] = new JsonArray("assets/c.txt") });
        await rig.UntilAsync(() => rig.Tree.FindKey("asset:assets/c.txt") is null);
        await rig.SettleAsync();
        Assert.Equal(PanelIds.Assets, rig.Surface.FocusedPanel());
    }

    [Fact]
    public async Task AFolderOpenedWithThePointerShowsNoTooltipOfTheFileThatGetsTheFocus()
    {
        await using var rig = new RealAppRig(new Dictionary<string, string> { ["assets/a.material"] = Wood, ["assets/b.txt"] = "", ["assets/c.txt"] = "" });
        var panel = new AssetsPanel(new AssetsPanelOptions(
            Main: rig.Main,
            Assets: rig.Assets,
            Messages: () => MessageCatalog.EnUs,
            Surface: () => rig.Surface,
            Menus: rig.Menus,
            Rebuild: () => { },
            RequestFrame: () => { },
            Toast: rig.Services.Toast,
            Can: _ => true,
            ProjectName: () => "Demo",
            ImportFiles: (_, _) => Task.CompletedTask,
            Store: () => new CorePanelTestHarness.MemoryLayoutStore()));
        await rig.StartAsync();
        rig.Show((PanelIds.Assets, panel));
        await rig.SettleAsync();

        rig.Click("asset:assets");
        rig.Click("asset:assets");
        await rig.SettleAsync();

        Assert.Equal("assets", panel.State().Folder);
        Assert.Contains("asset:assets/a.material", rig.Surface!.State.FocusedId, StringComparison.Ordinal);
        Assert.Null(rig.Surface.State.TooltipId);

        // From the keyboard the focus is all that tells where one is.
        rig.Key("ArrowRight");
        Assert.Contains("asset:assets/b.txt", rig.Surface.State.TooltipId, StringComparison.Ordinal);
    }

    private const string Wall = "assets/wall.material";

    [Fact]
    public async Task ThePickerOffersWhatAModelImportsToAndTakesAPastedPathOrId()
    {
        await using var rig = new RealAppRig(new Dictionary<string, string>
        {
            [Wall] = Wood,
            ["assets/tri.gltf.import"] = "id = \"t222222222\"\n",
            ["assets/tri.gltf"] = """
                {
                  "asset": { "version": "2.0" },
                  "scene": 0, "scenes": [{ "nodes": [0] }], "nodes": [{ "name": "Tri", "mesh": 0 }],
                  "materials": [{ "name": "Paint" }],
                  "meshes": [{ "name": "Tri", "primitives": [{ "attributes": { "POSITION": 0 }, "material": 0 }] }],
                  "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 0] }],
                  "bufferViews": [{ "buffer": 0, "byteLength": 36 }],
                  "buffers": [{ "byteLength": 36, "uri": "data:application/octet-stream;base64,AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAgD8AAAAA" }]
                }
                """,
        });
        await rig.StartAsync();

        var mesh = Assert.Single(await rig.Assets.RefsOfAsync("icicle.mesh"));
        Assert.StartsWith("icicle.mesh:t222222222#", mesh, StringComparison.Ordinal);
        Assert.Equal(["icicle.material:a1b2c3d4e5", "icicle.material:t222222222#material/Paint"], (await rig.Assets.RefsOfAsync("icicle.material")).Order());

        Assert.Equal("icicle.material:a1b2c3d4e5", await rig.Assets.RefFromAsync("icicle.material", Wall));
        Assert.Equal("icicle.material:a1b2c3d4e5", await rig.Assets.RefFromAsync("icicle.material", "a1b2c3d4e5"));
        Assert.Equal(mesh, await rig.Assets.RefFromAsync("icicle.mesh", "assets/tri.gltf"));
    }

    [Fact]
    public async Task DeletingAnAssetOthersUseIsAskedAboutWithTheirNames()
    {
        await using var rig = new RealAppRig(new Dictionary<string, string>
        {
            [Wall] = Wood,
            ["assets/set/room.scene"] = """
                id = "r111111111"
                format = "icicle.scene@1"

                [[entities]]
                id = "wall"
                [entities.components."icicle.MeshRenderer"]
                material = "icicle.material:a1b2c3d4e5"
                """,
            ["assets/set/bare.material"] = "shadingModel = \"icicle.pbr@2\"\n",
        });
        var panel = new AssetsPanel(new AssetsPanelOptions(
            Main: rig.Main, Assets: rig.Assets, Messages: () => MessageCatalog.EnUs, Surface: () => rig.Surface,
            Menus: rig.Menus, Rebuild: () => { }, RequestFrame: () => { }, Toast: rig.Services.Toast));
        await rig.StartAsync();
        rig.Show((PanelIds.Assets, panel));
        string? warning = null;
        var answer = false;
        rig.Services.OnQuickPick = asked =>
        {
            warning = ((QuickPickSpec<bool>)asked).Items[0].Keys?.Invoke(MessageCatalog.EnUs);
            return (true, answer);
        };
        async Task DeleteAsync(string path)
        {
            await rig.RunAsync("assets.select", new() { ["paths"] = new JsonArray(path) });
            await rig.TryAsync("assets.delete", source: CommandSource.Key, interactive: true);
        }

        await DeleteAsync(Wall);
        Assert.Equal("Breaks references in “room (Scene)”", warning);
        Assert.True(rig.Files.ContainsFile(Wall));
        await DeleteAsync("assets/set/bare.material");
        Assert.Null(warning);

        // A folder is deleted with all it holds, the user of the Material too.
        answer = true;
        await DeleteAsync("assets/set");
        Assert.Null(warning);
        Assert.DoesNotContain(rig.Assets.Paths, static p => p.StartsWith("assets/set", StringComparison.Ordinal));
        await DeleteAsync(Wall);
        Assert.Null(warning);
        Assert.False(rig.Files.ContainsFile(Wall));
    }

    [Fact]
    public async Task ANewFileTakesTheNextFreeNameWhoeverMakesIt()
    {
        const string mine = "# mine\n";
        await using var rig = new RealAppRig(new Dictionary<string, string>
        {
            ["models/hero.gltf"] = TestFiles.WavingModel,
            ["models/hero-Wave.anim"] = "duration = 1.0\n",
            ["assets/new-2.material"] = Wood,
            ["assets/new-2.vfx"] = VfxGraphModel.ToToml(VfxGraphModel.DefaultDocument()),
            ["assets/new-2.animgraph"] = AnimGraphModel.ToToml(AnimGraphModel.DefaultGraph()),
            ["new-2.cs"] = "",
        });
        var fields = new EditorFields(new FieldsOptions(static () => { }, () => rig.Surface));
        await rig.StartAsync();
        await rig.SpawnAsync("hero", new JsonObject
        {
            ["icicle.AnimationPlayer"] = new JsonObject { ["clip"] = new JsonArray("icicle.animationClip:models/hero.gltf#animation/Wave", "", "", "") },
        });
        rig.Show(
            (PanelIds.Assets, new AssetsPanel(new AssetsPanelOptions(
                rig.Main, rig.Assets, static () => MessageCatalog.EnUs, () => rig.Surface, rig.Menus, static () => { }, static () => { }, rig.Services.Toast))),
            (PanelIds.VfxGraph, new VfxGraphPanel(new VfxGraphOptions(
                rig.Main, rig.Assets, fields, rig.Menus, () => rig.Surface, static (_, _) => { }, rig.Services.Status, rig.Services.Toast, static () => { }, () => rig.Now))),
            (PanelIds.AnimGraph, new AnimGraphPanel(new AnimGraphOptions(
                rig.Main, rig.Assets, fields, rig.Menus, () => rig.Surface, static (_, _) => { }, rig.Services.Status, rig.Services.Toast, static () => { }, () => rig.Now))),
            (PanelIds.Timeline, new TimelinePanel(new TimelineOptions(
                rig.Main, rig.Assets, rig.Play, rig.Cutscenes, rig.Menus, static () => null, () => rig.Selection.Current, () => rig.Surface, rig.Services.Toast, static () => { }, static () => { }))));
        rig.Selection.Set(["hero"], "hero");
        await rig.UntilAsync(() => rig.Offers("timeline.make-editable"));

        // The Editor knows of the first file that has the name, and has not heard of the second.
        async Task MakeAsync(string command, JsonObject? args, string known, string unknown, string made)
        {
            rig.Files.SetText(unknown, mine);
            var before = rig.Text(known);
            var answer = (await rig.RunAsync(command, args))!;
            Assert.Equal(made, (answer["path"] ?? answer["paths"]![0])!.GetValue<string>());
            Assert.Equal((before, mine), (rig.Text(known), rig.Text(unknown)));
            Assert.Contains(made, rig.Assets.Paths);
        }
        await MakeAsync("assets.new-material", new() { ["name"] = "new-2", ["folder"] = "assets" }, "assets/new-2.material", "assets/new-3.material", "assets/new-4.material");
        await MakeAsync("assets.duplicate", new() { ["paths"] = new JsonArray("assets/new-2.material") }, "assets/new-4.material", "assets/new-5.material", "assets/new-6.material");
        await MakeAsync("vfx.new", new() { ["name"] = "new-2", ["folder"] = "assets" }, "assets/new-2.vfx", "assets/new-3.vfx", "assets/new-4.vfx");
        await MakeAsync("animgraph.new", new() { ["path"] = "assets/new-2.animgraph" }, "assets/new-2.animgraph", "assets/new-3.animgraph", "assets/new-4.animgraph");
        await MakeAsync("timeline.make-editable", null, "models/hero-Wave.anim", "models/hero-Wave-2.anim", "models/hero-Wave-3.anim");
        await rig.RunAsync("assets.parent-folder");
        await MakeAsync("assets.new-script", new() { ["name"] = "new-2" }, "new-2.cs", "new-3.cs", "new-4.cs");
        Assert.Contains("New4", rig.Text("new-4.cs"), StringComparison.Ordinal);
    }
}
