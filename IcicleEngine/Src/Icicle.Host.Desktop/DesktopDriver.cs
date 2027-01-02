using System.Diagnostics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Host.Native;
using Icicle.Render;

namespace Icicle.Host.Desktop;

public sealed record DesktopAppHostOptions
{
    public required AppLaunchInputs App { get; init; }
    public DesktopWindowOptions Window { get; init; } = new();
    public Func<NativeAppHost, IPlugin>? Editor { get; init; }
    public double? FixedDt { get; init; }
    public Action? OnAppsChanged { get; init; }
    /// <inheritdoc cref="NativeAppHostOptions.OnStarting"/>
    internal Func<string, App, Task>? OnStarting { get; init; }
    /// <inheritdoc cref="NativeAppHostOptions.OnStartedAgain"/>
    internal Func<string, App, Task>? OnStartedAgain { get; init; }
    /// <inheritdoc cref="NativeAppHostOptions.Paused"/>
    internal bool Paused { get; init; }
    /// <summary>Whether the window shows the <see cref="Icicle.Render.SplashScreen"/> from when it opens until the first picture of the Game is whole, which stands still until then.</summary>
    internal bool SplashScreen { get; init; }
    /// <summary>Where the saves of a Project are, by its storage ID.</summary>
    internal Func<string, HostStorage> ProjectStorage { get; init; } = DesktopAppHost.ProjectStorage;
    public ISystemFiles? SystemFiles { get; init; }
    /// <summary>Native upscaler preference (<c>"auto"</c> or wire <see cref="UpscaleKind"/> name).</summary>
    public string Upscaler { get; init; } = "auto";
    public IDesktopNativeAddon? Addon { get; init; }
    public bool WatchCode { get; init; } = true;
}

public sealed record RunDesktopAppOptions
{
    public required DesktopAppHostOptions Host { get; init; }
    public int? MaxFrames { get; init; }
    public bool StopOnFailure { get; init; }
    public string? RecordPath { get; init; }
    /// <summary>Runs once the Game has started, before its first Step, and on each App it starts again with.</summary>
    internal Func<DesktopAppHost, App, Task>? OnStarted { get; init; }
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
    /// <summary>What the window shows before the Game begins.</summary>
    internal SplashScreen? SplashScreen { get; private init; }
    internal DesktopWindowThread Thread => _thread;

    /// <summary>The store of a launch without a Project, named after its Game: the Plugin name, else the <c>.cs</c> stem, else <c>icicle</c>.</summary>
    private static string DefaultDesktopAppName(AppLaunchInputs app)
    {
        if (app.GamePlugin is not null && !string.IsNullOrEmpty(app.GamePlugin.Name))
            return app.GamePlugin.Name;
        if (!string.IsNullOrEmpty(app.GamePath))
        {
            var stem = Path.GetFileNameWithoutExtension(Path.GetFullPath(app.GamePath));
            if (!string.IsNullOrEmpty(stem)) return stem;
        }
        return "icicle";
    }

    /// <summary>A Project's own store, named only by its storage ID.</summary>
    public static NativeStorage ProjectStorage(string storageId) => new(appName: PlayerStorage.StoreName(storageId));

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
        SplashScreen? splash = null;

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
            var storage = new NativeStorage(appName: DefaultDesktopAppName(options.App));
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
                Paused = options.Paused || options.SplashScreen,
                OnDevice = !options.SplashScreen ? null : device =>
                {
                    splash = new SplashScreen(window.Target, device);
                    splash.Present();
                },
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
                OnStarting = async (appId, app) =>
                {
                    // That the first App stands still behind the splash screen is nobody's pause, so one that takes its place goes on.
                    app.AwaitsPicture = options.SplashScreen && appHost is null;
                    if (options.OnStarting is { } onStarting) await onStarting(appId, app).ConfigureAwait(false);
                },
                OnStartedAgain = options.OnStartedAgain,
                Lend = appId => new LentHostOptions
                {
                    Name = "desktop",
                    Input = input.InputFor(appId),
                    FontFallback = cp => fontFallback(cp),
                    Audio = audio,
                    Storage = storage,
                    ProjectStorage = options.ProjectStorage,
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
                        var ctrl = new WindowControlParams(p.String("action"), p.IntegerOrNull("width"), p.IntegerOrNull("height"), p.StringOrNull("edge"));
                        if (ctrl.Action == "close")
                            return ValueTask.FromResult<JsonNode?>(new JsonObject { ["done"] = window.Control(ctrl) });
                        return new ValueTask<JsonNode?>(
                            thread.InvokeAsync<JsonNode?>(() => new JsonObject { ["done"] = window.Control(ctrl) }));
                    },
                    SetInputFocus = p =>
                    {
                        var focus = input.Home;
                        if (p.StringOrNull("appId") is { } appId)
                        {
                            var known = appHost?.Apps().Select(static a => a.AppId).ToArray() ?? [];
                            if (!known.Contains(appId, StringComparer.Ordinal))
                                throw IcicleError.UnknownName("App", appId, known, "appId");

                            InputFocusRect? rect = null;
                            if (p.ObjectOrNull("rect") is { } r)
                            {
                                rect = new InputFocusRect(r.Number("x"), r.Number("y"), r.Number("width"), r.Number("height"));
                                if (rect is not { Width: > 0, Height: > 0 })
                                    throw p.Invalid("rect", "must have a positive width and height");
                            }
                            focus = new InputFocus(appId, p.String("window"), rect);
                        }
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
            var created = new DesktopAppHost(appHost, window, audio, input, thread) { SplashScreen = splash };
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
                splash?.Dispose();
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
        TakeInput();
        if (Window.TakeRepaint())
            AppHost.RequestFrame(_input.Home.AppId);
        var next = Interlocked.Exchange(ref _pendingFrame, null);
        next?.Invoke(nowMs);
    });

    /// <summary>On the window thread: gives the Apps what the window got.</summary>
    internal void TakeInput() => _input.Route(Window.Input.Drain());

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
    internal const string StartFailed = "ICICLE-START";

    /// <summary>Called after tearing down a failed published game. Restart only on explicit confirmation.</summary>
    /// <param name="recording">Where a recording of the failure is.</param>
    public static int ReportFailure(string[] arguments, string? failureCode = null, string? recording = null)
    {
        var code = failureCode ?? StartFailed;
        Console.Error.WriteLine(code);
        var message = $"The game stopped.\n\n{code}";
        if (recording is not null)
        {
            Console.Error.WriteLine($"A recording of it was kept on this computer: {recording}");
            message += $"\n\nA recording of it was kept on this computer:\n{WithoutHome(recording)}";
        }
        if (Array.IndexOf(arguments, "--headless") >= 0 || Environment.ProcessPath is not { } executable)
            return 1;
        try
        {
            if (DesktopNativeBindings.icicle_desktop_offer_restart(message) == 0) return 1;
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

    // What a player takes a picture of does not name them.
    private static string WithoutHome(string path)
    {
        var (folder, name) = OperatingSystem.IsWindows()
            ? (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%")
            : (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "~");
        return folder.Length > 0 && path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? name + path[folder.Length..] : path;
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
        // Done once the first App goes on, covered by the splash screen if there is one: what takes its place waits for that.
        var goesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextWaits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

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

            var off = pref == "none";
            Task Upscale(string appId, App app)
            {
                // "auto" is also the default when no upscaler is named, so it alone leaves upscaling to the Project and the Game.
                if (appId != "main" || (pref == "auto" && options.UpscaleQuality is null && options.UpscaleSharpness is null)) return Task.CompletedTask;
                string? problem = null;
                try
                {
                    app.BetweenSteps(() =>
                    {
                        if (app.World.FindObjectResource<RenderViews>(RenderViews.Resource) is { } views)
                        {
                            var own = views.UpscalingSetting("main") ?? new UpscalingSettings();
                            views.SetUpscaling("main", off ? null : own with
                            {
                                Backend = pref == "auto" ? own.Backend : pref,
                                Quality = options.UpscaleQuality ?? own.Quality,
                                RenderScale = options.UpscaleQuality is null ? own.RenderScale : null,
                                Sharpness = (float?)options.UpscaleSharpness ?? own.Sharpness,
                            });
                        }
                        else if (!off)
                            problem = "the Game does not render.";
                    });
                }
                // Only the launch itself ends with an upscaler that cannot run; a Project opened later still opens.
                catch (IcicleError ex) when (running is not null)
                {
                    problem = ex.Message;
                }
                if (problem is not null)
                {
                    var message = $"--upscaler, --quality and --sharpness were not applied: {problem}";
                    app.Log.Write(LogLevel.Warn, "host", message);
                    Console.Error.WriteLine($"[icicle] {message}");
                }
                return Task.CompletedTask;
            }

            GameplayRecordingFile? recording = null;
            GameplayRecordingFile? Record(App app) => options.RecordPath is { } path
                ? GameplayRecordingFile.Create(path, app, hostOpts.App, running!.Window.DrawnSize) : null;

            Task? picture = null;
            running = await DesktopAppHost.CreateAsync(hostOpts with
            {
                Upscaler = pref,
                OnStarting = Upscale,
                OnStartedAgain = async (appId, app) =>
                {
                    if (appId != "main") return;
                    nextWaits.TrySetResult();
                    await goesOn.Task.ConfigureAwait(false);
                    // A recording is of one App: the last.
                    if (recording is not null) await recording.EndAsync().ConfigureAwait(false);
                    recording = Record(app);
                    if (options.OnStarted is { } onStarted) await onStarted(running!, app).ConfigureAwait(false);
                    if (picture is { IsCompleted: false }) picture = running!.SplashScreen!.FadeOverAsync(app);
                },
                OnAppsChanged = () =>
                {
                    server?.AppsChanged();
                    hostOpts.OnAppsChanged?.Invoke();
                },
            }, thread, cancellationToken).ConfigureAwait(false);

            if (options.Http is not null)
            {
                server = await InspectionTransport.ServeHttpAsync(running.AppHost, options.Http, running.Thread.Serve, cancellationToken).ConfigureAwait(false);
                options.OnListening?.Invoke(server.Url);
            }

            using var wakeOnCancel = cancellationToken.Register(running.Thread.Wake);
            var main = running.AppHost.TryGetApp("main");
            if (main is not null)
            {
                recording = Record(main);
                if (options.OnStarted is { } onStarted) await onStarted(running, main).ConfigureAwait(false);
                if (running.SplashScreen is { } splash)
                {
                    // Nobody needs what the first App still loads once the next one is there.
                    await splash.HoldAsync(Task.WhenAny(main.Assets.SettledAsync(), nextWaits.Task), () =>
                    {
                        // The window notices only so that it is to close.
                        running.Thread.Invoke(running.TakeInput);
                        return !cancellationToken.IsCancellationRequested && !running.Window.CloseRequested;
                    }).ConfigureAwait(false);
                    picture = splash.FadeOverAsync(main);
                    AppDriver.Resume(main);
                }
            }
            goesOn.SetResult();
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
                if (options.StopOnFailure && running.AppHost.TryGetApp("main") is { } now && (failure = AppDriver.GetFailureCode(now)) is not null) break;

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
            if (recording is not null)
                await recording.EndAsync().ConfigureAwait(false);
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
            goesOn.TrySetCanceled(CancellationToken.None);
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
