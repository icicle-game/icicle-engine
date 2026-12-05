using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Upscale;

namespace Icicle.Render;

/// <summary>Host capability extension providing WebGPU access, presentation targets, and image output to <see cref="RenderPlugin"/>.</summary>
public interface IRenderHost : IHost
{
    IGpu? Gpu => null;
    /// <summary>Optional borrowed device factory shared with an outer host (e.g. desktop windowing).</summary>
    Func<Task<IGpuDevice>>? SharedDeviceFactory => null;
    string GpuBackend => "native";
    IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets => null;
    /// <summary>Optional custom PNG/image writer; falls back to <see cref="IHost.Files"/> with <see cref="PngEncoder"/>.</summary>
    Func<string, RgbaImage, Task>? WriteImageAsync => null;
    Func<string, Task<HostFontFile?>>? FallbackFontAsync => null;
    INativeUpscaler? Upscaler => null;
}
