using Icicle.Core;
using Icicle.Gpu;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

/// <summary>The logo and the name of the engine that a published Game shows while it starts.</summary>
[Collection("GpuTests")]
public sealed class SplashScreenGpuTests
{
    private const int Width = 1450, Height = 512;
    // The logo is this much larger than its file, and its middle is in the middle of the picture.
    private const double Scale = 1450 * 0.36 / 725;

    private sealed class Window : IPresentationTarget
    {
        private IGpuDevice? _device;
        public IGpuTexture? Shown { get; private set; }
        public uint Width => 160;
        public uint Height => 90;
        public float ScaleFactor => 1f;
        public GpuTextureFormat Format => GpuTextureFormat.Rgba8Unorm;
        public void Configure(IGpuDevice device, GpuTextureUsage usage)
        {
            if (ReferenceEquals(_device, device)) return;
            _device = device;
            Shown = device.CreateTexture(new GpuTextureDescriptor
            {
                Size = new GpuExtent3D(Width, Height, 1),
                Format = Format,
                Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
            });
        }
        public void Unconfigure() { }
        public IGpuTexture GetCurrentTexture() => Shown!;
        public void Present() { }
    }

    private sealed class Host(IGpu gpu, IPresentationTarget window) : IRenderHost
    {
        public string Name => "test-gpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu => gpu;
        public HostInputQueue Input { get; } = new();
        IHostInput IHost.Input => Input;
        public string GpuBackend => "vulkan-llvmpipe";
        public IReadOnlyDictionary<string, IPresentationTarget> PresentationTargets { get; } = new Dictionary<string, IPresentationTarget> { ["main"] = window };
    }

    private static async Task<RgbaImage> DrawnAsync(float cover, GpuColor under)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;
        using var picture = device.CreateTexture(new GpuTextureDescriptor
        {
            Size = new GpuExtent3D(Width, Height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });
        using (var encoder = device.CreateCommandEncoder())
        {
            using (var pass = encoder.BeginRenderPass(new GpuRenderPassDescriptor
            {
                ColorAttachments = [new GpuRenderPassColorAttachment { View = picture.CreateView(), ClearValue = under, LoadOp = GpuLoadOp.Clear, StoreOp = GpuStoreOp.Store }],
            })) pass.End();
            using var commands = encoder.Finish();
            device.Queue.Submit([commands]);
        }
        using var screen = new SplashScreen(new Window(), device);
        screen.Draw(picture, cover);
        return new RgbaImage(Width, Height, await session.ReadTextureAsync(picture));
    }

    // At a place in the file of the logo.
    private static (int R, int G, int B) At(RgbaImage image, double x, double y)
    {
        var i = 4 * ((int)(Height / 2 + (y - 128) * Scale) * Width + (int)(Width / 2 + (x - 362.5) * Scale));
        return (image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2]);
    }

    [Fact]
    public async Task ItShowsTheLogoAndTheNameOfTheEngine()
    {
        var image = await DrawnAsync(1f, new(1, 0, 0, 1));
        (int, int, int) ground = (13, 16, 21), white = (255, 255, 255), ice = (91, 188, 245), snow = (234, 242, 248);
        Assert.Equal(ground, At(image, 270, 128));
        Assert.Equal(white, At(image, 96, 60));
        var (r, g, b) = At(image, 20, 128);
        Assert.True(b > 200 && g is > 120 and < 200 && r < 90, $"The tile is {r}, {g}, {b}.");
        // The dot and the stem of the first i, the c, and the bar of the e.
        Assert.Equal(ice, At(image, 290 + 0.86 * 31, 24 + 0.86 * 44));
        Assert.Equal(ice, At(image, 290 + 0.86 * 31, 24 + 0.86 * 120));
        Assert.Equal(snow, At(image, 290 + 0.86 * 77, 24 + 0.86 * 127));
        Assert.Equal(ground, At(image, 290 + 0.86 * 117, 24 + 0.86 * 127));
        Assert.Equal(snow, At(image, 290 + 0.86 * 423, 24 + 0.86 * 127));
        Assert.Equal(ground, At(image, 1, 250));
    }

    [Fact]
    public async Task WhatIsUnderItShowsWhileItFades()
    {
        var image = await DrawnAsync(0.5f, new(1, 1, 1, 1));
        var (r, _, _) = At(image, 270, 128);
        Assert.InRange(r, 130, 138);
    }

    [Fact]
    public async Task TheGameStandsStillBehindItUntilItsFirstPictureIsWholeAndMissesWhatIsPressedMeanwhile()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var window = new Window();
        var host = new Host(gpu, window);
        var steps = 0;
        var (pressed, pads) = (new List<string>(), new List<GamepadInputEvent>());
        var game = new PluginDefinition("test.game", requires: [HostInputPlugin.Instance], register: [SystemDefinition.Define("test.step", on: CoreSchedules.Update, run: (InputFrameStore input) =>
        {
            steps++;
            pressed.AddRange(input.Events.OfType<KeyInputEvent>().Select(static key => key.Code));
            pads.AddRange(input.Events.OfType<GamepadInputEvent>());
        })]);
        await using var app = App.Create(new AppOptions([RenderPlugins.Default, game], Host: host));
        await app.StartAsync();
        app.World.Spawn(CoreComponents.Transform.Init(), CameraComponents.Camera.Init(("clearColor", new[] { 1f, 1f, 1f, 1f })), CameraComponents.Projection.Init());
        var state = Renderer.StateOf(app);
        var frames = new System.Collections.Concurrent.ConcurrentQueue<Action<double>>();
        void Press(string code) => host.Input.Push(new KeyInputEvent("main", KeyPhase.Down, code, code));
        Press("BeforeTheStart");
        var whole = new SplashScreen(window, state.Session.Device).FadeOverAsync(app);
        AppDriver.Start(app, frames.Enqueue);
        host.Input.Push(new FocusInputEvent("main", false));
        host.Input.Push(new GamepadInputEvent("main", 1, true, GamepadButton.A, [0.5f, 1f]));

        async Task<int> CornerAsync() => (await state.Session.ReadTextureAsync(window.Shown!))[0];
        var drawn = 0;
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); AppDriver.GetPaused(app) == true || drawn == 0; await Task.Delay(1))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(1), "The first picture did not become whole.");
            Press("BehindIt");
            if (!frames.TryDequeue(out var frame)) continue;
            frame(clock.Elapsed.TotalMilliseconds);
            drawn++;
            if (AppDriver.GetPaused(app) == false) break;
            Assert.InRange(await CornerAsync(), 0, 20);
            Assert.Equal(1, steps);
        }
        await whole.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(drawn > 1, "The first picture needed no pipeline that was still to be built.");

        async Task StepAsync(int until)
        {
            for (var i = 0; i < 500 && steps < until; i++, await Task.Delay(1))
                if (frames.TryDequeue(out var frame)) frame(1000 + i);
        }
        await Task.Delay(500);
        await StepAsync(2);
        Press("AfterIt");
        await StepAsync(3);
        Assert.InRange(await CornerAsync(), 150, 255);
        Assert.Null(state.SplashScreen);
        Assert.Equal(["AfterIt"], pressed);
        // It says only once that it is there.
        var pad = Assert.Single(pads);
        Assert.Equal((1, true, GamepadButton.None), (pad.GamepadId, pad.Connected, pad.Buttons));
        Assert.All(pad.Axes, static axis => Assert.Equal(0f, axis));
        Assert.False(app.World.GetObjectResource(HostInputPlugin.InputFrame)!.Focus().Focused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGameWhoseDeviceIsLostWaitsForItsFirstPictureOnTheNext(bool isStarted)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var window = new Window();
        using var host = new LoseableGpuHost(gpu) { PresentationTargets = new Dictionary<string, IPresentationTarget> { ["main"] = window } };
        var steps = 0;
        var game = new PluginDefinition("test.game", register: [SystemDefinition.Define("test.step", _ => steps++, on: CoreSchedules.Update)]);
        await using var app = App.Create(new AppOptions([RenderPlugins.Default, game], Host: host));
        await app.StartAsync();
        app.World.Spawn(CoreComponents.Transform.Init(), CameraComponents.Camera.Init(("clearColor", new[] { 1f, 1f, 1f, 1f })), CameraComponents.Projection.Init());
        var frames = new System.Collections.Concurrent.ConcurrentQueue<Action<double>>();
        var whole = new SplashScreen(window, Renderer.StateOf(app).Session.Device).FadeOverAsync(app);
        var covered = 0;
        AppDriver.Start(app, frames.Enqueue);
        if (isStarted && frames.TryDequeue(out var first)) first(0);

        host.CurrentDevice!.TriggerLost();
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); !whole.IsCompleted; await Task.Delay(1))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(1), "The first picture did not become whole.");
            if (!frames.TryDequeue(out var frame)) continue;
            frame(clock.Elapsed.TotalMilliseconds);
            if (AppDriver.GetPaused(app) != true) continue;
            Assert.Equal(1, steps);
            var state = Renderer.StateOf(app);
            if (state.IsDown || state.Session.Generation != 2) continue;
            Assert.Equal(13, (await state.Session.ReadTextureAsync(window.Shown!))[0]);
            covered++;
        }
        Assert.Equal(2, Renderer.LiveOf(app).Session.Generation);
        Assert.True(covered > 0, "The first picture on the next device needed no pipeline that was still to be built.");
        for (var i = 0; i < 500 && steps < 3; i++, await Task.Delay(1))
            if (frames.TryDequeue(out var frame)) frame(1000 + i);
        Assert.True(steps >= 3, $"The Game stopped after {steps} Steps.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGameThatGetsNoOtherDeviceEndsInsteadOfWaitingForItsFirstPicture(bool isStarted)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu) { PresentationTargets = new Dictionary<string, IPresentationTarget> { ["main"] = new Window() } };
        await using var app = App.Create(new AppOptions([RenderPlugins.Default], Host: host));
        await app.StartAsync();
        app.World.Spawn(CoreComponents.Transform.Init(), CameraComponents.Camera.Init(), CameraComponents.Projection.Init());
        var frames = new System.Collections.Concurrent.ConcurrentQueue<Action<double>>();
        var told = new List<string>();
        _ = FirstPicture.WholeAsync(app);
        AppDriver.Start(app, frames.Enqueue, new DriveOptions(OnPausedChange: (_, reason) => { if (reason is not null) told.Add(reason); }));
        if (isStarted && frames.TryDequeue(out var first)) first(0);

        host.IsGone = true;
        host.CurrentDevice!.TriggerLost();
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); AppDriver.GetFailureCode(app) is null; await Task.Delay(1))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "The Game still waits for a picture.");
            if (frames.TryDequeue(out var frame)) frame(clock.Elapsed.TotalMilliseconds);
        }
        Assert.EndsWith("There is no GPU any more.", Assert.Single(told));
        for (var i = 0; i < 20; i++, await Task.Delay(1))
            if (frames.TryDequeue(out var frame)) frame(0);
        Assert.Empty(frames);
    }

    [Fact]
    public async Task ItCoversTheAppThatTakesThePlaceOfTheOneItCovered()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var window = new Window();
        async Task<App> StartAsync()
        {
            var app = App.Create(new AppOptions([RenderPlugins.Default], Host: new Host(gpu, window)));
            await app.StartAsync();
            app.World.Spawn(CoreComponents.Transform.Init(), CameraComponents.Camera.Init(("clearColor", new[] { 1f, 1f, 1f, 1f })), CameraComponents.Projection.Init());
            return app;
        }
        var first = await StartAsync();
        var screen = new SplashScreen(window, Renderer.StateOf(first).Session.Device);
        _ = screen.FadeOverAsync(first);
        first.Step(0);
        await first.DisposeAsync();

        await using var next = await StartAsync();
        _ = screen.FadeOverAsync(next);
        next.Step(0);
        Assert.Equal(13, (await Renderer.StateOf(next).Session.ReadTextureAsync(window.Shown!))[0]);
    }

    [Fact]
    public async Task ItIsOverTheFirstFramesOfTheGameAndThenGone()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var window = new Window();
        await using var app = App.Create(new AppOptions([RenderPlugins.Default], Host: new Host(gpu, window)));
        await app.StartAsync();
        app.World.Spawn(CoreComponents.Transform.Init(), CameraComponents.Camera.Init(("clearColor", new[] { 1f, 1f, 1f, 1f })), CameraComponents.Projection.Init());
        var state = Renderer.StateOf(app);
        async Task<int> CornerAsync()
        {
            app.Step(1.0 / 60);
            return (await state.Session.ReadTextureAsync(window.Shown!))[0];
        }

        var bare = await CornerAsync();
        Assert.True(bare > 150, $"The game draws {bare}.");
        _ = new SplashScreen(window, state.Session.Device).FadeOverAsync(app);
        Assert.InRange(await CornerAsync(), 0, bare / 2);
        await Task.Delay(500);
        Assert.Equal(bare, await CornerAsync());
        Assert.Null(state.SplashScreen);
    }

    [Fact]
    public async Task ItStaysUntilTheGameHasLoadedUnlessTheWindowCloses()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var screen = new SplashScreen(new Window(), session.Device);
        var loaded = new TaskCompletionSource();
        var closed = false;

        var held = screen.HoldAsync(loaded.Task, () => true);
        await Task.Delay(SplashScreen.Shortest + TimeSpan.FromSeconds(0.3));
        Assert.False(held.IsCompleted);
        loaded.SetResult();
        await held.WaitAsync(TimeSpan.FromSeconds(30));

        var left = screen.HoldAsync(new TaskCompletionSource().Task, () => !closed);
        Assert.False(left.IsCompleted);
        closed = true;
        await left.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
