using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Render.Extract;

/// <summary>
/// A texture a Capture draws into and reads back. It lives on the GPU Session of the render side that made it and is
/// freed there; once that side is gone, the session has already freed it. <see cref="IsLive"/> and <see cref="ReadAsync"/>
/// read the World, so call them inside a Step or between Steps.
/// </summary>
internal sealed class CaptureTarget : IDisposable
{
    private readonly World _world;
    private readonly RendererState _state;

    public CaptureTarget(World world, RendererState state, GpuTextureDescriptor descriptor)
    {
        _world = world;
        _state = state;
        Texture = state.Session.CreateTexture(descriptor);
    }

    public IGpuTexture Texture { get; }

    /// <summary>Whether the render side that made the texture is still live and still holds it.</summary>
    public bool IsLive => CaptureService.IsLive(_world, _state) && _state.Session.IsLive(Texture);

    /// <summary>
    /// Reads the texture back. The Task faults with <see cref="RendererState.LostError"/> once <see cref="IsLive"/> is false.
    /// A read nobody awaits any more, such as one whose target was freed mid-read, still has its fault observed.
    /// </summary>
    public Task<byte[]> ReadAsync(GpuTextureRegion? region = null)
    {
        var read = ReadLiveAsync(region);
        _ = read.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return read;
    }

    private async Task<byte[]> ReadLiveAsync(GpuTextureRegion? region)
    {
        if (!IsLive) throw _state.LostError();
        return await _state.Session.ReadTextureAsync(Texture, region).ConfigureAwait(false);
    }

    /// <summary>Frees the texture on its session, unless the session already has.</summary>
    public void Dispose()
    {
        if (!_state.Session.IsLive(Texture)) return;
        Texture.Destroy();
        Texture.Dispose();
    }
}
