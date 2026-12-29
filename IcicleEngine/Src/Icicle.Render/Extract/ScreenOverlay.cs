using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Text;

namespace Icicle.Render.Extract;

/// <summary>Premultiplied display-encoded RGBA8 image of composed screen messages and its target placement.</summary>
public sealed record ScreenPicture(int X, int Y, int Width, int Height, byte[] Data);

/// <summary>Lazily loaded <see cref="TextEngine"/> wrapper caching rasterized glyphs for screen messages.</summary>
public sealed class ScreenText : IDisposable
{
    private const int MaxGlyphs = 4096;

    private readonly World _world;
    private readonly IRenderHost? _host;
    private readonly Action<string> _onFailed;
    private readonly Dictionary<(int Inst, uint Glyph, uint Size, uint Bin), RasterizedGlyph> _glyphs = [];
    private Task? _loading;
    private Action? _unsubscribe;
    private int _facesChanged;
    private bool _disposed;

    public TextEngine? Engine { get; private set; }

    internal int CachedGlyphs => _glyphs.Count;

    public ScreenText(World world, IHost host, Action<string> onFailed)
    {
        _world = world;
        _host = host as IRenderHost;
        _onFailed = onFailed;
    }

    public RasterizedGlyph Rasterize(int instance, uint glyphId, uint size26_6, uint bin)
    {
        // Faces change on any thread; the glyphs they invalidate are dropped here, on the frame thread.
        if (Interlocked.Exchange(ref _facesChanged, 0) != 0) _glyphs.Clear();
        var key = (instance, glyphId, size26_6, bin);
        if (_glyphs.TryGetValue(key, out var cached)) return cached;
        if (_glyphs.Count >= MaxGlyphs) _glyphs.Clear();
        var made = Engine!.Rasterize(instance, glyphId, size26_6, bin);
        _glyphs[key] = made;
        return made;
    }

    public Task LoadAsync() => _loading ??= LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        try
        {
            var engine = await TextEngine.LoadAsync().ConfigureAwait(false);
            if (_disposed) return;
            if (_host?.FallbackFontAsync is { } fallback)
            {
                engine.UseFallback(cp => fallback(char.ConvertFromUtf32((int)cp)));
            }
            _unsubscribe = engine.OnFacesChanged(() =>
            {
                Volatile.Write(ref _facesChanged, 1);
                _world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
            });
            Engine = engine;
            _world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
        }
        catch (Exception ex)
        {
            _onFailed(ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _unsubscribe?.Invoke();
        _unsubscribe = null;
        Engine = null;
    }
}

/// <summary>
/// Renders <see cref="IScreenMessages"/>, or the open <see cref="DevConsole"/>, onto window targets outside
/// <see cref="RenderGraph"/> so Graph Snapshots are identical with or without them.
/// </summary>
public sealed class ScreenOverlay : IDisposable
{
    private const float FontSize = 13f;
    private const float LineHeight = 18f;
    private const float PadX = 6f;
    private const float PadY = 1f;
    private const float Gap = 2f;
    private const float Inset = 8f;
    private const float MaxWidth = 640f;
    private const int MaxLines = 8;
    private const byte ChipAlpha = 168;

    private static readonly TextStyle MessageStyle = new("ui", FontSize, LineHeight, Weight: 500);

    private static readonly string ShaderCode = """
@group(0) @binding(0) var text: texture_2d<f32>;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  return textureLoad(text, vec2u(in.uv * vec2f(textureDimensions(text))), 0);
}
""" + FullscreenPass.VertexShader;

    private sealed record Shown(IGpuTexture Texture, int X, int Y);
    private sealed record Cached(string Key, Shown? Picture);

    private readonly GpuSession _session;
    private readonly World _world;
    private readonly ScreenText _text;
    private readonly Dictionary<string, ScreenLayout> _layouts;
    private readonly Dictionary<string, Cached> _made = new(StringComparer.Ordinal);
    private readonly Dictionary<GpuTextureFormat, IGpuRenderPipeline> _pipelines = [];
    private IGpuShaderModule? _shaderModule;

    public ScreenOverlay(
        GpuSession session,
        World world,
        ScreenText text,
        Dictionary<string, ScreenLayout> layouts)
    {
        _session = session;
        _world = world;
        _text = text;
        _layouts = layouts;
    }

    /// <summary>Composes messages into a premultiplied RGBA8 bitmap, or returns null when nothing fits.</summary>
    public static ScreenPicture? Compose(
        Func<string, TextStyle, TextLayoutOptions, TextLayout> layoutFn,
        Func<int, uint, uint, uint, RasterizedGlyph> rasterizeFn,
        IReadOnlyList<(string Text, float[] Color)> messages,
        int windowWidth,
        int windowHeight,
        ScreenLayout? screenLayout = null)
    {
        var scale = screenLayout?.Scale is float sc && sc > 0f ? sc : 1f;
        var top = screenLayout?.InsetTop ?? Inset;
        var right = screenLayout?.InsetRight ?? Inset;
        var bottom = screenLayout?.InsetBottom ?? Inset;
        var left = screenLayout?.InsetLeft ?? Inset;
        var room = MathF.Min(MaxWidth, windowWidth / scale - left - right) - 2f * PadX;
        if (room < FontSize) return null;

        int Device(float logical) => (int)MathF.Round(logical * scale);

        var chips = new List<(float Y, int Right, int Bottom, TextLayout Layout, float[] Color)>();
        var y = 0f;
        var opts = new TextLayoutOptions(MaxWidth: room, Wrap: TextWrap.Word, MaxLines: MaxLines);
        foreach (var (text, color) in messages)
        {
            var layout = layoutFn(text, MessageStyle, opts);
            var h = (float)layout.Height + 2f * PadY;
            if (top + y + h > windowHeight / scale - bottom) break;
            var w = MathF.Min((float)layout.Width, room) + 2f * PadX;
            chips.Add((y, Device(w), Device(y + h), layout, color));
            y += h + Gap;
        }
        if (chips.Count == 0) return null;

        var width = 0;
        var height = 0;
        foreach (var c in chips)
        {
            if (c.Right > width) width = c.Right;
            if (c.Bottom > height) height = c.Bottom;
        }
        if (width <= 0 || height <= 0) return null;

        var data = new byte[width * height * 4];
        foreach (var chip in chips)
        {
            var rowStart = Math.Max(0, Device(chip.Y));
            var rowEnd = Math.Min(height, chip.Bottom);
            var xEnd = Math.Min(width, chip.Right);
            for (var row = rowStart; row < rowEnd; row++)
            {
                for (var x = 0; x < xEnd; x++)
                    data[(row * width + x) * 4 + 3] = ChipAlpha;
            }

            Blit(data, width, height, chip.Layout, PadX, chip.Y + PadY, chip.Color, scale, 0, xEnd, rasterizeFn);
        }
        return new ScreenPicture(Device(left), Device(top), width, height, data);
    }

    /// <summary>Lays the glyphs of <paramref name="layout"/>, put at <paramref name="x"/> and <paramref name="y"/> in logical pixels, over <paramref name="data"/> from column <paramref name="from"/> to <paramref name="to"/>.</summary>
    private static void Blit(
        byte[] data, int width, int height, TextLayout layout, float x, float y, float[] color, float scale, int from, int to,
        Func<int, uint, uint, uint, RasterizedGlyph> rasterizeFn)
    {
        foreach (var g in layout.Glyphs)
        {
            var quarters = (int)MathF.Round((x + (float)g.X) * scale * 4f);
            var size26_6 = (uint)Math.Max(1, (int)MathF.Round((float)g.Size * scale * 64f));
            var glyph = rasterizeFn(g.Instance, (uint)g.Glyph, size26_6, (uint)(quarters & 3));
            var x0 = (quarters >> 2) + glyph.Left;
            var y0 = (int)MathF.Round((y + (float)g.Y) * scale) - glyph.Top;
            for (var gy = 0; gy < glyph.Height; gy++)
            {
                var py = y0 + gy;
                if (py < 0 || py >= height) continue;
                for (var gx = 0; gx < glyph.Width; gx++)
                {
                    var px = x0 + gx;
                    if (px < from || px >= to) continue;
                    var cov = glyph.Coverage[gy * glyph.Width + gx];
                    if (cov == 0) continue;
                    var a = cov / 255f;
                    var at = (py * width + px) * 4;
                    for (var c = 0; c < 4; c++)
                    {
                        var over = c < 3 && c < color.Length ? color[c] * 255f : 255f;
                        data[at + c] = (byte)Math.Clamp((int)MathF.Round(over * a + data[at + c] * (1f - a)), 0, 255);
                    }
                }
            }
        }
    }

    private const float ConsoleShare = 0.4f;
    private const float ConsolePad = 8f;
    private const float ColumnGap = 20f;
    private const int MaxSuggestions = 10;

    private static readonly TextStyle ConsoleStyle = new("mono", FontSize, LineHeight);
    private static readonly float[] Said = [0.80f, 0.84f, 0.88f];
    private static readonly float[] Typed = [1f, 1f, 1f];
    private static readonly float[] Wrong = [1f, 0.50f, 0.45f];
    private static readonly float[] Quiet = [0.52f, 0.58f, 0.65f];
    private static readonly float[] Accent = [0.36f, 0.74f, 1f];

    /// <summary>
    /// Composes the open Dev Console over the whole width of a Window: what it said, the line being typed, and under it the
    /// suggestions with what each holds. Returns null when the Window is too small for a line.
    /// </summary>
    public static ScreenPicture? ComposeConsole(
        Func<string, TextStyle, TextLayoutOptions, TextLayout> layoutFn,
        Func<int, uint, uint, uint, RasterizedGlyph> rasterizeFn,
        DevConsole console,
        int windowWidth,
        int windowHeight,
        ScreenLayout? screenLayout = null)
    {
        var scale = screenLayout?.Scale is float sc && sc > 0f ? sc : 1f;
        var top = screenLayout?.InsetTop ?? 0f;
        var room = windowWidth / scale - 2f * ConsolePad;
        var tall = windowHeight / scale - top;
        if (room < 10f * FontSize || tall < 3f * LineHeight) return null;
        int Device(float logical) => (int)MathF.Round(logical * scale);

        var oneLine = new TextLayoutOptions(Wrap: TextWrap.None, MaxLines: 1);
        TextLayout One(string text) => layoutFn(text, ConsoleStyle, oneLine);

        // The newest first, as many as there is room for: the less it has to say, the more of the game stays in sight.
        var most = MathF.Max(1f, MathF.Floor(tall * ConsoleShare / LineHeight)) * LineHeight;
        var lines = new List<(TextLayout Layout, float[] Color)>();
        var needed = 0f;
        void Add(TextLayout layout, float[] color)
        {
            lines.Add((layout, color));
            needed += (float)layout.Height;
        }
        if (console.Scroll > 0) Add(One($"… {console.Scroll} more below"), Quiet);
        var wrapped = new TextLayoutOptions(MaxWidth: room, Wrap: TextWrap.Word, MaxLines: MaxLines);
        for (var i = console.Output.Count - 1 - console.Scroll; i >= 0 && needed < most; i--)
        {
            var line = console.Output[i];
            Add(layoutFn(line.Text, ConsoleStyle, wrapped), line.IsError ? Wrong : line.IsInput ? Quiet : Said);
        }

        var said = MathF.Min(most, needed);
        var typedAt = said + PadY;
        var listAt = typedAt + LineHeight + 2f * PadY;
        var all = console.Suggestions.Items;
        var rows = Math.Min(Math.Min(all.Count, MaxSuggestions), (int)MathF.Max(0f, (tall - listAt) / LineHeight) - 1);
        rows = Math.Max(0, rows);
        var first = Math.Clamp(console.Picked - rows + 1, 0, Math.Max(0, all.Count - rows));
        var more = all.Count > rows && rows > 0;
        var bottom = rows == 0 ? listAt : listAt + (rows + (more ? 1 : 0)) * LineHeight + 2f * PadY;

        var width = windowWidth;
        var height = Math.Min(windowHeight, Device(bottom));
        var data = new byte[width * height * 4];
        void Fill(float from, float to, byte r, byte g, byte b, byte a)
        {
            // Premultiplied, like the glyphs over it.
            Span<byte> pixel = [(byte)(r * a / 255), (byte)(g * a / 255), (byte)(b * a / 255), a];
            var y0 = Math.Clamp(Device(from), 0, height);
            var y1 = Math.Clamp(Device(to), y0, height);
            MemoryMarshal.Cast<byte, uint>(data.AsSpan(y0 * width * 4, (y1 - y0) * width * 4)).Fill(MemoryMarshal.Read<uint>(pixel));
        }
        void Draw(TextLayout layout, float x, float y, float[] color, float from = 0f) =>
            Blit(data, width, height, layout, x, y, color, scale, Device(from), width - Device(ConsolePad), rasterizeFn);

        Fill(0f, said, 12, 16, 22, 226);
        Fill(said, listAt, 24, 31, 41, 240);
        Fill(listAt, bottom, 16, 21, 29, 240);

        var y = said;
        foreach (var (layout, color) in lines)
        {
            y -= (float)layout.Height;
            Draw(layout, ConsolePad, y, color);
        }

        var prompt = One("> ");
        Draw(prompt, ConsolePad, typedAt, Accent);
        var lineX = ConsolePad + (float)prompt.CaretRect(2).X;
        var typed = One(console.Line);
        var caretX = console.Line.Length == 0 ? 0f : (float)typed.CaretRect(console.Caret).X;
        // A line longer than the Window moves so that the caret stays in it.
        var slide = MathF.Max(0f, caretX + 2f - (windowWidth / scale - ConsolePad - lineX));
        if (console.Line.Length > 0) Draw(typed, lineX - slide, typedAt, Typed, lineX);
        else Draw(One("a name, or help"), lineX + 6f, typedAt, Quiet);
        var caretFrom = Device(lineX + caretX - slide);
        for (var py = Device(typedAt + 2f); py < Math.Min(height, Device(typedAt + LineHeight - 2f)); py++)
        {
            for (var px = caretFrom; px < Math.Min(width, caretFrom + Math.Max(1, Device(1.5f))); px++)
                for (var c = 0; c < 4; c++) data[(py * width + px) * 4 + c] = c < 3 ? (byte)(Accent[c] * 255f) : (byte)255;
        }

        var shown = all.Skip(first).Take(rows).ToArray();
        var names = shown.Select(s => One(s.Text)).ToArray();
        var values = shown.Select(s => s.Value.Length == 0 ? null : One(s.Value)).ToArray();
        // Columns, but no name or value takes the room of what follows it.
        var valueX = lineX + MathF.Min(room * 0.45f, names.Select(static l => (float)l.Width).DefaultIfEmpty().Max()) + ColumnGap;
        var hintX = values.Any(static l => l is not null) ? valueX + MathF.Min(room * 0.2f, values.Max(static l => (float)(l?.Width ?? 0.0))) + ColumnGap : valueX;
        for (var i = 0; i < shown.Length; i++)
        {
            var rowY = listAt + PadY + i * LineHeight;
            var picked = first + i == console.Picked;
            if (picked) Fill(rowY, rowY + LineHeight, 38, 72, 118, 250);
            Draw(names[i], lineX, rowY, Typed);
            if (values[i] is { } value) Draw(value, valueX, rowY, Accent);
            if (shown[i].Hint.Length > 0) Draw(One(shown[i].Hint), hintX, rowY, picked ? Said : Quiet);
        }
        if (more) Draw(One($"{all.Count} in all"), lineX, listAt + PadY + rows * LineHeight, Quiet);
        return new ScreenPicture(0, Device(top), width, height, data);
    }

    private IGpuRenderPipeline PipelineOf(GpuTextureFormat format)
    {
        if (_pipelines.TryGetValue(format, out var known)) return known;
        var device = _session.Device;
        _shaderModule ??= device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "screen messages", Code = ShaderCode });
        var over = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha);
        var made = device.CreateRenderPipeline(new GpuRenderPipelineDescriptor
        {
            Label = "screen messages",
            Layout = null,
            Vertex = new GpuVertexState { Module = _shaderModule, EntryPoint = "vs" },
            Fragment = new GpuFragmentState
            {
                Module = _shaderModule,
                EntryPoint = "fs",
                Targets =
                [
                    new GpuColorTargetState
                    {
                        Format = format,
                        Blend = new GpuBlendState { Color = over, Alpha = over },
                    },
                ],
            },
        });
        _pipelines[format] = made;
        return made;
    }

    private List<(string Text, float[] Color)> ReadMessages(string? windowId)
    {
        var src = _world.GetObjectResource<IScreenMessages>(CoreResources.ScreenMessages)?.Read();
        var list = new List<(string, float[])>();
        if (src is null) return list;
        foreach (var m in src)
        {
            if (windowId is null || m.Window is null || string.Equals(m.Window, windowId, StringComparison.Ordinal))
                list.Add((m.Text, [m.Color.R, m.Color.G, m.Color.B]));
        }
        return list;
    }

    private static string BuildCacheKey(
        List<(string Text, float[] Color)> messages,
        uint width,
        uint height,
        ScreenLayout layout,
        int revision)
    {
        var sb = new StringBuilder();
        sb.Append(width).Append('x').Append(height).Append('|').Append(revision).Append('|');
        sb.Append(layout.Scale?.ToString("R", CultureInfo.InvariantCulture) ?? "1").Append(',');
        sb.Append(layout.InsetTop?.ToString("R", CultureInfo.InvariantCulture) ?? "").Append(',');
        sb.Append(layout.InsetRight?.ToString("R", CultureInfo.InvariantCulture) ?? "").Append(',');
        sb.Append(layout.InsetBottom?.ToString("R", CultureInfo.InvariantCulture) ?? "").Append(',');
        sb.Append(layout.InsetLeft?.ToString("R", CultureInfo.InvariantCulture) ?? "");
        foreach (var (text, color) in messages)
        {
            sb.Append('|').Append(text).Append(':');
            foreach (var c in color) sb.Append(c.ToString("R", CultureInfo.InvariantCulture)).Append(',');
        }
        return sb.ToString();
    }

    // It takes the place of the messages while it is open.
    private DevConsole? OpenConsole => _world.FindObjectResource<DevConsole>(DevConsole.Resource) is { Window: not null } console ? console : null;

    private Shown? PictureOf(RenderWindow window, IGpuTexture target)
    {
        var console = OpenConsole is { } open && string.Equals(open.Window, window.Id, StringComparison.Ordinal) ? open : null;
        var messages = console is null ? ReadMessages(window.Id) : [];
        _made.TryGetValue(window.Id, out var last);
        if (console is null && messages.Count == 0 && last?.Picture is null) return null;

        var engine = _text.Engine;
        if (engine is null) _ = _text.LoadAsync();

        var custom = _layouts.TryGetValue(window.Id, out var l) ? l : null;
        var scale = custom?.Scale ?? MathF.Max(1f, (float)(window.Presented?.ScaleFactor ?? 1.0));
        var effective = new ScreenLayout(scale, custom?.InsetTop, custom?.InsetRight, custom?.InsetBottom, custom?.InsetLeft);
        var key = $"{console?.Revision}#{BuildCacheKey(messages, target.Width, target.Height, effective, engine?.Revision ?? -1)}";
        if (last is not null && string.Equals(last.Key, key, StringComparison.Ordinal)) return last.Picture;

        if (last?.Picture is { } oldPic)
        {
            oldPic.Texture.Destroy();
            oldPic.Texture.Dispose();
        }
        Shown? shown = null;
        if (engine is not null && (console is not null || messages.Count > 0))
        {
            var drawn = console is not null
                ? ComposeConsole((t, s, o) => engine.Layout(t, s, o), _text.Rasterize, console, (int)target.Width, (int)target.Height, effective)
                : Compose(
                (t, s, o) => engine.Layout(t, s, o),
                _text.Rasterize,
                messages,
                (int)target.Width,
                (int)target.Height,
                effective);
            if (drawn is not null)
            {
                var tex = _session.CreateTexture(new GpuTextureDescriptor
                {
                    Label = $"screen messages {window.Id}",
                    Size = new GpuExtent3D((uint)drawn.Width, (uint)drawn.Height, 1),
                    Format = GpuTextureFormat.Rgba8Unorm,
                    Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
                });
                _session.Device.Queue.WriteTexture(
                    new GpuTexelCopyTextureInfo { Texture = tex },
                    drawn.Data,
                    new GpuTexelCopyBufferLayout { BytesPerRow = (uint)(drawn.Width * 4) },
                    new GpuExtent3D((uint)drawn.Width, (uint)drawn.Height, 1));
                shown = new Shown(tex, drawn.X, drawn.Y);
            }
        }
        _made[window.Id] = new Cached(key, shown);
        return shown;
    }

    public void Draw(IEnumerable<(RenderWindow Window, IGpuTexture Target, bool Rendered)> targets)
    {
        IGpuCommandEncoder? encoder = null;
        List<IDisposable>? transients = null;
        var device = _session.Device;
        try
        {
            foreach (var (window, target, rendered) in targets)
            {
                var shown = PictureOf(window, target);
                if (shown is null) continue;
                var pipeline = PipelineOf(target.Format);
                encoder ??= device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "screen messages" });
                using var pass = encoder.BeginRenderPass(new GpuRenderPassDescriptor
                {
                    ColorAttachments =
                    [
                        new GpuRenderPassColorAttachment
                        {
                            View = target.CreateView(),
                            LoadOp = rendered ? GpuLoadOp.Load : GpuLoadOp.Clear,
                            StoreOp = GpuStoreOp.Store,
                        },
                    ],
                });
                pass.SetViewport(shown.X, shown.Y, shown.Texture.Width, shown.Texture.Height, 0f, 1f);
                pass.SetPipeline(pipeline);
                var bg = device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = pipeline.GetBindGroupLayout(0),
                    Entries = [GpuBindGroupEntry.FromTextureView(0, shown.Texture.CreateView())],
                });
                (transients ??= []).Add(bg);
                pass.SetBindGroup(0, bg);
                pass.Draw(3);
                pass.End();
            }
            if (encoder is not null)
            {
                using var cmd = encoder.Finish();
                device.Queue.Submit([cmd]);
            }
        }
        finally
        {
            encoder?.Dispose();
            if (transients is not null)
            {
                for (var i = 0; i < transients.Count; i++)
                    transients[i].Dispose();
            }
        }
    }

    public void Forget(string windowId)
    {
        if (_made.Remove(windowId, out var c) && c.Picture is { } pic)
        {
            pic.Texture.Destroy();
            pic.Texture.Dispose();
        }
    }

    public async Task ReadyAsync()
    {
        if (OpenConsole is null && ReadMessages(null).Count == 0) return;
        await _text.LoadAsync().ConfigureAwait(false);
        if (_text.Engine is { } eng)
            await eng.SettledAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        foreach (var c in _made.Values)
        {
            if (c.Picture is { } pic)
            {
                pic.Texture.Destroy();
                pic.Texture.Dispose();
            }
        }
        _made.Clear();
        foreach (var p in _pipelines.Values) p.Dispose();
        _pipelines.Clear();
        _shaderModule?.Dispose();
        _shaderModule = null;
    }

    public static InspectionMethodDefinition SetScreenLayoutMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_screen_layout",
        "Sets where screen.print messages go in a Window (`main` by default): logical scale and edge insets. The World is unchanged.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string", ["default"] = "main" },
                ["scale"] = new JsonObject { ["type"] = "number", ["exclusiveMinimum"] = 0 },
                ["inset"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["top"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                        ["right"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                        ["bottom"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                        ["left"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                    },
                    ["additionalProperties"] = false,
                },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var state = Renderer.StateOf(ctx.App);
            var win = state.Windows.GetOrThrow(args.String("window"));
            var inset = args.ObjectOrNull("inset");
            state.ScreenLayouts[win.Id] = new ScreenLayout(
                args.FloatOrNull("scale"),
                inset?.FloatOrNull("top"),
                inset?.FloatOrNull("right"),
                inset?.FloatOrNull("bottom"),
                inset?.FloatOrNull("left"));
            return new JsonObject();
        });
}
