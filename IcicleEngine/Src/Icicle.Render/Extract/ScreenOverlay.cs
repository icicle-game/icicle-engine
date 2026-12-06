using System.Globalization;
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
/// Renders <see cref="IScreenMessages"/> onto window targets outside <see cref="RenderGraph"/>
/// so Graph Snapshots are identical with or without screen messages.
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

            foreach (var g in chip.Layout.Glyphs)
            {
                var pen = (PadX + (float)g.X) * scale;
                var quarters = (int)MathF.Round(pen * 4f);
                var size26_6 = (uint)Math.Max(1, (int)MathF.Round((float)g.Size * scale * 64f));
                var glyph = rasterizeFn(g.Instance, (uint)g.Glyph, size26_6, (uint)(quarters & 3));
                var x0 = (quarters >> 2) + glyph.Left;
                var y0 = Device(chip.Y + PadY + (float)g.Y) - glyph.Top;
                for (var gy = 0; gy < glyph.Height; gy++)
                {
                    var py = y0 + gy;
                    if (py < 0 || py >= height) continue;
                    for (var gx = 0; gx < glyph.Width; gx++)
                    {
                        var px = x0 + gx;
                        if (px < 0 || px >= xEnd) continue;
                        var cov = glyph.Coverage[gy * glyph.Width + gx];
                        if (cov == 0) continue;
                        var a = cov / 255f;
                        var inv = 1f - a;
                        var at = (py * width + px) * 4;
                        for (var c = 0; c < 4; c++)
                        {
                            var over = c < 3 && c < chip.Color.Length ? chip.Color[c] * 255f : 255f;
                            data[at + c] = (byte)Math.Clamp((int)MathF.Round(over * a + data[at + c] * inv), 0, 255);
                        }
                    }
                }
            }
        }
        return new ScreenPicture(Device(left), Device(top), width, height, data);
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

    private Shown? PictureOf(RenderWindow window, IGpuTexture target)
    {
        var messages = ReadMessages(window.Id);
        _made.TryGetValue(window.Id, out var last);
        if (messages.Count == 0 && last?.Picture is null) return null;

        var engine = _text.Engine;
        if (engine is null) _ = _text.LoadAsync();

        var custom = _layouts.TryGetValue(window.Id, out var l) ? l : null;
        var scale = custom?.Scale ?? MathF.Max(1f, (float)(window.Presented?.ScaleFactor ?? 1.0));
        var effective = new ScreenLayout(scale, custom?.InsetTop, custom?.InsetRight, custom?.InsetBottom, custom?.InsetLeft);
        var key = BuildCacheKey(messages, target.Width, target.Height, effective, engine?.Revision ?? -1);
        if (last is not null && string.Equals(last.Key, key, StringComparison.Ordinal)) return last.Picture;

        if (last?.Picture is { } oldPic)
        {
            oldPic.Texture.Destroy();
            oldPic.Texture.Dispose();
        }
        Shown? shown = null;
        if (engine is not null && messages.Count > 0)
        {
            var drawn = Compose(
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
        if (ReadMessages(null).Count == 0) return;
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
                ["window"] = new JsonObject { ["type"] = "string" },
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
            var winId = RenderJson.OptString(args, "window") ?? "main";
            var win = state.Windows.GetOrThrow(winId);
            float? scale = null;
            if (args is not null && args.TryGetPropertyValue("scale", out var sn) && sn is not null)
            {
                if (!RenderJson.TryGetDouble(sn, out var sd) || !double.IsFinite(sd) || sd <= 0.0)
                    throw IcicleError.InvalidParams("scale", "must be a number above 0");
                scale = (float)sd;
            }
            static float? ParseSide(JsonObject? obj, string name)
            {
                if (obj is null || !obj.TryGetPropertyValue(name, out var n) || n is null) return null;
                if (!RenderJson.TryGetDouble(n, out var d) || !double.IsFinite(d) || d < 0.0)
                    throw IcicleError.InvalidParams($"inset.{name}", "must be a number >= 0");
                return (float)d;
            }
            var inset = args?["inset"] as JsonObject;
            state.ScreenLayouts[win.Id] = new ScreenLayout(
                scale,
                ParseSide(inset, "top"),
                ParseSide(inset, "right"),
                ParseSide(inset, "bottom"),
                ParseSide(inset, "left"));
            return new JsonObject();
        });
}
