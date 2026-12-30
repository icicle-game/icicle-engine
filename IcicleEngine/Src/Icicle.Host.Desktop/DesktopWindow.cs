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
    private readonly float[][] _gpSlotAxes = [.. Enumerable.Range(0, MaxGamepads).Select(_ => new float[6])];
    private readonly List<GamepadPollState> _gpSnapshots = new(MaxGamepads);

    private volatile int _pixelWidth;
    private volatile int _pixelHeight;
    private float _scaleFactor;
    private volatile int _presentedFrames;
    private volatile bool _closeRequested;
    private volatile bool _disposed;
    private bool _surfaceConfigured;
    private bool _hasCurrentTexture;
    private volatile ConfiguredState? _configured;
    private (double X, double Y, int Buttons) _lastPointer;
    private GpuSurfaceAcquireStatus? _lastSkipStatus;
    private bool _resized;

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
        var native = addon ?? (thread is not null ? thread.Invoke(DesktopNativeAddon.Load) : DesktopNativeAddon.Load());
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
        RunOnThread(() =>
        {
            _pixelWidth = Math.Max(0, width);
            _pixelHeight = Math.Max(0, height);
        });
    }

    /// <summary>The size in pixels and the scale that a recording keeps; none while the game draws nothing into the window.</summary>
    internal (int Width, int Height, float Scale) DrawnSize() => _configured is null ? default : (_pixelWidth, _pixelHeight, Target.ScaleFactor);

    /// <summary>Gives the window the size in pixels and the scale of a recording, and returns whether it has them: the system can refuse.</summary>
    internal bool Resize(int width, int height, float scale) => RunOnThread(() =>
    {
        if (_surface is null)
        {
            (_pixelWidth, _pixelHeight) = (width, height);
        }
        else if ((_pixelWidth, _pixelHeight) != (width, height))
        {
            // The system answers with an event, some time later.
            var points = _addon.GetWindowMetrics(WindowId) is { PixelWidth: > 0 } now ? (double)now.Width / now.PixelWidth : 1;
            _addon.SetWindowSize(WindowId, (int)Math.Round(width * points), (int)Math.Round(height * points));
            for (var left = Environment.TickCount64 + 500; (_pixelWidth, _pixelHeight) != (width, height) && Environment.TickCount64 < left;)
            {
                _addon.WaitEvents(0.05);
                PollNativeEvents();
            }
        }
        // The interface is laid out for it, also on a screen of another scale.
        Volatile.Write(ref _scaleFactor, scale);
        return (_pixelWidth, _pixelHeight) == (width, height);
    });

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
            _thread?.Wake();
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

    /// <summary>While the window is minimized, zero-size, or occluded, blocks on native window events for up to 100 ms and returns true; otherwise returns false at once.</summary>
    internal bool WaitEventsWhileHidden() =>
        (_pixelWidth <= 0 || _pixelHeight <= 0 || _lastSkipStatus == GpuSurfaceAcquireStatus.Occluded) && WaitEvents();

    /// <summary>Blocks on native window events for up to 100 ms (<see cref="WakeWait"/> ends it early) and returns true; false once disposed.</summary>
    internal bool WaitEvents()
    {
        if (_disposed) return false;
        _addon.WaitEvents(0.1);
        return true;
    }

    /// <summary>Whether the window resized since the last call or its last frame was skipped, so it needs a new frame.</summary>
    internal bool TakeRepaint()
    {
        var repaint = _resized || _lastSkipStatus is not null;
        _resized = false;
        return repaint;
    }

    /// <summary>Ends a blocked <see cref="WaitEvents"/> from any thread.</summary>
    internal void WakeWait() => _addon.PostEmptyEvent();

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
        try
        {
            RunOnThread(DisposeOnThread);
        }
        catch (ObjectDisposedException)
        {
            _disposed = true;
        }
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
        UnconfigureTarget();
        _surface?.Dispose();
        _addon.DestroyWindow(WindowId);
    }

    private void RunOnThread(Action action)
    {
        if (_thread is not null) _thread.Invoke(action);
        else action();
    }

    private void TryRunOnThread(Action action)
    {
        try
        {
            RunOnThread(action);
        }
        catch (ObjectDisposedException)
        {
            // Window thread already stopped during shutdown.
        }
    }

    private T RunOnThread<T>(Func<T> func) =>
        _thread is not null ? _thread.Invoke(func) : func();

    private void UnconfigureSurface()
    {
        _hasCurrentTexture = false;
        if (_surface is not null && _surfaceConfigured)
        {
            _surface.Unconfigure();
            _surfaceConfigured = false;
        }
        var configured = _configured;
        if (configured is not null)
        {
            configured.Width = 0;
            configured.Height = 0;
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
        var state = new ConfiguredState(device, _defaultFormat, effectiveUsage, _defaultViewFormats);
        _configured = state;
        _hasCurrentTexture = false;
        if (_surface is not null)
        {
            if (_pixelWidth > 0 && _pixelHeight > 0)
                ConfigureSurface(state, (uint)_pixelWidth, (uint)_pixelHeight);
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
        if (m.ScaleFactor > 0) Volatile.Write(ref _scaleFactor, (float)m.ScaleFactor);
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
        var configured = _configured;
        if (_disposed || configured is null)
            throw new InvalidOperationException("Desktop PresentationTarget has not been configured with a GPUDevice.");

        _hasCurrentTexture = false;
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
            if (!_surfaceConfigured || configured.Width != w || configured.Height != h)
                ConfigureSurface(configured, w, h);
            try
            {
                var tex = _surface.GetCurrentTexture();
                _lastSkipStatus = null;
                _hasCurrentTexture = true;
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

                ConfigureSurface(configured, (uint)_pixelWidth, (uint)_pixelHeight);
                try
                {
                    var tex = _surface.GetCurrentTexture();
                    _lastSkipStatus = null;
                    _hasCurrentTexture = true;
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

        if (configured.Offscreen is null || configured.Width != w || configured.Height != h)
        {
            if (configured.Offscreen is { } prev)
            {
                prev.Destroy();
                prev.Dispose();
            }
            configured.Offscreen = configured.Device.CreateTexture(new GpuTextureDescriptor
            {
                Label = "desktop.present.headless",
                Size = new GpuExtent3D(w, h, 1),
                Format = configured.Format,
                Usage = configured.Usage,
                ViewFormats = configured.ViewFormats,
            });
            configured.Width = w;
            configured.Height = h;
        }
        _lastSkipStatus = null;
        _hasCurrentTexture = true;
        return configured.Offscreen;
    }

    private void PresentFrame()
    {
        if (_disposed || _configured is null || !_hasCurrentTexture || _pixelWidth <= 0 || _pixelHeight <= 0) return;
        _hasCurrentTexture = false;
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
            _resized = true;
            _pixelWidth = Math.Max(0, r.PixelWidth);
            _pixelHeight = Math.Max(0, r.PixelHeight);
            if (r.ScaleFactor > 0) Volatile.Write(ref _scaleFactor, (float)r.ScaleFactor);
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
            _gpSnapshots.Clear();
            for (var i = 0; i < count; i++)
            {
                _gpAxes.AsSpan(i * 6, 6).CopyTo(_gpSlotAxes[i]);
                _gpSnapshots.Add(new GamepadPollState(_gpIds[i], (GamepadButton)_gpButtons[i], _gpSlotAxes[i]));
            }
            _queue.AddRange(_gamepads.Diff(WindowId, _gpSnapshots));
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
        public float ScaleFactor => Volatile.Read(ref owner._scaleFactor);
        public GpuTextureFormat Format => owner._configured?.Format ?? owner._defaultFormat;
        public void Configure(IGpuDevice device, GpuTextureUsage usage = GpuTextureUsage.RenderAttachment) =>
            owner.RunOnThread(() => owner.ConfigureTarget(device, usage));
        public void Unconfigure() => owner.RunOnThread(owner.UnconfigureTarget);
        public IGpuTexture GetCurrentTexture() => owner.RunOnThread(owner.AcquireCurrentTexture);
        public IGpuTexture? TryGetCurrentTexture() => owner.RunOnThread(owner.TryAcquireCurrentTexture);
        public void Present() => owner.RunOnThread(owner.PresentFrame);
    }

    private IReadOnlyList<HostInputEvent> DrainNativeInput()
    {
        if (!_disposed) PollNativeEvents();
        if (_queue.Count == 0) return [];
        var result = _queue.ToArray();
        _queue.Clear();
        return result;
    }

    private sealed class WindowHostInput(DesktopWindow owner) : IHostInput
    {
        // Cached so the per-frame drain allocates no delegate.
        private readonly Func<IReadOnlyList<HostInputEvent>> _drain = owner.DrainNativeInput;

        public IReadOnlyList<HostInputEvent> Drain()
        {
            try
            {
                return owner.RunOnThread(_drain);
            }
            catch (ObjectDisposedException)
            {
                return [];
            }
        }

        public void SetImeState(string window, HostImeState? state)
        {
            if (owner._disposed) return;
            owner.TryRunOnThread(() => { if (!owner._disposed) owner._addon.SetImeState(WindowId, state); });
        }

        public void SetCursor(string window, string cursor)
        {
            if (owner._disposed) return;
            owner.TryRunOnThread(() => { if (!owner._disposed) owner._addon.SetCursor(WindowId, cursor); });
        }

        public void SetPointerLock(string window, bool locked)
        {
            if (owner._disposed) return;
            owner.TryRunOnThread(() => { if (!owner._disposed) owner._addon.SetPointerLock(WindowId, locked); });
        }

        public Task<string> ReadClipboardAsync(CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<string>(ct);
            if (owner._disposed) return Task.FromResult(string.Empty);
            return owner._thread is { } thread
                ? ReadClipboardOnThreadAsync(thread)
                : Task.FromResult(owner._addon.GetClipboardText(WindowId));
        }

        public Task WriteClipboardAsync(string text, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            if (owner._disposed) return Task.CompletedTask;
            if (owner._thread is { } thread)
                return WriteClipboardOnThreadAsync(thread, text);
            owner._addon.SetClipboardText(WindowId, text);
            return Task.CompletedTask;
        }

        private async Task<string> ReadClipboardOnThreadAsync(DesktopWindowThread thread)
        {
            try
            {
                return await thread.InvokeAsync(() => owner._disposed ? string.Empty : owner._addon.GetClipboardText(WindowId)).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return string.Empty;
            }
        }

        private async Task WriteClipboardOnThreadAsync(DesktopWindowThread thread, string text)
        {
            try
            {
                await thread.InvokeAsync(() => { if (!owner._disposed) owner._addon.SetClipboardText(WindowId, text); }).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Window thread already stopped during shutdown.
            }
        }
    }
}
