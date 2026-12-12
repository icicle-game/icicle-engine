using Icicle.Gpu;

namespace Icicle.Host.Native;

/// <summary>The renderer retains this target across native surface replacements.</summary>
public sealed class MobileSurface(GpuTextureFormat format) : IPresentationTarget, IDisposable
{
    private IGpuCanvasContext? _canvas;
    private IGpuDevice? _device;
    private GpuTextureUsage _usage;
    private bool _configured;
    private bool _acquired;

    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public float ScaleFactor { get; private set; } = 1;
    public GpuTextureFormat Format { get; private set; } = format;

    public void Attach(IGpuCanvasContext canvas, uint width, uint height, float scale)
    {
        Detach();
        _canvas = canvas;
        try { Resize(width, height, scale); }
        catch { Detach(); throw; }
    }

    public void Resize(uint width, uint height, float scale)
    {
        if (!(scale > 0 && float.IsFinite(scale))) throw new ArgumentOutOfRangeException(nameof(scale));
        ScaleFactor = scale;
        if (Width == width && Height == height) return;
        (Width, Height) = (width, height);
        Reconfigure();
    }

    public void Detach()
    {
        try { ReleaseFrame(); }
        finally
        {
            _canvas?.Dispose();
            _canvas = null;
            Width = Height = 0;
        }
    }

    public void Configure(IGpuDevice device, GpuTextureUsage usage = GpuTextureUsage.RenderAttachment)
    {
        if (_configured && ReferenceEquals(_device, device) && _usage == usage) return;
        (_device, _usage) = (device, usage);
        Reconfigure();
    }

    private void Reconfigure()
    {
        ReleaseFrame();
        if (_canvas is null || _device is null || Width == 0 || Height == 0) return;
        _canvas.Configure(new GpuCanvasConfiguration
        {
            Device = _device, Format = Format, Usage = _usage,
            Width = Width, Height = Height, PresentMode = GpuPresentMode.Fifo,
        });
        _configured = true;
        Format = _canvas.GetConfiguration()?.Format ?? Format;
    }

    private void ReleaseFrame()
    {
        _acquired = false;
        if (!_configured) return;
        _configured = false;
        _canvas!.Unconfigure();
    }

    public void Unconfigure()
    {
        ReleaseFrame();
        _device = null;
    }

    /// <summary>Drop swapchain textures under memory pressure. Keep the live window and the borrowed device.</summary>
    public void Trim() => ReleaseFrame();

    public IGpuTexture? TryGetCurrentTexture()
    {
        if (!_configured) Reconfigure();
        if (!_configured) return null;
        try
        {
            var frame = _canvas!.GetCurrentTexture();
            _acquired = true;
            return frame;
        }
        catch (GpuSurfaceException e) when (e.IsTransient)
        {
            _acquired = false;
            if (e.Status is GpuSurfaceAcquireStatus.Outdated or GpuSurfaceAcquireStatus.Lost)
                Reconfigure();
            return null;
        }
    }

    public IGpuTexture GetCurrentTexture() => TryGetCurrentTexture() ?? throw new GpuException("No mobile surface is available.");

    public void Present()
    {
        if (!_acquired) return;
        _acquired = false;
        _canvas!.Present();
    }

    public void Dispose()
    {
        Detach();
        _device = null;
    }
}
