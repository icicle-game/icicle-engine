using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.IO;
using Icicle.Render;
using Icicle.Render.Upscale;
using Icicle.WebGpu.Native;

namespace Icicle.Host.Native;

/// <summary>Configuration options for constructing a <see cref="NativeHost"/>.</summary>
public sealed record NativeHostOptions
{
    public string Name { get; init; } = "native";
    public string? Root { get; init; }
    /// <summary>Optional extra root directory allowed for <see cref="NativeHost.WriteImageAsync"/> (e.g. CLI <c>--out</c>).</summary>
    public string? ImageOutRoot { get; init; }
    public bool SharedMemory { get; init; } = true;
    public bool Threads { get; init; } = true;
    public bool CanBlock { get; init; } = true;
    public int? CoreBudget { get; init; }
    public string GpuBackend { get; init; } = "vulkan";
    public IHostFiles? Files { get; init; }
    public bool AssignIds { get; init; }
    public IHostInput? Input { get; init; }
    public IHostAudio? Audio { get; init; }
    public IHostStorage? Storage { get; init; }
    public Func<double>? Clock { get; init; }
    public double? TimeOrigin { get; init; }
    public Func<Task<IGpuDevice>>? GpuDevice { get; init; }
    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets { get; init; }
    public IWindowTextures? WindowTextures { get; init; }
    public Func<uint, Task<HostFontFile?>>? FontFallback { get; init; }
    public INativeUpscaler? Upscaler { get; init; }
}

/// <summary>Read-only lookup for offscreen Window Textures shared across Apps on one GPU device.</summary>
public interface IWindowTextures
{
    IGpuTexture? Get(string appId, string window);
}

/// <summary>Native .NET <see cref="IHost"/> backed by Vulkan WebGPU and shared-memory threads.</summary>
public sealed class NativeHost : IHost
{
    private readonly long _startTicks = Stopwatch.GetTimestamp();
    private readonly Func<double>? _clock;
    private readonly string? _root;
    private readonly RootFs? _rootFs;
    private readonly RootFs? _imageOutFs;
    private readonly bool _customFiles;

    public NativeHost(NativeHostOptions? options = null)
    {
        var opts = options ?? new NativeHostOptions();
        Name = opts.Name;
        SharedMemory = opts.SharedMemory;
        Threads = opts.Threads;
        CanBlock = opts.CanBlock;
        CoreBudget = opts.CoreBudget ?? Math.Max(1, Environment.ProcessorCount);
        GpuBackend = opts.GpuBackend;
        _root = opts.Root is not null ? Path.GetFullPath(opts.Root) : null;
        _rootFs = _root is not null ? new RootFs(_root, new RootFsOptions(Label: "Project root")) : null;
        _imageOutFs = !string.IsNullOrEmpty(opts.ImageOutRoot)
            ? new RootFs(Path.GetFullPath(opts.ImageOutRoot), new RootFsOptions(Label: "Output directory"))
            : null;
        _customFiles = opts.Files is not null;
        Files = opts.Files ?? (opts.Root is not null ? AssetMounts.CreateNativeFiles(opts.Root) : null);
        AssignIds = opts.AssignIds;
        Input = opts.Input;
        Audio = opts.Audio;
        Storage = opts.Storage;
        _clock = opts.Clock;
        TimeOrigin = opts.TimeOrigin;
        GpuDevice = opts.GpuDevice;
        PresentationTargets = opts.PresentationTargets;
        WindowTextures = opts.WindowTextures;
        FontFallback = opts.FontFallback;
        Upscaler = opts.Upscaler;
    }

    public string Name { get; }
    public bool SharedMemory { get; }
    public bool Threads { get; }
    public bool CanBlock { get; }
    public int CoreBudget { get; }
    public string GpuBackend { get; }
    public double? TimeOrigin { get; }
    public IHostFiles? Files { get; }
    public bool AssignIds { get; }
    public IHostInput? Input { get; }
    public IHostAudio? Audio { get; }
    public IHostStorage? Storage { get; }
    public Func<Task<IGpuDevice>>? GpuDevice { get; }
    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets { get; }
    public IWindowTextures? WindowTextures { get; }
    public Func<uint, Task<HostFontFile?>>? FontFallback { get; }
    public INativeUpscaler? Upscaler { get; }

    public double? Now() =>
        _clock is not null
            ? _clock()
            : Stopwatch.GetElapsedTime(_startTicks).TotalMilliseconds;

    /// <summary>Encodes <paramref name="image"/> as PNG and writes it atomically within the configured root or <see cref="NativeHostOptions.ImageOutRoot"/>.</summary>
    public Task WriteImageAsync(string path, RgbaImage image, CancellationToken cancellationToken = default)
    {
        if (!_customFiles && _rootFs is not null && _root is not null)
        {
            string target;
            try
            {
                target = _rootFs.Inside(path);
            }
            catch (ArgumentOutOfRangeException) when (_imageOutFs is not null)
            {
                target = _imageOutFs.Inside(Path.GetFullPath(path, _root));
            }
            return AtomicFile.WriteWholeAsync(target, NativePng.Encode(image), cancellationToken);
        }
        if (Files is null)
            throw new IcicleError(IcicleErrorCodes.BadState, "The Native Host has no Files root configured.");
        return Files.WriteAsync(path, NativePng.Encode(image), cancellationToken);
    }
}

/// <summary>Shared <see cref="IRenderHost"/> adapter wrapping a <see cref="NativeHost"/> with cached image/font callbacks and native upscaler forwarding.</summary>
public sealed class NativeRenderHostAdapter : IRenderHost
{
    private readonly NativeHost _inner;

    public NativeRenderHostAdapter(NativeHost inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        WriteImageAsync = inner.Files is null
            ? null
            : (path, image) => inner.WriteImageAsync(path, new RgbaImage(image.Width, image.Height, image.Pixels));
        FallbackFontAsync = inner.FontFallback is null
            ? null
            : text => !string.IsNullOrEmpty(text) && Rune.DecodeFromUtf16(text, out var rune, out _) == System.Buffers.OperationStatus.Done
                ? inner.FontFallback((uint)rune.Value)
                : Task.FromResult<HostFontFile?>(null);
    }

    public static IHost Wrap(NativeHost host) => new NativeRenderHostAdapter(host);

    public string? Name => _inner.Name;
    public bool SharedMemory => _inner.SharedMemory;
    public bool Threads => _inner.Threads;
    public bool CanBlock => _inner.CanBlock;
    public int CoreBudget => _inner.CoreBudget;
    public double? Now() => _inner.Now();
    public double? TimeOrigin => _inner.TimeOrigin;
    public IHostFiles? Files => _inner.Files;
    public bool AssignIds => _inner.AssignIds;
    public IHostInput? Input => _inner.Input;
    public IHostAudio? Audio => _inner.Audio;
    public IHostStorage? Storage => _inner.Storage;
    public Func<Task<IGpuDevice>>? SharedDeviceFactory => _inner.GpuDevice;
    public string GpuBackend => _inner.GpuBackend;
    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets => _inner.PresentationTargets;
    public Func<string, Icicle.Render.Extract.RgbaImage, Task>? WriteImageAsync { get; }
    public Func<string, Task<HostFontFile?>>? FallbackFontAsync { get; }
    public INativeUpscaler? Upscaler => _inner.Upscaler;
}

/// <summary>Process-wide cache for native Vulkan <see cref="INativeGpu"/> instances by adapter preference.</summary>
public static class NativeGpuFactory
{
    private static readonly ConcurrentDictionary<GpuAdapterPreference, INativeGpu> Cache = new();

    public static INativeGpu Create(GpuAdapterPreference adapter = GpuAdapterPreference.Software)
    {
        try
        {
            return Cache.GetOrAdd(adapter, static pref => NativeWebGpu.CreateNativeGpu(pref));
        }
        catch (Exception ex) when (ex is not IcicleError)
        {
            throw new IcicleError(
                IcicleErrorCodes.Gpu,
                $"Cannot initialize native WebGPU ({adapter}): {ex.Message}",
                innerException: ex);
        }
    }
}

/// <summary>
/// Lazy singleton <see cref="IGpuDevice"/> lender requesting all adapter features;
/// forgets the cached device on creation failure or <see cref="IGpuDevice.Lost"/> so the next call recreates it.
/// </summary>
public static class SharedGpuDevice
{
    public static Func<Task<IGpuDevice>> Create(IGpu gpu)
    {
        ArgumentNullException.ThrowIfNull(gpu);
        var gate = new Lock();
        Task<IGpuDevice>? current = null;

        void Forget(Task<IGpuDevice> made)
        {
            lock (gate)
            {
                if (ReferenceEquals(current, made))
                    current = null;
            }
        }

        async Task<IGpuDevice> MakeAsync()
        {
            var adapter = await gpu.RequestAdapterAsync().ConfigureAwait(false)
                ?? throw new IcicleError(IcicleErrorCodes.Gpu, "No WebGPU adapter is available.");
            try
            {
                return await adapter.RequestDeviceAsync(new GpuDeviceDescriptor
                {
                    RequiredFeatures = [.. adapter.Features],
                    RequiredLimits = GpuSession.BuildRequiredLimits(adapter),
                }).ConfigureAwait(false);
            }
            finally
            {
                adapter.Dispose();
            }
        }

        return () =>
        {
            lock (gate)
            {
                if (current is not null)
                    return current;
                var made = MakeAsync();
                current = made;
                _ = made.ContinueWith(
                    t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            _ = t.Result.Lost.ContinueWith(
                                _ => Forget(made),
                                CancellationToken.None,
                                TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default);
                        }
                        else
                        {
                            Forget(made);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return made;
            }
        };
    }

    public static Func<Task<IGpuDevice>> CreateSharedGpuDevice(IGpu gpu) => Create(gpu);
}

/// <summary>Offscreen <see cref="IPresentationTarget"/> holding a shared <c>rgba8unorm</c> texture.</summary>
public sealed class WindowTextureTarget : IPresentationTarget
{
    private const GpuTextureUsage DefaultUsage =
        GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding | GpuTextureUsage.CopySrc;

    private readonly Lock _gate = new();
    private IGpuDevice? _device;
    private IGpuTexture? _texture;
    private uint _width;
    private uint _height;
    private float _scaleFactor = 1f;

    public uint Width => _width;
    public uint Height => _height;
    public float ScaleFactor => _scaleFactor;
    public GpuTextureFormat Format => GpuTextureFormat.Rgba8Unorm;

    public IGpuTexture? Texture
    {
        get
        {
            lock (_gate) return _texture;
        }
    }

    public void Resize(uint width, uint height, float scaleFactor = 1f)
    {
        lock (_gate)
        {
            _width = width;
            _height = height;
            if (scaleFactor > 0f)
                _scaleFactor = scaleFactor;
        }
    }

    public void Configure(IGpuDevice device, GpuTextureUsage usage = GpuTextureUsage.RenderAttachment)
    {
        ArgumentNullException.ThrowIfNull(device);
        lock (_gate)
        {
            // Keep the previous build's last frame until the rebuilt App renders its first frame.
            if (ReferenceEquals(_device, device))
                return;
            DropLocked();
            _device = device;
        }

        _ = device.Lost.ContinueWith(
            _ =>
            {
                lock (_gate)
                {
                    if (!ReferenceEquals(_device, device))
                        return;
                    _device = null;
                    _texture = null;
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void Unconfigure()
    {
        lock (_gate)
        {
            DropLocked();
            _device = null;
        }
    }

    public IGpuTexture GetCurrentTexture()
    {
        lock (_gate)
        {
            if (_device is null)
                throw new InvalidOperationException("The Window Texture is not configured.");
            if (_texture is null || _texture.Width != _width || _texture.Height != _height)
            {
                DropLocked();
                _texture = _device.CreateTexture(new GpuTextureDescriptor
                {
                    Label = "window-texture",
                    Size = new GpuExtent3D(_width, _height, 1),
                    Format = GpuTextureFormat.Rgba8Unorm,
                    Usage = DefaultUsage,
                });
            }
            return _texture;
        }
    }

    public void Present() { }

    private void DropLocked()
    {
        _texture?.Destroy();
        _texture?.Dispose();
        _texture = null;
    }
}

/// <summary>Dictionary that creates a <see cref="WindowTextureTarget"/> on demand for any Window id.</summary>
public sealed class OnDemandTargets : IReadOnlyDictionary<string, IPresentationTarget>
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, WindowTextureTarget> _targets = new(StringComparer.Ordinal);

    public WindowTextureTarget GetOrCreate(string window)
    {
        ArgumentException.ThrowIfNullOrEmpty(window);
        lock (_gate)
        {
            if (!_targets.TryGetValue(window, out var target))
            {
                target = new WindowTextureTarget();
                _targets[window] = target;
            }
            return target;
        }
    }

    public IGpuTexture? GetTexture(string window)
    {
        lock (_gate)
        {
            return _targets.TryGetValue(window, out var target) ? target.Texture : null;
        }
    }

    public void ReleaseAll()
    {
        WindowTextureTarget[] all;
        lock (_gate)
        {
            all = [.. _targets.Values];
            _targets.Clear();
        }
        foreach (var t in all) t.Unconfigure();
    }

    public IPresentationTarget this[string key] => GetOrCreate(key);
    public IEnumerable<string> Keys { get { lock (_gate) return [.. _targets.Keys]; } }
    public IEnumerable<IPresentationTarget> Values { get { lock (_gate) return [.. _targets.Values]; } }
    public int Count { get { lock (_gate) return _targets.Count; } }

    public bool ContainsKey(string key) => !string.IsNullOrEmpty(key);

    public bool TryGetValue(string key, out IPresentationTarget value)
    {
        value = GetOrCreate(key);
        return true;
    }

    public IEnumerator<KeyValuePair<string, IPresentationTarget>> GetEnumerator()
    {
        KeyValuePair<string, IPresentationTarget>[] snapshot;
        lock (_gate)
        {
            snapshot = _targets.Select(static kv => new KeyValuePair<string, IPresentationTarget>(kv.Key, kv.Value)).ToArray();
        }
        return ((IEnumerable<KeyValuePair<string, IPresentationTarget>>)snapshot).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Manages shared offscreen Window Textures across hosted Apps on one GPU device.</summary>
public sealed class WindowTextures : IWindowTextures
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, OnDemandTargets> _apps = new(StringComparer.Ordinal);

    public IGpuTexture? Get(string appId, string window)
    {
        OnDemandTargets? targets;
        lock (_gate) _apps.TryGetValue(appId, out targets);
        return targets?.GetTexture(window);
    }

    public OnDemandTargets PresentationTargets(string appId)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        lock (_gate)
        {
            if (!_apps.TryGetValue(appId, out var targets))
            {
                targets = new OnDemandTargets();
                _apps[appId] = targets;
            }
            return targets;
        }
    }

    public void Release(string appId)
    {
        OnDemandTargets? targets;
        lock (_gate)
        {
            if (!_apps.Remove(appId, out targets))
                return;
        }
        targets.ReleaseAll();
    }
}

internal static class JsonNodeRead
{
    public static bool TryGetString(System.Text.Json.Nodes.JsonNode? node, out string value)
    {
        if (node is System.Text.Json.Nodes.JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        value = string.Empty;
        return false;
    }

    public static bool TryGetBool(System.Text.Json.Nodes.JsonNode? node, out bool value)
    {
        if (node is System.Text.Json.Nodes.JsonValue jv && jv.TryGetValue<bool>(out var b))
        {
            value = b;
            return true;
        }
        value = false;
        return false;
    }
}
