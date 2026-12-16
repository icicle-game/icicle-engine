using System.Diagnostics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Native;
using Icicle.Render.Extract;

namespace Icicle.Host.Desktop;

public sealed record DesktopAppHostOptions
{
    public AppLaunchInputs App { get; init; } = new();
    public DesktopWindowOptions Window { get; init; } = new();
    public Func<NativeAppHost, IPlugin>? Editor { get; init; }
    public double? FixedDt { get; init; }
    public Action? OnAppsChanged { get; init; }
    public ISystemFiles? SystemFiles { get; init; }
    /// <summary>Native upscaler preference (<c>"auto"</c> or wire <see cref="UpscaleKind"/> name).</summary>
    public string Upscaler { get; init; } = "auto";
    public IDesktopNativeAddon? Addon { get; init; }
    public bool WatchCode { get; init; } = true;
}

public sealed record RunDesktopAppOptions
{
    public DesktopAppHostOptions Host { get; init; } = new();
    public int? MaxFrames { get; init; }
    public bool StopOnFailure { get; init; }
    public string? RecordPath { get; init; }
    public UpscaleQuality? UpscaleQuality { get; init; }
    public double? UpscaleSharpness { get; init; }
    public HttpServeOptions? Http { get; init; }
    public Action<string>? OnListening { get; init; }
}

public sealed record RunDesktopAppResult(
    bool Ok,
    string Host,
    GpuAdapterPreference Adapter,
    int Frames,
    int PresentedFrames,
    string Mode,
    string UpscalerPreference,
    DesktopUpscalerDiagnostic UpscalerDiagnostic,
    DesktopUpscalerProbeSummary Probe,
    string? Url = null,
    string? FailureCode = null);

/// <summary>An App Host bound to one native GLFW window with routed input, miniaudio, and shared WindowTextures.</summary>
public sealed class DesktopAppHost : IAsyncDisposable
{
    private readonly DesktopAudio? _audio;
    private readonly InputFocusRouter _input;
    private readonly DesktopWindowThread _thread;
    private readonly Lock _closeGate = new();
    private Action<double>? _pendingFrame;
    private readonly Action _wakeWait;
    private Task? _closeTask;

    private DesktopAppHost(
        NativeAppHost appHost,
        DesktopWindow window,
        DesktopAudio? audio,
        InputFocusRouter input,
        DesktopWindowThread thread)
    {
        AppHost = appHost;
        Window = window;
        _audio = audio;
        _input = input;
        _thread = thread;
        _wakeWait = window.WakeWait;
    }

    public NativeAppHost AppHost { get; }
    public DesktopWindow Window { get; }
    public InputFocusRouter InputRouter => _input;
    public DesktopAudio? Audio => _audio;
    internal DesktopWindowThread Thread => _thread;

    public static string DefaultDesktopAppName(string? title, AppLaunchInputs app)
    {
        if (!string.IsNullOrWhiteSpace(title) && !string.Equals(title, "Icicle Desktop", StringComparison.Ordinal))
            return title;
        if (app.GamePlugin is not null && !string.IsNullOrEmpty(app.GamePlugin.Name))
            return app.GamePlugin.Name;
        if (!string.IsNullOrEmpty(app.GamePath))
        {
            var resolved = Path.GetFullPath(app.GamePath);
            var stem = Path.GetFileNameWithoutExtension(resolved);
            if (!string.IsNullOrEmpty(stem)) return stem;
        }
        if (!string.IsNullOrEmpty(app.Root))
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(app.Root)));
            if (!string.IsNullOrEmpty(name)) return name;
        }
        return "icicle";
    }

    private static NativeStorage ProjectStorage(string id) => new(appName: PlayerStorage.StoreName(id));

    public static NativeStorage PlayerStorageFor(string? title, AppLaunchInputs app) =>
        app.StorageId is { } id ? ProjectStorage(id) : new NativeStorage(appName: DefaultDesktopAppName(title, app));

    public static Task<DesktopAppHost> CreateAsync(
        DesktopAppHostOptions options,
        CancellationToken cancellationToken = default) =>
        CreateAsync(options, sharedThread: null, cancellationToken);

    internal static async Task<DesktopAppHost> CreateAsync(
        DesktopAppHostOptions options,
        DesktopWindowThread? sharedThread,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var thread = sharedThread ?? new DesktopWindowThread();
        NativeAppHost? appHost = null;
        DesktopWindow? window = null;
        DesktopAudio? audio = null;

        try
        {
            var addon = options.Addon ?? thread.Invoke(DesktopNativeAddon.Load);
            var gpuPref = options.App.GpuAdapter;

            async Task RequestEditorQuitAsync()
            {
                if (appHost is null) throw new InvalidOperationException("AppHost not ready.");
                var send = appHost.Connect("editor");
                const string msg = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"editor.run_command\",\"params\":{\"id\":\"app.quit\",\"interactive\":true}}";
                var answer = await send(msg, CancellationToken.None).ConfigureAwait(false);
                if (answer is null || JsonNode.Parse(answer) is not JsonObject obj || obj.ContainsKey("error"))
                    throw new InvalidOperationException(answer ?? "No answer from editor.");
            }

            var upscalerPref = string.IsNullOrEmpty(options.Upscaler) ? "auto" : options.Upscaler;
            var upscaler = DesktopUpscaler.IsWgslOrNone(upscalerPref)
                ? null
                : DesktopUpscaler.Create(upscalerPref, addon, thread);

            window = DesktopWindow.Create(addon, options.Window with
            {
                CreateSurface = options.Window.CreateSurface ?? (handle =>
                    NativeGpuFactory.Create(gpuPref).CreateCanvasContext(
                        new NativeWindowHandle(handle.Kind, handle.WindowHandle, handle.DisplayHandle))),
                OnCloseRequest = options.Editor is null
                    ? options.Window.OnCloseRequest
                    : () => _ = RequestEditorQuitAsync().ContinueWith(
                        t =>
                        {
                            if (t.IsFaulted) window?.Control(new WindowControlParams("close"));
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default),
            }, thread);

            var presenter = options.Editor is null ? "main" : "editor";
            var presenterTargets = new Dictionary<string, IPresentationTarget>(StringComparer.Ordinal)
            {
                ["main"] = window.Target,
            };
            var fontFallback = SystemFontFallback.Create();
            audio = DesktopAudio.Create(addon, headlessNull: options.Window.Headless, thread);
            var storage = new NativeStorage(appName: DefaultDesktopAppName(options.Window.Title, options.App));
            var input = new InputFocusRouter(
                presenter,
                window.Input,
                (appId, winId) =>
                {
                    var tex = appHost?.WindowTextures.Get(appId, winId);
                    return tex is null ? null : (tex.Width, tex.Height);
                },
                queued: appId => appHost?.RequestFrame(appId));

            var handoffGate = new Lock();
            DesktopAppHost? wrapper = null;
            Action<double>? earlyPending = null;

            appHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
            {
                Launch = options.App,
                Editor = options.Editor is null
                    ? null
                    : host =>
                    {
                        appHost = host;
                        return options.Editor(host);
                    },
                FixedDt = options.FixedDt,
                WatchCode = options.WatchCode,
                SystemFiles = options.SystemFiles ?? Icicle.Host.Native.SystemFiles.Create(),
                RequestFrame = cb =>
                {
                    lock (handoffGate)
                    {
                        if (wrapper is not null)
                        {
                            Volatile.Write(ref wrapper._pendingFrame, cb);
                            thread.Wake();
                        }
                        else earlyPending = cb;
                    }
                },
                OnAppsChanged = () =>
                {
                    if (appHost is not null)
                    {
                        var apps = appHost.Apps().Select(static a => (a.AppId, a.Instance)).ToArray();
                        thread.Invoke(() => input.Retain(apps));
                    }
                    options.OnAppsChanged?.Invoke();
                },
                Lend = appId => new LentHostOptions
                {
                    Name = "desktop",
                    Input = input.InputFor(appId),
                    FontFallback = cp => fontFallback(cp),
                    Audio = audio,
                    Storage = storage,
                    ProjectStorage = ProjectStorage,
                    Upscaler = upscaler,
                    PresentationTargets = string.Equals(appId, presenter, StringComparison.Ordinal)
                        ? presenterTargets
                        : null,
                },
                BeforeDeviceDestroy = window.Dispose,
                NativeWindow = new NativeWindowBridge
                {
                    Window = _ => new ValueTask<JsonNode?>(
                        thread.InvokeAsync<JsonNode?>(() => window.State().ToJson(input.Focus))),
                    WindowControl = p =>
                    {
                        var action = p["action"]!.GetValue<string>();
                        int? w = p["width"] is JsonValue wv && wv.TryGetValue<int>(out var wi) ? wi : null;
                        int? h = p["height"] is JsonValue hv && hv.TryGetValue<int>(out var hi) ? hi : null;
                        var edge = p["edge"] is JsonValue ev && ev.TryGetValue<string>(out var es) ? es : null;
                        var ctrl = new WindowControlParams(action, w, h, edge);
                        if (string.Equals(action, "close", StringComparison.Ordinal))
                            return ValueTask.FromResult<JsonNode?>(new JsonObject { ["done"] = window.Control(ctrl) });
                        return new ValueTask<JsonNode?>(
                            thread.InvokeAsync<JsonNode?>(() => new JsonObject { ["done"] = window.Control(ctrl) }));
                    },
                    SetInputFocus = p =>
                    {
                        var appId = p["appId"]!.GetValue<string>();
                        var winId = p["window"]!.GetValue<string>();
                        var known = appHost?.Apps().Select(static a => a.AppId).ToArray() ?? [];
                        if (!known.Contains(appId, StringComparer.Ordinal))
                            throw IcicleError.UnknownName("App", appId, known, "appId");

                        InputFocusRect? rect = null;
                        if (p["rect"] is JsonObject ro)
                        {
                            var rx = ro["x"]?.GetValue<double>() ?? 0.0;
                            var ry = ro["y"]?.GetValue<double>() ?? 0.0;
                            var rw = ro["width"]?.GetValue<double>() ?? 0.0;
                            var rh = ro["height"]?.GetValue<double>() ?? 0.0;
                            if (!(rw > 0 && rh > 0))
                                throw IcicleError.InvalidParams("rect", "must have a positive width and height");
                            rect = new InputFocusRect(rx, ry, rw, rh);
                        }
                        var focus = new InputFocus(appId, winId, rect);
                        return new ValueTask<JsonNode?>(
                            thread.InvokeAsync<JsonNode?>(() =>
                            {
                                input.SetFocus(focus);
                                return null;
                            }));
                    },
                },
            }, cancellationToken).ConfigureAwait(false);

            var initialApps = appHost.Apps().Select(static a => (a.AppId, a.Instance)).ToArray();
            thread.Invoke(() => input.Retain(initialApps));
            var created = new DesktopAppHost(appHost, window, audio, input, thread);
            lock (handoffGate)
            {
                Volatile.Write(ref created._pendingFrame, earlyPending);
                wrapper = created;
                earlyPending = null;
            }
            return created;
        }
        catch
        {
            try
            {
                if (appHost is not null)
                    await appHost.CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // Preserve the original CreateAsync failure.
            }
            finally
            {
                DisposeResources(audio, window, thread, disposeThread: sharedThread is null);
            }
            throw;
        }
    }

    /// <summary>Drains native window events, routes them through <see cref="InputFocusRouter"/>, and ticks Game Apps then Editor App.</summary>
    public void Frame(double nowMs) => _thread.Invoke(() =>
    {
        _input.Route(Window.Input.Drain());
        if (Window.TakeRepaint())
            AppHost.RequestFrame(_input.Home.AppId);
        var next = Interlocked.Exchange(ref _pendingFrame, null);
        next?.Invoke(nowMs);
    });

    /// <summary>
    /// On the window thread, between frames that presented nothing: with no frame requested, blocks on native window
    /// events for up to 100 ms (a frame request, window-thread work, close, or <paramref name="ct"/> ends it early);
    /// with a frame requested, waits only while the window is hidden. Returns whether it waited.
    /// </summary>
    internal bool WaitForWork(CancellationToken ct)
    {
        if (!_thread.ArmWake(_wakeWait)) return false;
        try
        {
            if (ct.IsCancellationRequested || Window.CloseRequested) return false;
            return Volatile.Read(ref _pendingFrame) is null ? Window.WaitEvents() : Window.WaitEventsWhileHidden();
        }
        finally
        {
            _thread.DisarmWake();
        }
    }

    public Task CloseAsync()
    {
        lock (_closeGate)
            return _closeTask ??= CloseCoreAsync();
    }

    private async Task CloseCoreAsync()
    {
        try
        {
            await AppHost.CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            DisposeResources(_audio, Window, _thread, disposeThread: true);
        }
    }

    private static void DisposeResources(
        DesktopAudio? audio,
        DesktopWindow? window,
        DesktopWindowThread thread,
        bool disposeThread)
    {
        try
        {
            audio?.Dispose();
        }
        finally
        {
            try
            {
                window?.Dispose();
            }
            finally
            {
                if (disposeThread)
                    thread.Dispose();
            }
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());
}

/// <summary>Desktop frame loop driver executing <c>PollGpu -> Route(Drain) -> Tick -> Flush(fixedDt)</c>.</summary>
public static class DesktopDriver
{
    /// <summary>Called after tearing down a failed published game. Restart only on explicit confirmation.</summary>
    public static int ReportFailure(string[] arguments, string? failureCode = null)
    {
        var code = failureCode ?? "ICICLE-START";
        Console.Error.WriteLine(code);
        if (Array.IndexOf(arguments, "--headless") >= 0 || Environment.ProcessPath is not { } executable)
            return 1;
        try
        {
            if (DesktopNativeBindings.icicle_desktop_offer_restart(code) == 0) return 1;
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var restarted = Process.Start(start);
            return restarted is null ? 1 : 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return 1;
        }
    }

    public static async Task<RunDesktopAppResult> RunAsync(
        RunDesktopAppOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var hostOpts = options.Host;
        var adapter = hostOpts.App.GpuAdapter;
        var pref = string.IsNullOrEmpty(hostOpts.Upscaler) ? "auto" : hostOpts.Upscaler;

        var thread = new DesktopWindowThread();
        DesktopAppHost? running = null;
        HttpServing? server = null;

        try
        {
            var probe = thread.Invoke(() => DesktopUpscaler.Probe(hostOpts.Addon));
            var diag = DesktopUpscaler.Diagnose(pref, probe, adapter);
            if (!diag.Available)
            {
                throw new IcicleError(
                    IcicleErrorCodes.BadState,
                    diag.Reason ?? $"Upscaler \"{pref}\" is unavailable on this desktop host.",
                    hint: $"Choose one of: {string.Join(", ", diag.AvailableBackends.Select(static k => k.ToWireName()))}, or \"auto\".",
                    path: "upscaler");
            }

            running = await DesktopAppHost.CreateAsync(hostOpts with
            {
                Upscaler = pref,
                OnAppsChanged = () =>
                {
                    server?.AppsChanged();
                    hostOpts.OnAppsChanged?.Invoke();
                },
            }, thread, cancellationToken).ConfigureAwait(false);

            // "auto" is also the default when no upscaler is named, so it alone leaves upscaling off.
            if ((options.UpscaleQuality.HasValue || options.UpscaleSharpness.HasValue ||
                 !string.Equals(pref, "auto", StringComparison.OrdinalIgnoreCase)) &&
                !string.Equals(pref, "none", StringComparison.OrdinalIgnoreCase) &&
                running.AppHost.TryGetApp("main") is { } mainApp &&
                mainApp.Registry.GetEntries(InspectionMethodDefinition.Kind)
                    .Any(static e => e.Enabled && string.Equals(e.Id, RenderViewsPlugin.SetUpscalingMethod.Id, StringComparison.Ordinal)) &&
                mainApp.World.GetObjectResource<RenderViews>(RenderViews.Resource) is { } rv &&
                rv.Windows.ContainsKey("main"))
            {
                var upscaleParams = new JsonObject { ["backend"] = pref };
                if (options.UpscaleQuality is { } quality)
                    upscaleParams["quality"] = quality.ToWireName();
                if (options.UpscaleSharpness is { } sharpness)
                    upscaleParams["sharpness"] = sharpness;
                await new ProtocolClient(running.AppHost.Connect("main"))
                    .CallAsync(RenderViewsPlugin.SetUpscalingMethod.Id, upscaleParams, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (options.Http is not null)
            {
                server = await InspectionTransport.ServeHttpAsync(running.AppHost, options.Http with { Dispatch = running.Thread.Serve }, cancellationToken).ConfigureAwait(false);
                options.OnListening?.Invoke(server.Url);
            }

            using var wakeOnCancel = cancellationToken.Register(running.Thread.Wake);
            var recorder = options.RecordPath is not null && running.AppHost.TryGetApp("main") is { } target
                ? GameplayRecordingFile.Begin(target, hostOpts.App) : null;
            var monitored = options.StopOnFailure ? running.AppHost.TryGetApp("main") : null;
            string? failure = null;
            var startTicks = Stopwatch.GetTimestamp();
            var frames = 0;
            while (!cancellationToken.IsCancellationRequested && !running.Window.CloseRequested)
            {
                if (options.MaxFrames.HasValue && frames >= options.MaxFrames.Value)
                    break;

                if (await running.Thread.InvokeAsync(running.Window.PollGpu).ConfigureAwait(false))
                    await Task.Yield();

                var presentedBefore = running.Window.Presentation.PresentedFrames;
                await running.Thread.InvokeAsync(() =>
                    running.Frame(Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds)).ConfigureAwait(false);
                frames++;
                if (monitored is not null && (failure = AppDriver.GetFailureCode(monitored)) is not null) break;

                // A frame bound counts frames, so the loop never idles on demand: on-demand Apps step every frame.
                var bounded = options.MaxFrames.HasValue;
                if (bounded)
                {
                    foreach (var app in running.AppHost.Apps())
                        running.AppHost.RequestFrame(app.AppId);
                }

                if (hostOpts.FixedDt.HasValue)
                    await running.Window.FlushAsync().ConfigureAwait(false);

                if (running.Window.Presentation.PresentedFrames != presentedBefore)
                    await Task.Yield();
                else if (!await running.Thread.InvokeAsync(() => bounded ? running.Window.WaitEventsWhileHidden() : running.WaitForWork(cancellationToken)).ConfigureAwait(false))
                    await Task.Delay(1, CancellationToken.None).ConfigureAwait(false);
            }

            await running.Window.FlushAsync().ConfigureAwait(false);
            if (recorder is not null)
                await GameplayRecordingFile.WriteAsync(recorder, options.RecordPath!).ConfigureAwait(false);
            var summary = running.Window.Presentation;
            return new RunDesktopAppResult(
                Ok: failure is null,
                Host: "desktop",
                Adapter: adapter,
                Frames: frames,
                PresentedFrames: summary.PresentedFrames,
                Mode: summary.Mode,
                UpscalerPreference: pref,
                UpscalerDiagnostic: diag,
                Probe: probe,
                Url: server?.Url,
                FailureCode: failure);
        }
        finally
        {
            try
            {
                if (server is not null)
                    await server.CloseAsync().ConfigureAwait(false);
            }
            finally
            {
                if (running is not null)
                    await running.CloseAsync().ConfigureAwait(false);
                else
                    thread.Dispose();
            }
        }
    }
}
