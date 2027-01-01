using System.Diagnostics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Features;

namespace Icicle.Render;

/// <summary>
/// The logo and the name of the engine, which a published Game shows while it starts. They are there before the App is,
/// stay until its first picture is whole, and then fade while it goes on.
/// </summary>
public sealed class SplashScreen : IDisposable
{
    /// <summary>It stays at least this long, so that nobody sees it flash by.</summary>
    public static readonly TimeSpan Shortest = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan Fade = TimeSpan.FromSeconds(0.4);
    private static readonly TimeSpan BetweenDraws = TimeSpan.FromMilliseconds(30);

    // The shapes and colors of the logo file, in its own units.
    private const string Shader = """
struct Screen { size: vec2f, cover: f32, unused: f32 }
@group(0) @binding(0) var<uniform> screen: Screen;

const LOGO = vec2f(725.0, 256.0);
const ICE = vec3f(0.357, 0.737, 0.961);
const SNOW = vec3f(0.918, 0.949, 0.973);

// How far outside an icicle p is: it hangs from top, half as wide as wide there, and ends in a round tip.
fn icicle(p: vec2f, wide: f32, top: f32, tip: f32, round: f32) -> f32 {
  let q = vec2f(abs(p.x), p.y);
  let root = vec2f(wide, top);
  let side = vec2f(round * 0.99, tip) - root;
  let along = dot(q - root, side) / dot(side, side);
  let beside = dot(q - root, normalize(vec2f(side.y, -side.x)));
  let body = select(beside, length(q - vec2f(0.0, tip)) - round, along > 1.0);
  return max(body, top - p.y);
}

fn ring(p: vec2f) -> f32 { return abs(length(p) - 40.0) - 13.0; }

fn letter_c(p: vec2f) -> f32 { return max(ring(p), dot(vec2f(p.x, abs(p.y)), vec2f(0.6946, -0.7194))); }

fn letter_e(p: vec2f) -> f32 {
  let bow = max(ring(p), min(p.y, dot(p, vec2f(0.6946, -0.7194))));
  let bar = abs(p - vec2f(6.5, 0.0)) - vec2f(46.5, 13.0);
  return min(bow, max(bar.x, bar.y));
}

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let shown = min(screen.size.x * 0.36, screen.size.y * 1.1);
  let unit = LOGO.x / shown;
  let p = (in.uv - 0.5) * screen.size * unit + 0.5 * LOGO;
  var color = vec3f(0.051, 0.063, 0.082);

  let corner = abs(p - 128.0) - 68.0;
  let tile = length(max(corner, vec2f(0.0))) + min(max(corner.x, corner.y), 0.0) - 60.0;
  let near = icicle(p - vec2f(96.0, 0.0), 40.0, -10.0, 206.0, 6.0);
  let far = icicle(p - vec2f(181.0, 0.0), 33.0, -10.0, 130.2, 6.0);
  var blue = mix(vec3f(0.345, 0.741, 0.969), vec3f(0.102, 0.478, 0.824), clamp(p.y / 256.0, 0.0, 1.0));
  blue = mix(blue, vec3f(1.0), 0.8 * inside(far, unit));
  blue = mix(blue, vec3f(1.0), inside(near, unit));
  color = mix(color, blue, inside(tile, unit));

  let w = (p - vec2f(290.0, 24.0)) / 0.86;
  var ice = min(length(w - vec2f(31.0, 44.0)), length(w - vec2f(184.0, 44.0))) - 14.56;
  ice = min(ice, icicle(w - vec2f(31.0, 0.0), 13.0, 74.0, 208.8, 3.2));
  ice = min(ice, icicle(w - vec2f(184.0, 0.0), 13.0, 74.0, 252.8, 3.2));
  ice = min(ice, icicle(w - vec2f(337.0, 0.0), 13.0, 14.0, 228.8, 3.2));
  let snow = min(min(letter_c(w - vec2f(117.0, 127.0)), letter_c(w - vec2f(270.0, 127.0))), letter_e(w - vec2f(423.0, 127.0)));
  color = mix(color, ICE, inside(ice, unit / 0.86));
  color = mix(color, SNOW, inside(snow, unit / 0.86));
  return vec4f(color, 1.0) * screen.cover;
}

// How much of the pixel is inside, at that many units a pixel.
fn inside(distance: f32, unit: f32) -> f32 { return clamp(0.5 - distance / unit, 0.0, 1.0); }
""" + FullscreenPass.VertexShader;

    private readonly IGpuDevice _device;
    private readonly IPresentationTarget _target;
    private readonly Stopwatch _shown = new();
    private readonly IGpuShaderModule _module;
    private readonly IGpuBuffer _screen;
    private (GpuTextureFormat Format, IGpuRenderPipeline Pipeline, IGpuBindGroup Bindings)? _made;
    private Stopwatch? _fading;
    private bool _covers;

    public SplashScreen(IPresentationTarget target, IGpuDevice device) : this(device, target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Configure(device);
    }

    private SplashScreen(IGpuDevice device, IPresentationTarget target)
    {
        ArgumentNullException.ThrowIfNull(device);
        (_target, _device) = (target, device);
        _module = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "splash screen", Code = Shader });
        _screen = device.CreateBuffer(new GpuBufferDescriptor { Label = "splash screen", Size = 16, Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst });
    }

    /// <summary>One for another device, in the same window, which its renderer has set up already.</summary>
    internal SplashScreen Another(IGpuDevice device) => new(device, _target);

    /// <summary>Puts it in the window; nothing while the window has no size.</summary>
    public void Present()
    {
        if (_target.TryGetCurrentTexture() is not { } picture) return;
        Draw(picture, 1f);
        _target.Present();
        if (!_shown.IsRunning) _shown.Start();
    }

    /// <summary>
    /// Keeps it in the window until <paramref name="loaded"/> is done, also in vain, but at least for <see cref="Shortest"/>.
    /// It ends early when <paramref name="open"/>, which is asked before each draw, says that the window closes.
    /// </summary>
    public async Task HoldAsync(Task loaded, Func<bool> open)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(open);
        _shown.Start();
        while (open() && (_shown.Elapsed < Shortest || !loaded.IsCompleted))
        {
            Present();
            // On the thread of the caller: on a phone the surface is for that one alone.
            await Task.Delay(BetweenDraws);
        }
    }

    /// <summary>
    /// To call before the first Step of <paramref name="app"/>, and of one that takes its place before this is done: covers it until its
    /// <see cref="FirstPicture"/> is whole, which is when this is done, and then fades until it is gone.
    /// </summary>
    public Task FadeOverAsync(App app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.World.FindObjectResource<Renderer>(Renderer.Resource) is { } renderer)
        {
            var state = Renderer.StateOf(renderer);
            // An App takes the one that covers it along when it ends.
            state.SplashScreen = _covers ? Another(state.Session.Device) : this;
            _covers = true;
        }
        else if (!_covers) Dispose();
        return FirstPicture.WholeAsync(app);
    }

    /// <summary>Begins to fade: the picture under it is whole.</summary>
    internal void Uncover() => _fading = Stopwatch.StartNew();

    /// <summary>Draws it over <paramref name="picture"/> and tells whether any of it is left for the next one.</summary>
    internal bool DrawFading(IGpuTexture picture)
    {
        var left = _fading is { } fading ? 1f - (float)(fading.Elapsed / Fade) : 1f;
        if (left <= 0f) return false;
        Draw(picture, left);
        return true;
    }

    /// <param name="cover">How much it hides of what <paramref name="picture"/> shows, 1 all of it.</param>
    internal void Draw(IGpuTexture picture, float cover)
    {
        _device.Queue.WriteBuffer(_screen, 0, MemoryMarshal.AsBytes([(float)picture.Width, picture.Height, cover, 0f]));
        if (_made?.Format != picture.Format) Make(picture.Format);
        using var view = picture.CreateView();
        using var encoder = _device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "splash screen" });
        using (var pass = encoder.BeginRenderPass(new GpuRenderPassDescriptor
        {
            ColorAttachments = [new GpuRenderPassColorAttachment { View = view, LoadOp = cover < 1f ? GpuLoadOp.Load : GpuLoadOp.Clear, StoreOp = GpuStoreOp.Store }],
        }))
        {
            pass.SetPipeline(_made!.Value.Pipeline);
            pass.SetBindGroup(0, _made.Value.Bindings);
            pass.Draw(3);
            pass.End();
        }
        using var commands = encoder.Finish();
        _device.Queue.Submit([commands]);
    }

    private void Make(GpuTextureFormat format)
    {
        Unmake();
        var over = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha);
        var pipeline = _device.CreateRenderPipeline(new GpuRenderPipelineDescriptor
        {
            Label = "splash screen",
            Layout = null,
            Vertex = new GpuVertexState { Module = _module, EntryPoint = "vs" },
            Fragment = new GpuFragmentState
            {
                Module = _module,
                EntryPoint = "fs",
                Targets = [new GpuColorTargetState { Format = format, Blend = new GpuBlendState { Color = over, Alpha = over } }],
            },
        });
        _made = (format, pipeline, _device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Layout = pipeline.GetBindGroupLayout(0),
            Entries = [GpuBindGroupEntry.FromBuffer(0, _screen)],
        }));
    }

    private void Unmake()
    {
        _made?.Bindings.Dispose();
        _made?.Pipeline.Dispose();
        _made = null;
    }

    public void Dispose()
    {
        Unmake();
        _screen.Dispose();
        _module.Dispose();
    }
}
