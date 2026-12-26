using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Editor.Themes;
using Icicle.Editor.Undo;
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
        public Exception? ReadError { get; set; }
        public int WriteCount { get; private set; }
        public Task<string?> ReadAsync() => ReadError is null ? Task.FromResult(Text) : Task.FromException<string?>(ReadError);
        public Task WriteAsync(string text)
        {
            Text = text;
            WriteCount++;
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
        public Task<bool> WriteSettingsAsync(JsonObject doc, PreferenceFile file)
        {
            Settings = (JsonObject)doc.DeepClone();
            return Task.FromResult(true);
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

    /// <summary>The params Schemas the engine's own methods declare, so a call the real App or Host would reject is rejected by a fake too.</summary>
    internal static class EngineSchemas
    {
        private static readonly Lazy<Dictionary<string, JsonObject>> Params = new(static () =>
        {
            Func<JsonObject, ValueTask<JsonNode?>> unused = static _ => default;
            var host = HostMethods.Create(new HostHandlers
            {
                Apps = unused, Project = unused, OpenProject = unused, CloseProject = unused, CreateApp = unused, DisposeApp = unused,
                RebuildApp = unused, AddWindow = unused, RemoveWindow = unused, Window = unused, WindowControl = unused,
                SetInputFocus = unused, ImportFiles = unused, Reveal = unused, OpenCode = unused, PickFiles = unused,
            });
            return App.Assemble([InspectionPlugin.Instance, Icicle.Render.Extract.RenderPlugins.Default, UiPlugin.Plugin]).Registry
                .GetEntries(InspectionMethodDefinition.Kind)
                .Select(static e => (e.Id, e.Value.ParamsSchema))
                .Concat(host.Select(static m => (m.Id, m.ParamsSchema)))
                .ToDictionary(static m => m.Id, static m => m.ParamsSchema, StringComparer.Ordinal);
        });

        public static void Check(string method, JsonObject? parameters)
        {
            if (Params.Value.TryGetValue(method, out var schema) &&
                JsonSchemaValidator.Validate(parameters ?? new JsonObject(), schema) is { } mismatch)
                throw IcicleError.InvalidParams(mismatch.Path, $"{mismatch.Message} ({method})");
        }
    }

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
                        ["code"] = err.Code,
                        ["message"] = err.Message,
                        ["data"] = err.Data?.DeepClone(),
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

        public PlayDriver(AppSession main, AppSession game)
        {
            Session = new PlaySession(new PlaySessionOptions(
                main,
                game,
                Save: static (_, _, _, _) => Task.FromResult(true),
                Changed: static () => { },
                Leaving: static () => Task.CompletedTask));
            var selection = new SelectionModel();
            var services = new StubServices(selection, (_, m, p) => main.CallAsync(m, p));
            _registry = new EditorCommandRegistry(() => services, () => main.Undo);
            Session.Register(_registry);
        }

        public PlaySession Session { get; }

        public async Task ToggleAsync(double now = 0.0)
        {
            var outcome = await _registry.RunAsync("play.toggle", null, CommandSource.Protocol);
            Assert.True(outcome.Ok, outcome.Message);
            Session.Frame(now);
        }
    }

    internal sealed class StubServices(
        ISelectionStore selection,
        Func<string, string, JsonObject?, Task<JsonNode?>> call) : IEditorServices
    {
        public List<string> Statuses { get; } = [];
        public List<EditorToast> Toasts { get; } = [];
        public Func<InputBoxSpec, string?>? OnInputBox { get; set; }
        public Func<object, (bool Picked, object? Value)>? OnQuickPick { get; set; }

        public ISelectionStore Selection => selection;
        public string World => "default";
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
        public void Status(Func<MessageCatalog, string> receipt) => Statuses.Add(receipt(MessageCatalog.EnUs));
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
                    Style = new UiStyle { Width = width, Height = height, FlexDirection = FlexDirection.Column },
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

    internal static JsonObject DefaultAssetKindsResponse() => new()
    {
        ["kinds"] = new JsonArray(
            new JsonObject { ["id"] = "icicle.scene", ["extensions"] = new JsonArray(".scene") },
            new JsonObject { ["id"] = "icicle.material", ["extensions"] = new JsonArray(".material") },
            new JsonObject { ["id"] = "icicle.vfx", ["extensions"] = new JsonArray(".vfx") },
            new JsonObject { ["id"] = "icicle.animation", ["extensions"] = new JsonArray(".anim") },
            new JsonObject { ["id"] = "icicle.script", ["extensions"] = new JsonArray(".cs") }),
    };

    internal static JsonObject DefaultAssetImportersResponse() => new()
    {
        ["importers"] = new JsonArray(
            new JsonObject
            {
                ["id"] = "icicle.gltf",
                ["extensions"] = new JsonArray(".glb", ".gltf"),
                ["produces"] = new JsonArray("icicle.mesh", "icicle.material"),
            },
            new JsonObject
            {
                ["id"] = "icicle.image",
                ["extensions"] = new JsonArray(".png", ".jpg"),
                ["produces"] = new JsonArray("icicle.texture"),
            }),
    };

    internal static JsonObject AssetListResponse(IEnumerable<string> paths, IReadOnlyDictionary<string, string>? ids = null)
    {
        var arr = new JsonArray();
        foreach (var p in paths)
        {
            var obj = new JsonObject { ["path"] = p };
            if (ids is not null && ids.TryGetValue(p, out var id))
                obj["id"] = id;
            arr.Add((JsonNode)obj);
        }
        return new JsonObject { ["files"] = arr };
    }
}

public sealed class AssetsPanelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnreadableAssetsFileIsNotWrittenUntilAProjectOpenReadsItAndToastsOnceWhy(bool io)
    {
        const string bad = "view = \"list";
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", new CorePanelTestHarness.RecordingRpc().Connect, sel, () => 0.0));
        var store = new CorePanelTestHarness.MemoryLayoutStore { Text = bad };
        if (io) store.ReadError = new IOException("The file is locked by another process.");
        var toasts = new List<EditorToast>();
        var panel = new AssetsPanel(new AssetsPanelOptions(
            Main: main,
            Assets: new AssetCatalogue(main),
            Messages: () => MessageCatalog.EnUs,
            Surface: () => null,
            Menus: new CorePanelTestHarness.StubMenuController(),
            Rebuild: () => { },
            RequestFrame: () => { },
            Toast: toasts.Add,
            Store: store));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        await panel.OpenedAsync();

        // The view changes for the session, but the file is never written.
        Assert.True((await registry.RunAsync("assets.toggle-view", null, CommandSource.Protocol)).Ok);
        Assert.Equal("list", panel.State().View);
        Assert.Equal(0, store.WriteCount);
        Assert.Equal(bad, store.Text);
        var toast = Assert.Single(toasts);
        Assert.Equal(ToastKind.Error, toast.Kind);
        Assert.Equal(MessageCatalog.EnUs.Format(I18nKeys.ShellFileUnreadable, ("file", "assets.toml")), toast.Text(MessageCatalog.EnUs));
        Assert.Equal(io ? store.ReadError!.Message : Assert.ThrowsAny<FormatException>(() => TomlParser.Parse(bad)).Message, toast.Detail);

        // The next Project open that reads the file saves again; an empty file reads as no saved state.
        store.ReadError = null;
        store.Text = " \n\t\n";
        await panel.OpenedAsync();
        Assert.True((await registry.RunAsync("assets.toggle-view", null, CommandSource.Protocol)).Ok);
        Assert.Single(toasts);
        Assert.Equal(1, store.WriteCount);
        Assert.Contains("list", store.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ScriptTemplateGeneratesCSharpComponentAndSystemAndEscapesKeywords()
    {
        Assert.Equal(".cs", ScriptTemplate.Extension);
        var normal = ScriptTemplate.Generate("player-controller");
        Assert.Contains("[IcicleComponent(\"game.PlayerController\")]", normal);
        Assert.Contains("public partial struct PlayerControllerComponent", normal);
        Assert.Contains("public static class PlayerController", normal);
        Assert.Contains("public static ComponentDefinition<PlayerControllerComponent> Component => PlayerControllerComponent.Definition;", normal);
        Assert.Contains("SystemDefinition.Define", normal);
        Assert.Contains("ForEachChunk", normal);
        Assert.Contains("AsSpan<PlayerControllerComponent>()", normal);
        Assert.Contains("TransformData", normal);
        Assert.DoesNotContain("ComponentDefinition.Define", normal);
        Assert.DoesNotContain("GetField", normal);

        var reserved = ScriptTemplate.Generate("class");
        Assert.Contains("public static class Class", reserved);
        Assert.Contains("public partial struct ClassComponent", reserved);

        var transform = ScriptTemplate.Generate("transform");
        Assert.Contains("public static class TransformComponent", transform);
        Assert.Contains("public partial struct TransformComponentData", transform);
    }

    [Fact]
    public async Task AssetCatalogueResolvesKindsLongestClaimIdsDisambiguationAndEntries()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        var files = new List<string>
        {
            "assets/scenes/main.scene",
            "assets/materials/wood.material",
            "assets/materials/sub/wood.material",
            "assets/textures/wood.png",
            "assets/textures/wood.jpg",
            "assets/models/hero.glb",
            "scripts/mover.cs",
        };
        var ids = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["assets/materials/wood.material"] = "a1b2c3d4e5",
            ["assets/textures/wood.png"] = "b2c3d4e5f6",
        };

        rpc.Handler = (_, method, _) => Task.FromResult<JsonNode?>(method switch
        {
            "asset.kinds" => CorePanelTestHarness.DefaultAssetKindsResponse(),
            "asset.importers" => CorePanelTestHarness.DefaultAssetImportersResponse(),
            "asset.file_changes" => new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() },
            "asset.list" => CorePanelTestHarness.AssetListResponse(files, ids),
            _ => new JsonObject(),
        });

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var catalogue = new AssetCatalogue(main);
        await catalogue.PullAsync();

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
        var thumbCalls = 0;
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) =>
            {
                if (method == "asset.kinds") return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetKindsResponse());
                if (method == "asset.importers") return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                if (method == "asset.file_changes") return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() });
                if (method == "asset.list")
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.AssetListResponse(["assets/mat.material"]));
                if (method == "render.thumbnail")
                {
                    thumbCalls++;
                    if (thumbCalls == 1)
                        return Task.FromException<JsonNode?>(new InvalidOperationException("still loading"));
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["preview"] = new JsonObject { ["base64"] = b64 },
                        ["pixelHash"] = "h1",
                    });
                }
                if (method == "asset.info")
                    return Task.FromResult<JsonNode?>(new JsonObject { ["state"] = "loading" });
                return Task.FromResult<JsonNode?>(new JsonObject());
            },
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var cat = new AssetCatalogue(main);
        await cat.PullAsync();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thumbs = new AssetThumbnails(main, cat, () => ready.TrySetResult(), maxTries: 3, retryDelayMs: 0);

        Assert.Equal("icicle.material:assets/mat.material", AssetThumbnails.ReferenceFor("icicle.material", "assets/mat.material"));
        Assert.Null(AssetThumbnails.ReferenceFor("icicle.script", "scripts/a.cs"));

        Assert.Null(thumbs.Get("icicle.material:assets/mat.material"));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var img = thumbs.Get("icicle.material:assets/mat.material");
        Assert.NotNull(img);
        Assert.Equal(2, img!.Pixels.Width);
        Assert.Equal(2, img.Pixels.Height);
        Assert.Equal(255, img.Pixels.Data[0]);
        Assert.Equal(2, thumbCalls);

        // App replacement clears cache
        main.Forget();
        Assert.Null(thumbs.Get("icicle.material:assets/mat.material"));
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
        var rpcCalls = 0;
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) =>
            {
                if (method == "asset.kinds") return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetKindsResponse());
                if (method == "asset.importers") return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                if (method == "asset.file_changes") return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() });
                if (method == "asset.list")
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.AssetListResponse(["assets/tex.png"]));
                if (method == "render.thumbnail")
                    rpcCalls++;
                return Task.FromResult<JsonNode?>(new JsonObject());
            },
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var cat = new AssetCatalogue(main);
        await cat.PullAsync();

        var shared = new FakeGpuTexture(64, 64);
        var thumbs = new AssetThumbnails(
            main,
            cat,
            () => { },
            sharedTexture: r => r == "icicle.texture:assets/tex.png" ? shared : null);

        var img = thumbs.Get("icicle.texture:assets/tex.png");
        Assert.NotNull(img);
        Assert.Same(shared, img!.Texture);
        Assert.Same(shared, img.ToImageSource().Texture);
        Assert.Equal(0, rpcCalls);
    }

    [Fact]
    public async Task AssetThumbnailsRequestsSkipPngAndConsumesProducedSharedTextureWithoutDecoding()
    {
        const string assetRef = "icicle.material:assets/mat.material";
        var published = new Dictionary<string, IGpuTexture>(StringComparer.Ordinal);
        var rendered = new List<FakeGpuTexture>();
        var requests = new List<JsonObject>();
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, p) =>
            {
                if (method == "asset.kinds") return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetKindsResponse());
                if (method == "asset.importers") return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                if (method == "asset.file_changes") return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() });
                if (method == "asset.list")
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.AssetListResponse(["assets/mat.material"]));
                if (method == "render.thumbnail")
                {
                    requests.Add((JsonObject)p!.DeepClone());
                    var tex = new FakeGpuTexture(128, 128);
                    rendered.Add(tex);
                    published[$"thumbnail:{assetRef}"] = tex;
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["ref"] = assetRef,
                        ["generation"] = rendered.Count,
                        ["width"] = 128,
                        ["height"] = 128,
                        ["shared"] = true,
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject());
            },
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var cat = new AssetCatalogue(main);
        await cat.PullAsync();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thumbs = new AssetThumbnails(
            main,
            cat,
            () => ready.TrySetResult(),
            maxTries: 2,
            retryDelayMs: 0,
            sharedTexture: r => published.TryGetValue($"thumbnail:{r}", out var t) ? t : null);

        Assert.Null(thumbs.Get(assetRef));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var first = thumbs.Get(assetRef);
        Assert.NotNull(first);
        Assert.Same(rendered[0], first!.Texture);
        Assert.Empty(first.Pixels.Data);
        Assert.Single(requests);
        Assert.True(requests[0]["skipPng"]?.GetValue<bool>());
        Assert.False(requests[0]["file"]?.GetValue<bool>());
        Assert.Null(requests[0]["inline"]);

        // Simulate bounded GPU LRU eviction: Get must not return the evicted texture and must re-request.
        ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        published.Clear();
        Assert.Null(thumbs.Get(assetRef));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = thumbs.Get(assetRef);
        Assert.NotNull(second);
        Assert.Same(rendered[1], second!.Texture);
        Assert.Equal(2, requests.Count);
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
        var requests = new List<JsonObject>();
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, p) =>
            {
                if (method == "asset.kinds") return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetKindsResponse());
                if (method == "asset.importers") return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                if (method == "asset.file_changes") return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 1, ["paths"] = new JsonArray() });
                if (method == "asset.list")
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.AssetListResponse(["assets/mat.material"]));
                if (method == "render.thumbnail")
                {
                    var req = (JsonObject)p!.DeepClone();
                    requests.Add(req);
                    if (req["skipPng"]?.GetValue<bool>() == true)
                        return Task.FromResult<JsonNode?>(new JsonObject { ["ref"] = assetRef, ["width"] = 2, ["height"] = 2, ["shared"] = false });
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["preview"] = new JsonObject { ["base64"] = b64 },
                        ["pixelHash"] = "fallback1",
                    });
                }
                return Task.FromResult<JsonNode?>(new JsonObject());
            },
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var cat = new AssetCatalogue(main);
        await cat.PullAsync();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thumbs = new AssetThumbnails(
            main,
            cat,
            () => ready.TrySetResult(),
            maxTries: 2,
            retryDelayMs: 0,
            sharedTexture: static _ => null);

        Assert.Null(thumbs.Get(assetRef));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var img = thumbs.Get(assetRef);
        Assert.NotNull(img);
        Assert.Null(img!.Texture);
        Assert.Equal(2, img.Pixels.Width);
        Assert.Equal(10, img.Pixels.Data[0]);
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

        using var cache = new Icicle.Render.Extract.ThumbnailTextureCache(capacity: 2);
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
        var files = new List<string> { "assets/hero.scene", "assets/mat.material", "scripts/boot.cs" };
        var written = new Dictionary<string, string>(StringComparer.Ordinal);

        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            switch (method)
            {
                case "asset.kinds":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetKindsResponse());
                case "asset.importers":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.DefaultAssetImportersResponse());
                case "asset.file_changes":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = files.Count, ["paths"] = new JsonArray() });
                case "host.project":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["assets"] = "assets",
                        ["code"] = "scripts",
                    });
                case "asset.list":
                    return Task.FromResult<JsonNode?>(CorePanelTestHarness.AssetListResponse(
                        files,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["assets/mat.material"] = "a1b2c3d4e5",
                        }));
                case "asset.write":
                {
                    var path = p!["path"]!.GetValue<string>();
                    written[path] = p["text"]?.GetValue<string>() ?? p["json"]?.ToJsonString() ?? string.Empty;
                    if (!files.Contains(path)) files.Add(path);
                    return Task.FromResult<JsonNode?>(new JsonObject { ["path"] = path });
                }
                case "asset.copy":
                {
                    var to = p!["to"]!.GetValue<string>();
                    if (!files.Contains(to)) files.Add(to);
                    return Task.FromResult<JsonNode?>(new JsonObject());
                }
                case "asset.move":
                {
                    var from = p!["from"]!.GetValue<string>();
                    var to = p["to"]!.GetValue<string>();
                    files.Remove(from);
                    files.Add(to);
                    return Task.FromResult<JsonNode?>(new JsonObject());
                }
                case "asset.delete":
                {
                    var path = p!["path"]!.GetValue<string>();
                    files.Remove(path);
                    return Task.FromResult<JsonNode?>(new JsonObject());
                }
                case "host.open_dialog":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["paths"] = new JsonArray("/tmp/a.png") });
                case "host.pick_files":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["paths"] = new JsonArray("/tmp/a.png") });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var cat = new AssetCatalogue(main);
        var store = new CorePanelTestHarness.MemoryLayoutStore();
        var menus = new CorePanelTestHarness.StubMenuController();
        var imported = new List<(IReadOnlyList<string> Paths, string Folder)>();
        UiSurface? surface = null;
        var panel = new AssetsPanel(new AssetsPanelOptions(
            Main: main,
            Assets: cat,
            Messages: () => MessageCatalog.EnUs,
            Surface: () => surface,
            Menus: menus,
            Rebuild: () => { },
            RequestFrame: () => { },
            Toast: _ => { },
            Can: _ => true,
            ProjectName: () => "Demo",
            ImportFiles: (ps, folder) => { imported.Add((ps, folder)); return Task.CompletedTask; },
            Store: store));

        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        await cat.PullAsync();
        await panel.OpenedAsync();
        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Assets);
        surface = surf;
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Toggle view & sort
        Assert.True((await registry.RunAsync("assets.toggle-view", null, CommandSource.Protocol)).Ok);
        Assert.Equal("list", panel.State().View);
        Assert.True((await registry.RunAsync("assets.sort-type", null, CommandSource.Protocol)).Ok);
        Assert.Equal("type", panel.State().Sort);
        Assert.True((await registry.RunAsync("assets.sort-name", null, CommandSource.Protocol)).Ok);
        Assert.Equal("name", panel.State().Sort);

        // Select, copy id/ref/path
        Assert.True((await registry.RunAsync("assets.select", new JsonObject { ["paths"] = new JsonArray("assets/mat.material") }, CommandSource.Protocol)).Ok);
        Assert.Equal(["assets/mat.material"], panel.Selected());
        var copyId = await registry.RunAsync("assets.copy-id", null, CommandSource.Protocol);
        Assert.True(copyId.Ok, copyId.Message);
        Assert.Equal("a1b2c3d4e5", copyId.Result!["text"]!.GetValue<string>());
        var copyPath = await registry.RunAsync("assets.copy-path", null, CommandSource.Protocol);
        Assert.True(copyPath.Ok, copyPath.Message);
        Assert.Equal("assets/mat.material", copyPath.Result!["text"]!.GetValue<string>());
        var copyRef = await registry.RunAsync("assets.copy-reference", null, CommandSource.Protocol);
        Assert.True(copyRef.Ok, copyRef.Message);
        Assert.Equal("icicle.material:a1b2c3d4e5", copyRef.Result!["text"]!.GetValue<string>());

        // Create folder, navigate, back/forward/parent
        Assert.True((await registry.RunAsync("assets.new-folder", new JsonObject { ["name"] = "props" }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("assets.open", new JsonObject { ["path"] = "assets/props" }, CommandSource.Protocol)).Ok);
        Assert.Equal("assets/props", panel.State().Folder);
        Assert.True((await registry.RunAsync("assets.back", null, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("assets.forward", null, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("assets.parent-folder", null, CommandSource.Protocol)).Ok);
        Assert.Equal("assets", panel.State().Folder);

        // Create C# script (.cs) routes into code dir, then return to assets for authored files
        Assert.True((await registry.RunAsync("assets.new-script", new JsonObject { ["name"] = "spinner" }, CommandSource.Protocol)).Ok);
        Assert.Contains("scripts/spinner.cs", written.Keys);
        Assert.Contains("public static class Spinner", written["scripts/spinner.cs"]);
        Assert.Equal("scripts", panel.State().Folder);

        Assert.True((await registry.RunAsync("assets.open", new JsonObject { ["path"] = "assets" }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("assets.new-material", new JsonObject { ["name"] = "gold" }, CommandSource.Protocol)).Ok);
        Assert.Contains("assets/gold.material", files);

        Assert.True((await registry.RunAsync("assets.new-scene", new JsonObject { ["name"] = "level2" }, CommandSource.Protocol)).Ok);
        Assert.Contains("assets/level2.scene", files);

        var ctx = registry.CreateContext(CommandSource.Protocol, interactive: false);
        var vfxPath = await panel.CreateAuthoredAsync(ctx, "effect", AssetSuffixes.Vfx, new JsonObject { ["version"] = 1 }, name: "spark");
        Assert.Equal("assets/spark.vfx", vfxPath);

        Assert.True((await registry.RunAsync("assets.duplicate", new JsonObject { ["paths"] = new JsonArray("assets/gold.material") }, CommandSource.Protocol)).Ok);
        Assert.Contains("assets/gold-2.material", files);

        Assert.True((await registry.RunAsync("assets.rename", new JsonObject { ["path"] = "assets/gold-2.material", ["name"] = "silver" }, CommandSource.Protocol)).Ok);
        Assert.Contains("assets/silver.material", files);

        Assert.True((await registry.RunAsync("assets.delete", new JsonObject { ["paths"] = new JsonArray("assets/silver.material") }, CommandSource.Protocol)).Ok);
        Assert.DoesNotContain("assets/silver.material", files);

        Assert.True((await registry.RunAsync("assets.import", new JsonObject { ["paths"] = new JsonArray("/tmp/a.png") }, CommandSource.Protocol)).Ok);
        Assert.Single(imported);

        // Memoized build boundary passes two consecutive frames after mutations
        CorePanelTestHarness.BuildTwoFrames(tree);
    }
}
