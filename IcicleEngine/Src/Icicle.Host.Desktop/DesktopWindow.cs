using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Host.Desktop;

public sealed record DesktopWindowOptions
{
    public string Title { get; init; } = "Icicle Desktop";
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    /// <summary>When <see langword="false"/>, creates a frameless OS window without a native titlebar.</summary>
    public bool Decorated { get; init; } = true;
    /// <summary>When <see langword="true"/>, runs GLFW hidden / null platform and presents to an offscreen texture.</summary>
    public bool Headless { get; init; }
    /// <summary>Preferred swapchain / offscreen texture format.</summary>
    public GpuTextureFormat Format { get; init; } = GpuTextureFormat.Bgra8Unorm;
    /// <summary>Optional view formats passed when configuring the surface or offscreen texture.</summary>
    public IReadOnlyList<GpuTextureFormat>? ViewFormats { get; init; }
    /// <summary>Creates a Direct Surface <see cref="IGpuCanvasContext"/> for visible X11/Win32 windows.</summary>
    public Func<NativeWindowHandleInfo, IGpuCanvasContext>? CreateSurface { get; init; }
    /// <summary>Invoked when the OS requests window close; prevents immediate <see cref="DesktopWindow.CloseRequested"/>.</summary>
    public Action? OnCloseRequest { get; init; }
}

public sealed record DesktopWindowState(
    int Width,
    int Height,
    double ScaleFactor,
    bool Maximized,
    bool Minimized,
    bool Fullscreen,
    bool Focused)
{
    public JsonObject ToJson(InputFocus? inputFocus = null)
    {
        var obj = new JsonObject
        {
            ["width"] = Width,
            ["height"] = Height,
            ["scaleFactor"] = ScaleFactor,
            ["maximized"] = Maximized,
            ["minimized"] = Minimized,
            ["fullscreen"] = Fullscreen,
            ["focused"] = Focused,
        };
        if (inputFocus is not null)
        {
            obj["inputFocus"] = new JsonObject
            {
                ["appId"] = inputFocus.AppId,
                ["window"] = inputFocus.Window,
            };
        }
        return obj;
    }
}

public sealed record WindowControlParams(
    string Action,
    int? Width = null,
    int? Height = null,
    string? Edge = null);

public sealed record PresentationSummary(int PresentedFrames, string Mode);

/// <summary>
/// Single native GLFW window (<c>id = "main"</c>) with Direct Surface presentation on X11/Win32
/// or offscreen texture fallback when headless/null, window controls, clipboard, IME, cursor,
/// pointer lock, drop coordinate attachment, and 4-slot 6-axis gamepad diffing.
/// </summary>
public sealed class DesktopWindow : IDisposable
{
    public const string WindowId = "main";
    public const int MaxGamepads = 4;

    private static readonly ConditionalWeakTable<IDesktopNativeAddon, DesktopWindow> ActiveWindows = new();
    private static readonly Lock ActiveGate = new();

    private sealed class ConfiguredState(
        IGpuDevice device,
        GpuTextureFormat format,
        GpuTextureUsage usage,
        IReadOnlyList<GpuTextureFormat>? viewFormats)
    {
        public IGpuDevice Device { get; } = device;
        public GpuTextureFormat Format { get; } = format;
        public GpuTextureUsage Usage { get; } = usage;
        public IReadOnlyList<GpuTextureFormat>? ViewFormats { get; } = viewFormats;
        public uint Width;
        public uint Height;
        public IGpuTexture? Offscreen;
    }

    private readonly IDesktopNativeAddon _addon;
    private readonly DesktopWindowThread? _thread;
    private readonly IGpuCanvasContext? _surface;
    private readonly Action? _onCloseRequest;
    private readonly GpuTextureFormat _defaultFormat;
    private readonly IReadOnlyList<GpuTextureFormat>? _defaultViewFormats;
    private readonly List<HostInputEvent> _queue = [];
    private readonly HeldInputTracker _held = new();
    private readonly GamepadTracker _gamepads = new();
    private readonly int[] _gpIds = new int[MaxGamepads];
    private readonly uint[] _gpButtons = new uint[MaxGamepads];
    private readonly float[] _gpAxes = new float[MaxGamepads * 6];

    private int _pixelWidth;
    private int _pixelHeight;
    private float _scaleFactor;
    private volatile int _presentedFrames;
    private volatile bool _closeRequested;
    private volatile bool _disposed;
    private bool _surfaceConfigured;
    private ConfiguredState? _configured;
    private (double X, double Y, int Buttons) _lastPointer;
    private GpuSurfaceAcquireStatus? _lastSkipStatus;

    private DesktopWindow(
        IDesktopNativeAddon addon,
        CreatedWindowInfo created,
        IGpuCanvasContext? surface,
        DesktopWindowOptions options,
        DesktopWindowThread? thread)
    {
        _addon = addon;
        _thread = thread;
        _surface = surface;
        _onCloseRequest = options.OnCloseRequest;
        _defaultFormat = options.Format;
        _defaultViewFormats = options.ViewFormats is null ? null : [.. options.ViewFormats];
        _pixelWidth = Math.Max(0, created.PixelWidth);
        _pixelHeight = Math.Max(0, created.PixelHeight);
        _scaleFactor = created.ScaleFactor > 0 ? (float)created.ScaleFactor : 1f;
        Created = created;
        Target = new WindowPresentationTarget(this);
        Input = new WindowHostInput(this);
    }

    public CreatedWindowInfo Created { get; }
    public IPresentationTarget Target { get; }
    public IHostInput Input { get; }
    public bool CloseRequested => _closeRequested;
    public PresentationSummary Presentation => new(_presentedFrames, _surface is not null ? "surface" : "headless");

    /// <summary>Whether <paramref name="handle"/> supports Direct Surface creation (X11 or Win32).</summary>
    public static bool SupportsSurface(NativeWindowHandleInfo handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return (string.Equals(handle.Kind, "x11", StringComparison.Ordinal) &&
                handle.DisplayHandle.Length > 0 &&
                handle.WindowHandle.Length > 0) ||
               (string.Equals(handle.Kind, "win32", StringComparison.Ordinal) &&
                handle.WindowHandle.Length > 0);
    }

    /// <summary>Opens the single native window (<c>id = "main"</c>), disposing any prior active window on <paramref name="addon"/> first.</summary>
    public static DesktopWindow Create(IDesktopNativeAddon? addon = null, DesktopWindowOptions? options = null) =>
        Create(addon, options, thread: null);

    internal static DesktopWindow Create(
        IDesktopNativeAddon? addon,
        DesktopWindowOptions? options,
        DesktopWindowThread? thread)
    {
        var native = addon ?? DesktopNativeAddon.Load();
        var opts = options ?? new DesktopWindowOptions();

        DesktopWindow? previous = null;
        lock (ActiveGate) ActiveWindows.TryGetValue(native, out previous);
        previous?.Dispose();

        return thread is not null
            ? thread.Invoke(() => CreateOnThread(native, opts, thread))
            : CreateOnThread(native, opts, thread: null);
    }

    private static DesktopWindow CreateOnThread(
        IDesktopNativeAddon native,
        DesktopWindowOptions opts,
        DesktopWindowThread? thread)
    {
        var glfwPlatform = Environment.GetEnvironmentVariable("ICICLE_GLFW_PLATFORM");
        if (!string.IsNullOrEmpty(glfwPlatform))
            native.SetEnv("ICICLE_GLFW_PLATFORM", glfwPlatform);
        else if (opts.Headless)
            native.SetEnv("ICICLE_GLFW_PLATFORM", "null");

        var created = native.CreateWindow(
            WindowId,
            opts.Title,
            opts.Width,
            opts.Height,
            opts.Decorated,
            opts.Headless);

        IGpuCanvasContext? surface = null;
        if (!opts.Headless && opts.CreateSurface is not null && SupportsSurface(created.NativeHandle))
        {
            try
            {
                surface = opts.CreateSurface(created.NativeHandle);
            }
            catch
            {
                native.DestroyWindow(WindowId);
                throw;
            }
        }

        var win = new DesktopWindow(native, created, surface, opts, thread);
        lock (ActiveGate) ActiveWindows.AddOrUpdate(native, win);
        return win;
    }

    /// <summary>Updates pixel dimensions in headless mode (ignored when backed by a Direct Surface owned by GLFW).</summary>
    public void ResizeOffscreen(int width, int height)
    {
        if (_surface is not null) return;
        _pixelWidth = Math.Max(0, width);
        _pixelHeight = Math.Max(0, height);
    }

    public DesktopWindowState State() => RunOnThread(() =>
    {
        var metrics = _addon.GetWindowMetrics(WindowId);
        var flags = _addon.GetWindowState(WindowId);
        return new DesktopWindowState(
            metrics.Width,
            metrics.Height,
            metrics.ScaleFactor,
            flags.Maximized,
            flags.Minimized,
            flags.Fullscreen,
            flags.Focused);
    });

    /// <summary>Executes one of the 8 standard <c>window.control</c> actions.</summary>
    public bool Control(WindowControlParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        // Set close without queuing so a modal OS drag loop cannot block shutdown.
        if (string.Equals(parameters.Action, "close", StringComparison.Ordinal))
        {
            _closeRequested = true;
            return true;
        }
        return RunOnThread(() => ControlOnThread(parameters));
    }

    private bool ControlOnThread(WindowControlParams parameters)
    {
        switch (parameters.Action)
        {
            case "minimize":
                return _addon.MinimizeWindow(WindowId);
            case "maximize":
                return _addon.GetWindowState(WindowId).Maximized || _addon.ToggleMaximizeWindow(WindowId);
            case "fullscreen":
                return _addon.GetWindowState(WindowId).Fullscreen || _addon.SetWindowFullscreen(WindowId, true);
            case "restore":
                return _addon.GetWindowState(WindowId).Fullscreen
                    ? _addon.SetWindowFullscreen(WindowId, false)
                    : _addon.RestoreWindow(WindowId);
            case "close":
                _closeRequested = true;
                return true;
            case "resize":
                return _addon.SetWindowSize(
                    WindowId,
                    RequirePositive("width", parameters.Width),
                    RequirePositive("height", parameters.Height));
            case "start_move":
                return _lastPointer.Buttons != 0 && _addon.StartWindowDrag(WindowId, "move");
            case "start_resize":
                if (string.IsNullOrEmpty(parameters.Edge))
                    throw IcicleError.InvalidParams("edge", "is required by start_resize");
                return _lastPointer.Buttons != 0 && _addon.StartWindowDrag(WindowId, parameters.Edge);
            default:
                throw IcicleError.InvalidParams("action", $"unknown window control action \"{parameters.Action}\"");
        }
    }

    /// <summary>Drains ready native GPU async completions without blocking; returns whether any settled.</summary>
    public bool PollGpu() =>
        !_disposed &&
        _configured?.Device is INativeGpuDevice nativeDev &&
        nativeDev.Poll();

    /// <summary>Waits for submitted work on the configured device queue, ignoring lost-device errors during shutdown.</summary>
    public async Task FlushAsync()
    {
        var configured = _configured;
        if (_disposed || configured is null) return;
        try
        {
            await configured.Device.Queue.OnSubmittedWorkDoneAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore lost-device queue errors during shutdown or rebuild.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        RunOnThread(DisposeOnThread);
    }

    private void DisposeOnThread()
    {
        if (_disposed) return;
        _disposed = true;
        lock (ActiveGate)
        {
            if (ActiveWindows.TryGetValue(_addon, out var current) && ReferenceEquals(current, this))
                ActiveWindows.Remove(_addon);
        }
        Target.Unconfigure();
        _surface?.Dispose();
        _addon.DestroyWindow(WindowId);
    }

    private void RunOnThread(Action action)
    {
        if (_thread is not null) _thread.Invoke(action);
        else action();
    }

    private T RunOnThread<T>(Func<T> func) =>
        _thread is not null ? _thread.Invoke(func) : func();

    private void UnconfigureSurface()
    {
        if (_surface is not null && _surfaceConfigured)
        {
            _surface.Unconfigure();
            _surfaceConfigured = false;
        }
        if (_configured is not null)
        {
            _configured.Width = 0;
            _configured.Height = 0;
        }
    }

    private void ConfigureSurface(ConfiguredState state, uint w, uint h)
    {
        if (_surface is null || w == 0 || h == 0) return;
        _surface.Configure(new GpuCanvasConfiguration
        {
            Device = state.Device,
            Format = state.Format,
            Usage = state.Usage,
            ViewFormats = state.ViewFormats,
            AlphaMode = GpuCanvasAlphaMode.Opaque,
            PresentMode = GpuPresentMode.Mailbox,
            Width = w,
            Height = h,
        });
        _surfaceConfigured = true;
        state.Width = w;
        state.Height = h;
    }

    private void ConfigureTarget(IGpuDevice device, GpuTextureUsage usage)
    {
        if (_disposed) return;
        if (_configured?.Offscreen is { } prev)
        {
            prev.Destroy();
            prev.Dispose();
        }

        var effectiveUsage = usage == GpuTextureUsage.None
            ? (GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc)
            : usage;
        _configured = new ConfiguredState(device, _defaultFormat, effectiveUsage, _defaultViewFormats);
        if (_surface is not null)
        {
            if (_pixelWidth > 0 && _pixelHeight > 0)
                ConfigureSurface(_configured, (uint)_pixelWidth, (uint)_pixelHeight);
            else
                UnconfigureSurface();
        }
    }

    private void UnconfigureTarget()
    {
        UnconfigureSurface();
        if (_configured?.Offscreen is { } off)
        {
            off.Destroy();
            off.Dispose();
        }
        _configured = null;
    }

    private void SyncWindowMetrics()
    {
        var m = _addon.GetWindowMetrics(WindowId);
        _pixelWidth = Math.Max(0, m.PixelWidth);
        _pixelHeight = Math.Max(0, m.PixelHeight);
        if (m.ScaleFactor > 0) _scaleFactor = (float)m.ScaleFactor;
    }

    private IGpuTexture? RecordSkip(GpuSurfaceException ex)
    {
        if (_lastSkipStatus != ex.Status)
        {
            _lastSkipStatus = ex.Status;
            Console.Error.WriteLine($"[icicle] window '{WindowId}' skipped frame: status={ex.Status} (0x{ex.RawStatus:X})");
        }
        return null;
    }

    private IGpuTexture AcquireCurrentTexture() => AcquireCurrentTextureCore(allowSkip: false)!;

    private IGpuTexture? TryAcquireCurrentTexture() => AcquireCurrentTextureCore(allowSkip: true);

    private IGpuTexture? AcquireCurrentTextureCore(bool allowSkip)
    {
        if (_disposed || _configured is null)
            throw new InvalidOperationException("Desktop PresentationTarget has not been configured with a GPUDevice.");

        if (_pixelWidth <= 0 || _pixelHeight <= 0)
        {
            if (_surface is not null && !_surfaceConfigured)
                SyncWindowMetrics();
            if (_pixelWidth <= 0 || _pixelHeight <= 0)
            {
                UnconfigureSurface();
                if (allowSkip) return null;
                throw new InvalidOperationException("Desktop PresentationTarget cannot acquire a texture while minimized.");
            }
        }

        var w = (uint)_pixelWidth;
        var h = (uint)_pixelHeight;
        if (_surface is not null)
        {
            if (!_surfaceConfigured || _configured.Width != w || _configured.Height != h)
                ConfigureSurface(_configured, w, h);
            try
            {
                var tex = _surface.GetCurrentTexture();
                _lastSkipStatus = null;
                return tex;
            }
            catch (GpuSurfaceException ex) when (ex.IsTransient)
            {
                if (ex.Status == GpuSurfaceAcquireStatus.Occluded)
                {
                    if (allowSkip) return RecordSkip(ex);
                    throw;
                }

                var prevW = _pixelWidth;
                var prevH = _pixelHeight;
                SyncWindowMetrics();
                if (_pixelWidth <= 0 || _pixelHeight <= 0)
                {
                    UnconfigureSurface();
                    if (allowSkip) return RecordSkip(ex);
                    throw;
                }

                if (ex.Status == GpuSurfaceAcquireStatus.Timeout && _pixelWidth == prevW && _pixelHeight == prevH)
                {
                    if (allowSkip) return RecordSkip(ex);
                    throw;
                }

                ConfigureSurface(_configured, (uint)_pixelWidth, (uint)_pixelHeight);
                try
                {
                    var tex = _surface.GetCurrentTexture();
                    _lastSkipStatus = null;
                    return tex;
                }
                catch (GpuSurfaceException retryEx) when (retryEx.IsTransient)
                {
                    if (ex.Status is GpuSurfaceAcquireStatus.Outdated or GpuSurfaceAcquireStatus.Lost ||
                        retryEx.Status is GpuSurfaceAcquireStatus.Outdated or GpuSurfaceAcquireStatus.Lost)
                    {
                        UnconfigureSurface();
                    }
                    if (allowSkip) return RecordSkip(retryEx);
                    throw;
                }
            }
        }

        if (_configured.Offscreen is null || _configured.Width != w || _configured.Height != h)
        {
            if (_configured.Offscreen is { } prev)
            {
                prev.Destroy();
                prev.Dispose();
            }
            _configured.Offscreen = _configured.Device.CreateTexture(new GpuTextureDescriptor
            {
                Label = "desktop.present.headless",
                Size = new GpuExtent3D(w, h, 1),
                Format = _configured.Format,
                Usage = _configured.Usage,
                ViewFormats = _configured.ViewFormats,
            });
            _configured.Width = w;
            _configured.Height = h;
        }
        _lastSkipStatus = null;
        return _configured.Offscreen;
    }

    private void PresentFrame()
    {
        if (_disposed || _configured is null || _pixelWidth <= 0 || _pixelHeight <= 0) return;
        _surface?.Present();
        _presentedFrames++;
    }

    private void PollNativeEvents()
    {
        var polled = _addon.PollEvents();
        if (!_closeRequested && polled.CloseRequested.Contains(WindowId, StringComparer.Ordinal))
        {
            if (_onCloseRequest is not null) _onCloseRequest();
            else _closeRequested = true;
        }

        foreach (var r in polled.Resized)
        {
            if (!string.Equals(r.Window, WindowId, StringComparison.Ordinal)) continue;
            _pixelWidth = Math.Max(0, r.PixelWidth);
            _pixelHeight = Math.Max(0, r.PixelHeight);
            if (r.ScaleFactor > 0) _scaleFactor = (float)r.ScaleFactor;
            if (_pixelWidth == 0 || _pixelHeight == 0)
                UnconfigureSurface();
        }

        foreach (var ev in polled.Events)
        {
            if (!string.Equals(ev.Window, WindowId, StringComparison.Ordinal)) continue;
            if (ev is FocusInputEvent { Focused: false })
            {
                _queue.AddRange(_held.Release(WindowId));
                _lastPointer = (_lastPointer.X, _lastPointer.Y, 0);
            }
            if (ev is PointerInputEvent pe)
                _lastPointer = (pe.X, pe.Y, pe.Buttons);
            if (_held.Track(ev))
                _queue.Add(ev);
        }

        // GLFW supplies no drop coordinates; attach the last seen pointer position.
        foreach (var drop in polled.DroppedFiles)
        {
            if (!string.Equals(drop.Window, WindowId, StringComparison.Ordinal)) continue;
            _queue.Add(new DropInputEvent(WindowId, _lastPointer.X, _lastPointer.Y, drop.Paths));
        }

        var count = (int)Math.Min(MaxGamepads, _addon.PollGamepads(_gpIds, _gpButtons, _gpAxes));
        if (count > 0 || _gamepads.HasConnected)
        {
            var snapshots = new GamepadPollState[count];
            for (var i = 0; i < count; i++)
            {
                var baseIdx = i * 6;
                snapshots[i] = new GamepadPollState(
                    _gpIds[i],
                    (GamepadButton)_gpButtons[i],
                    [
                        _gpAxes[baseIdx],
                        _gpAxes[baseIdx + 1],
                        _gpAxes[baseIdx + 2],
                        _gpAxes[baseIdx + 3],
                        _gpAxes[baseIdx + 4],
                        _gpAxes[baseIdx + 5],
                    ]);
            }
            _queue.AddRange(_gamepads.Diff(WindowId, snapshots));
        }
    }

    private static int RequirePositive(string path, int? value) =>
        value is int v && v > 0
            ? v
            : throw IcicleError.InvalidParams(path, "must be positive");

    private sealed class WindowPresentationTarget(DesktopWindow owner) : IPresentationTarget
    {
        public uint Width => (uint)Math.Max(0, owner._pixelWidth);
        public uint Height => (uint)Math.Max(0, owner._pixelHeight);
        public float ScaleFactor => owner._scaleFactor;
        public GpuTextureFormat Format => owner._configured?.Format ?? owner._defaultFormat;
        public void Configure(IGpuDevice device, GpuTextureUsage usage = GpuTextureUsage.RenderAttachment) =>
            owner.RunOnThread(() => owner.ConfigureTarget(device, usage));
        public void Unconfigure() => owner.RunOnThread(owner.UnconfigureTarget);
        public IGpuTexture GetCurrentTexture() => owner.RunOnThread(owner.AcquireCurrentTexture);
        public IGpuTexture? TryGetCurrentTexture() => owner.RunOnThread(owner.TryAcquireCurrentTexture);
        public void Present() => owner.RunOnThread(owner.PresentFrame);
    }

    private sealed class WindowHostInput(DesktopWindow owner) : IHostInput
    {
        public IReadOnlyList<HostInputEvent> Drain() => owner.RunOnThread<IReadOnlyList<HostInputEvent>>(() =>
        {
            if (!owner._disposed) owner.PollNativeEvents();
            if (owner._queue.Count == 0) return [];
            var result = owner._queue.ToArray();
            owner._queue.Clear();
            return result;
        });

        public void SetImeState(string window, HostImeState? state)
        {
            if (owner._disposed) return;
            owner.RunOnThread(() => { if (!owner._disposed) owner._addon.SetImeState(WindowId, state); });
        }

        public void SetCursor(string window, string cursor)
        {
            if (owner._disposed) return;
            owner.RunOnThread(() => { if (!owner._disposed) owner._addon.SetCursor(WindowId, cursor); });
        }

        public void SetPointerLock(string window, bool locked)
        {
            if (owner._disposed) return;
            owner.RunOnThread(() => { if (!owner._disposed) owner._addon.SetPointerLock(WindowId, locked); });
        }

        public Task<string> ReadClipboardAsync(CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<string>(ct);
            if (owner._disposed) return Task.FromResult(string.Empty);
            return owner._thread is { } thread
                ? thread.InvokeAsync(() => owner._disposed ? string.Empty : owner._addon.GetClipboardText(WindowId))
                : Task.FromResult(owner._addon.GetClipboardText(WindowId));
        }

        public Task WriteClipboardAsync(string text, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            if (owner._disposed) return Task.CompletedTask;
            if (owner._thread is { } thread)
                return thread.InvokeAsync(() => { if (!owner._disposed) owner._addon.SetClipboardText(WindowId, text); });
            owner._addon.SetClipboardText(WindowId, text);
            return Task.CompletedTask;
        }
    }
}
