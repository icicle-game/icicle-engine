using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class DevConsoleGpuTests
{
    private const int Width = 960;
    private const int Height = 540;

    private sealed class TestGpuHost(IGpu gpu, IHostInput input) : IRenderHost
    {
        public string Name => "test-gpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
        public IHostInput Input => input;
    }

    private static readonly HostInputEvent[] Toggle =
        [new KeyInputEvent("main", KeyPhase.Down, "Backquote", "`"), new TextInputEvent("main", "`"), new KeyInputEvent("main", KeyPhase.Up, "Backquote", "`")];

    private static HostInputEvent[] Press(string code) => [new KeyInputEvent("main", KeyPhase.Down, code, ""), new KeyInputEvent("main", KeyPhase.Up, code, "")];

    // How many pixels from row `from` to `to` are as bright as what the game drew, or as text.
    private static int Bright(byte[] rgba, int from, int to)
    {
        var count = 0;
        for (var i = from * Width * 4; i < to * Width * 4; i += 4)
            if (rgba[i] + rgba[i + 1] + rgba[i + 2] > 380) count++;
        return count;
    }

    [Fact]
    public async Task TheOpenConsoleIsDrawnOverTheWindowAndGoesWhenItCloses()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var input = new HostInputQueue();
        await using var app = App.Create(new AppOptions([InspectionPlugin.Instance, RenderPlugins.Default, DevConsolePlugin.Instance], Host: new TestGpuHost(gpu, input)));
        await app.StartAsync();
        var rpc = new InspectionServer(app).CreateDirectTransport();
        await rpc.CallNodeAsync("render.set_window_size", new JsonObject { ["width"] = Width, ["height"] = Height });
        var camera = app.World.Spawn();
        app.World.Insert(camera, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })));
        app.World.Insert(camera, CameraComponents.Camera.Init(("path", "icicle.2d"), ("clearColor", new[] { 0.6f, 0.7f, 0.5f, 1f })));

        async Task<byte[]> Shown(params HostInputEvent[] events)
        {
            input.Push(events);
            app.Step(1.0 / 60.0);
            await Renderer.StateOf(app).ScreenOverlay!.ReadyAsync();
            app.Step(1.0 / 60.0);
            var state = Renderer.StateOf(app);
            return await state.Session.ReadTextureAsync(state.Windows.GetOrThrow("main").LastTarget!);
        }

        var game = await Shown();
        Assert.Equal(Width * Height, Bright(game, 0, Height));

        // Only the line to type in, and nothing of the game below it is touched.
        var open = await Shown(Toggle);
        Assert.InRange(Bright(open, 0, 21), 20, 1000);
        Assert.Equal(Width * (Height - 21), Bright(open, 21, Height));

        await Shown(new TextInputEvent("main", "app.timeScale 2"));
        await Shown(Press("Enter"));
        var typed = await Shown(new TextInputEvent("main", "app."));
        // Two lines of what was run and said, the line, and under it two suggestions.
        Assert.InRange(Bright(typed, 0, 36), 200, 3000);
        Assert.InRange(Bright(typed, 57, 93), 200, 3000);
        Assert.Equal(Width * (Height - 95), Bright(typed, 95, Height));
        var picked = await Shown(Press("ArrowDown"));
        Assert.NotEqual(typed, picked);

        // However much it says, it takes no more than 40% of the Window.
        var console = app.World.GetObjectResource<DevConsole>(DevConsole.Resource)!;
        for (var i = 0; i < 30; i++) console.Run("help app");
        await Shown(new TextInputEvent("main", "x"));
        var full = await Shown();
        Assert.InRange(Bright(full, 0, 216), 2000, 60000);
        Assert.Equal(Width * (Height - 237), Bright(full, 237, Height));

        Assert.Equal(game, await Shown(Toggle));
    }
}
