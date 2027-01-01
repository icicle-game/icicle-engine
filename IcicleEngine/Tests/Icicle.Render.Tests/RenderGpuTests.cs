using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Deform;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class RenderGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public Func<Task<IGpuDevice>>? SharedDeviceFactory { get; init; }
        public string GpuBackend => "vulkan-llvmpipe";
        public Dictionary<string, RgbaImage> Images { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> PngBytes { get; } = new(StringComparer.Ordinal);

        public Func<string, RgbaImage, Task> WriteImageAsync => (path, image) =>
        {
            Images[path] = image;
            PngBytes[path] = PngCodec.Encode(image, CompressionLevel.Fastest);
            return Task.CompletedTask;
        };
    }

    /// <summary>A Host that gives a GPU and cannot write files.</summary>
    private sealed class ReadOnlyGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-read-only";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
    }

    [Fact]
    public async Task AHostThatCannotWriteFilesRefusesAScreenshotAndAThumbnailFile()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default], Host: new ReadOnlyGpuHost(gpu)));
        await app.StartAsync();
        app.Assets.Create("icicle.mesh:test/cube.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        app.Step(1.0 / 60.0);
        var path = Path.Combine(Path.GetTempPath(), $"icicle-unwritable-{Guid.NewGuid():N}.png");

        foreach (var (method, parameters) in new[]
        {
            ("render.screenshot", new JsonObject { ["path"] = path }),
            ("render.thumbnail", new JsonObject { ["path"] = path, ["ref"] = "icicle.mesh:test/cube.mesh" }),
        })
        {
            var refused = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, method, parameters));
            Assert.Equal(IcicleErrorCodes.BadState, refused.Code);
            Assert.Contains("cannot write files", refused.Message, StringComparison.Ordinal);
        }
        Assert.False(File.Exists(path));

        var inline = (await CallRpcAsync(app, "render.thumbnail", new JsonObject
        {
            ["ref"] = "icicle.mesh:test/cube.mesh",
            ["size"] = 32,
            ["file"] = false,
            ["inline"] = "preview",
        }))!.AsObject();
        Assert.NotNull(inline["preview"]);
    }

    /// <summary>A Material whose picture comes later than itself.</summary>
    private sealed class LatePicture(Task<byte[]> picture) : IAssetSource
    {
        public string Id => "test.late";
        public string Prefix => "late/";
        public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default) => relativePath.EndsWith(".png", StringComparison.Ordinal)
            ? picture
            : Task.FromResult("""
                shadingModel = "icicle.unlit@2"
                [params]
                baseColorTexture = "icicle.texture:late/Red.png"
                """u8.ToArray());
    }

    // Whoever asks keeps the picture, so a white one would stay.
    [Fact]
    public async Task AThumbnailWaitsForThePicturesOfItsMaterial()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var picture = new TaskCompletionSource<byte[]>();
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, new PluginDefinition("test.files", register: [new LatePicture(picture.Task)])], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        const string Red = "icicle.material:late/Red.material";
        app.Assets.Load(Red);
        for (var i = 0; i < 200 && app.Assets.GetInfo(app.Assets.Lookup(Red)!.Value)!.State != AssetState.Ready; i++)
        {
            await Task.Delay(5);
            app.Step(1.0 / 60.0);
        }
        var request = new JsonObject { ["ref"] = Red, ["size"] = 32, ["file"] = false, ["inline"] = "preview" };
        var early = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, "render.thumbnail", (JsonObject)request.DeepClone()));
        Assert.True(early.Data!.ToJsonString().Contains("late/Red.png", StringComparison.Ordinal), early.Message);

        picture.SetResult(BakedTextureCodec.Encode(new BakedTexture { ColorSpace = TextureColorSpace.Srgb, Usage = TextureUsage.Atlas, Sampler = SamplerKind.NearestClamp, SourceSize = (1, 1), Width = 1, Height = 1, Levels = [[255, 0, 0, 255]] }));
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        var drawn = (await CallRpcAsync(app, "render.thumbnail", request))!["preview"]!["base64"]!.GetValue<string>();
        var middle = ReadPixel(PngCodec.Decode(Convert.FromBase64String(drawn)), 16, 16);
        Assert.True(middle[0] > 200 && middle[1] < 40 && middle[2] < 40, string.Join(' ', middle));
    }

    [Fact]
    public async Task FrameStatsSayWhyThereIsNoGpuFrameTime()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = await StartRenderAppAsync(new TestGpuHost(gpu));
        var expected = Renderer.Of(app).Session.Device.Features.Contains("timestamp-query") ? "no_samples" : "unsupported";

        var stats = (await CallRpcAsync(app, "render.frame_stats"))!.AsObject();

        Assert.False(stats.ContainsKey("gpuFrameMs"));
        Assert.Equal(expected, stats["gpuUnavailable"]!.GetValue<string>());
    }

    private static async Task<App> StartRenderAppAsync(TestGpuHost host, int width = 96, int height = 96)
    {
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = width, ["height"] = height });
        return app;
    }

    private static byte[] ReadPixel(RgbaImage img, int x, int y)
    {
        var i = (y * img.Width + x) * 4;
        return [img.Pixels[i], img.Pixels[i + 1], img.Pixels[i + 2], img.Pixels[i + 3]];
    }

    [Fact]
    public async Task DeviceLossRebuildsTheRenderSideInsideAStepOnTheSteppingThread()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var app = await StartRenderAppAsync(new TestGpuHost(gpu), 32, 32);
        try
        {
            app.Step(1.0 / 60.0);
            var first = Renderer.Of(app);
            var replays = new List<(int Thread, bool Stepping)>();
            await first.OnSession(_ => replays.Add((Environment.CurrentManagedThreadId, app.Stepping)));
            replays.Clear();

            var redraw = new CountingRedraw();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
            first.Session.Device.Destroy();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!first.Rebuilding && DateTime.UtcNow < deadline) await Task.Delay(5);
            Assert.True(first.Rebuilding);
            // A rebuild in progress is a transient state, so callers may retry what it rejected.
            Assert.Equal(IcicleErrorCodes.Busy, Assert.Throws<IcicleError>(() => Renderer.LiveOf(app)).Code);

            // Every stage of the rebuild asks for the frame that takes the next one, so Stepping only on request finishes it.
            var steppingThreads = new HashSet<int>();
            var consumed = 0;
            while ((ReferenceEquals(Renderer.Of(app), first) || Renderer.Of(app).Rebuilding) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5);
                if (redraw.Requests == consumed) continue;
                consumed = redraw.Requests;
                steppingThreads.Add(Environment.CurrentManagedThreadId);
                app.Step(1.0 / 60.0);
            }

            var rebuilt = Renderer.Of(app);
            Assert.NotSame(first, rebuilt);
            Assert.False(rebuilt.Rebuilding);
            Assert.Equal(2, rebuilt.Session.Generation);
            var replay = Assert.Single(replays);
            Assert.True(replay.Stepping, "the session setup was replayed outside a Step");
            Assert.Contains(replay.Thread, steppingThreads);

            var frames = rebuilt.Frames;
            app.Step(1.0 / 60.0);
            Assert.Equal(frames + 1, Renderer.Of(app).Frames);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private sealed class CountingRedraw : IRedrawRequest
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public void Request() => Interlocked.Increment(ref _requests);
    }

    [Fact]
    public async Task AFrameThatLeftPipelinesCompilingAsksForAnotherFrameOnceTheyAreReady()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        var compiled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new GpuCacheLifetimeTests.CountingDevice(native.Device, compiled.Task);
        var app = await StartRenderAppAsync(new TestGpuHost(gpu) { SharedDeviceFactory = () => Task.FromResult<IGpuDevice>(device) }, 32, 32);
        try
        {
            var redraw = new CountingRedraw();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", "icicle.forwardPlus")));
            app.Step(1.0 / 60.0);
            var pipelines = Renderer.StateOf(app).Session.Pipelines;
            Assert.True(pipelines.HasPending);
            await Task.Delay(50);
            Assert.Equal(0, redraw.Requests);

            compiled.SetResult();
            await pipelines.ReadyAsync();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (redraw.Requests == 0 && DateTime.UtcNow < deadline) await Task.Delay(5);
            Assert.True(redraw.Requests > 0);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ScreenTextLoadFailureOffTheFrameThreadBecomesANoticeOnlyInsideTheNextStep()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var app = await StartRenderAppAsync(new TestGpuHost(gpu), 32, 32);
        try
        {
            app.Step(1.0 / 60.0);
            Icicle.Text.TextEngine.RegisterDefaultBackendFactory(
                static () => Task.FromException<Icicle.Text.ITextRasterBackend>(new InvalidOperationException("no text backend")));
            app.World.GetObjectResource<ScreenState>(CoreResources.ScreenMessages)!.Print("hello");
            var state = Renderer.StateOf(app);

            await Task.Run(() => state.ScreenOverlay!.ReadyAsync());

            Assert.Empty(state.Notices);
            app.Step(1.0 / 60.0);
            Assert.Contains(app.Log.Read().Records, r =>
                r.Level == LogLevel.Warn && r.Message == "Screen messages are not drawn: no text backend");
        }
        finally
        {
            Icicle.Text.TextEngine.RegisterDefaultBackendFactory(null);
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ScreenTextClearsItsGlyphCacheForAFacesChangeOnAWorkerOnlyAtTheNextRasterize()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = await StartRenderAppAsync(host, 32, 32);
        try
        {
            using var text = new ScreenText(app.World, host, static _ => { });
            await text.LoadAsync();
            var engine = text.Engine!;
            var g = engine.Layout("A", new Icicle.Text.TextStyle("ui", 13f, 18f)).Glyphs[0];
            text.Rasterize(g.Instance, (uint)g.Glyph, 13 * 64, 0);
            text.Rasterize(g.Instance, (uint)g.Glyph, 13 * 64, 1);
            Assert.Equal(2, text.CachedGlyphs);

            await Task.Run(() => engine.RegisterFace(Icicle.Text.BundledFonts.ReadBytes("Inter.ttf"), "screen-text-faces-changed"));

            Assert.Equal(2, text.CachedGlyphs);
            text.Rasterize(g.Instance, (uint)g.Glyph, 13 * 64, 0);
            Assert.Equal(1, text.CachedGlyphs);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task AllBuiltInShadingModelsLinkAndCompileZeroErrorsOnNaga()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        using var textures = new TextureTable(pages.White);
        using var geometry = new GeometryPool(session);
        using var instances = new InstancePool(session);
        var views = new RenderViews();
        var frame = new StaticFrameInputs();

        using var fp = new ForwardPlusRenderer(new OpaqueGeometryOptions
        {
            Session = session,
            Models = BuiltInShadingModels.All,
            Geometry = geometry,
            Instances = instances,
            Textures = textures,
            Pages = pages,
            Views = views,
            Frame = frame,
            ShadowMapSize = 256,
        });

        // Add opaque + mask materials for every built-in ShadingModel so every bucket pipeline compiles.
        foreach (var model in BuiltInShadingModels.All)
        {
            fp.Materials.Add(MaterialData.Create(model));
            if (model.Id != BuiltInShadingModels.PositionOnly.Id)
            {
                fp.Materials.Add(MaterialData.Create(
                    model,
                    renderState: new RenderState { AlphaMode = AlphaMode.Mask, AlphaCutoff = 0.5f, DoubleSided = true }));
            }
        }

        // Also request Path2d transparent2d pipelines for all built-in models.
        using var spritePool = new SpritePool();
        using var path2d = new Path2dRenderer(new Path2dOptions
        {
            Session = session,
            Pool = spritePool,
            Views = views,
            Pages = pages,
            Textures = textures,
            Models = BuiltInShadingModels.All,
        });
        foreach (var model in BuiltInShadingModels.All)
        {
            var mSlot = path2d.Materials.Add(MaterialData.Create(model));
            var bucket = path2d.Materials.DrawBucketOf(mSlot, 0);
            if (bucket is int b) path2d.PipelineOf(b);
        }

        // Trigger compilation of every Forward+ bucket & culler kernel.
        await fp.ReadyAsync();
        await path2d.ReadyAsync();
        await session.Pipelines.ReadyAsync();

        var failures = new List<string>();
        foreach (var (key, info) in session.Pipelines.Entries())
        {
            if (info.Status != PipelineStatus.Ready)
            {
                var msgs = string.Join("; ", info.Diagnostics.Select(d => $"{d.Module}:{d.Line}:{d.Column} {d.Message}"));
                failures.Add($"{key} => {info.Status}: {msgs}");
            }
        }
        Assert.Empty(failures);
    }

    [Fact]
    public async Task GeometryPoolGrowAndInstancePool128ByteSlotLifecycle()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var geometry = new GeometryPool(session);
        var boxA = geometry.Add(Primitives.CreateBox(0.5f, 0.5f, 0.5f));
        // Force growth with several spheres.
        var spheres = new List<GeometryMesh>();
        for (var i = 0; i < 6; i++)
            spheres.Add(geometry.Add(Primitives.CreateSphere(1f, 20, 12)));

        // Verify boxA's position data survived CopyBufferToBuffer grow.
        var headerBytes = await session.ReadBufferAsync(geometry.Buffer, 0, 48);
        var header = MemoryMarshal.Cast<byte, uint>(headerBytes.AsSpan());
        Assert.Equal(12u, header[0]);
        var posBytes = await session.ReadBufferAsync(geometry.Buffer, (ulong)(header[0] + boxA.VertexBase * 3) * 4ul, 12);
        var pos = MemoryMarshal.Cast<byte, float>(posBytes.AsSpan());
        Assert.True(MathF.Abs(pos[0]) is > 0.49f and < 0.51f);

        // Verify InstancePool 128 B slot layout, 64-bit Entity.Raw key, prevWorlds, and Free clearing cluster_count.
        using var instances = new InstancePool(session);
        var entityRaw = (7ul << 32) | 42ul;
        var slot = instances.Allocate(entityRaw, 1);
        Assert.Equal(entityRaw, instances.EntityOf(slot));
        var world = (float[])ViewMath.Identity3x4.Clone();
        world[3] = 3.5f;
        instances.Write(slot, new InstanceRecord
        {
            World = world,
            Bounds = [0f, 0f, 0f, 1f],
            FirstCluster = 2u,
            ClusterCount = 5u,
            Material = 1u,
            Flags = 0u,
            DeformVertexBase = 0u,
            StaticVertexBase = 0u,
            SdfId = 9u,
            PageBase = 4u,
        });
        var buf = instances.Upload(session);
        var slotBytes = await session.ReadBufferAsync(buf, (ulong)(slot * InstancePool.RecordBytes), (ulong)InstancePool.RecordBytes);
        var slotU32 = MemoryMarshal.Cast<byte, uint>(slotBytes.AsSpan());
        var slotF32 = MemoryMarshal.Cast<byte, float>(slotBytes.AsSpan());
        Assert.Equal(3.5f, slotF32[3]);
        Assert.Equal(2u, slotU32[16]); // first_cluster
        Assert.Equal(5u, slotU32[17]); // cluster_count
        Assert.Equal(5u, slotU32[23]); // leaf_cluster_count
        Assert.Equal(9u, slotU32[24]); // sdf_id
        Assert.Equal(4u, slotU32[25]); // page_base

        instances.AdvancePrevWorlds();
        var prevBuf = instances.UploadPrevWorlds(session);
        var prevBytes = await session.ReadBufferAsync(prevBuf, (ulong)(slot * InstancePool.PrevWorldBytes), 48);
        Assert.Equal(3.5f, MemoryMarshal.Cast<byte, float>(prevBytes.AsSpan())[3]);

        instances.Free(entityRaw);
        buf = instances.Upload(session);
        var freedBytes = await session.ReadBufferAsync(buf, (ulong)(slot * InstancePool.RecordBytes), (ulong)InstancePool.RecordBytes);
        Assert.Equal(0u, MemoryMarshal.Cast<byte, uint>(freedBytes.AsSpan())[17]); // cluster_count zeroed
    }

    [Fact]
    public async Task SceneTransitionReclaimsPreviousGpuGeometryAfterEachSwitch()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var files = new Dictionary<string, byte[]>();
        foreach (var level in new[] { "east", "west" })
        {
            files[level + ".mesh"] = BakedMeshCodec.Encode(BakedMesh.FromMeshData(Primitives.CreateBox()));
            files[level + ".scene"] = System.Text.Encoding.UTF8.GetBytes($"""
                format = "icicle.scene@1"
                [components]
                "icicle.MeshRenderer" = 1
                [[entities]]
                id = "player"
                [entities.components."icicle.MeshRenderer"]
                mesh = "icicle.mesh:{level}.mesh"
                """);
        }
        var source = new MemoryAssetSource("game.files", files);
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default,
            new PluginDefinition("game.level", register: [source])], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        var residency = app.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)!;
        var before = residency.Geometry.Stats().Bytes.Used;
        var active = before;
        using var levels = new SceneTransition(app.World);
        for (int i = 0; i < 20; i++)
        {
            string name = i % 2 == 0 ? "east" : "west";
            levels.Request($"icicle.scene:{name}.scene");
            for (int retry = 0; retry < 4 && levels.State == SceneTransitionState.Loading; retry++)
            {
                await app.Assets.SettledAsync();
                app.Step(0);
                levels.Update();
            }
            Assert.True(levels.State == SceneTransitionState.Active, levels.Error);
            app.Step(1.0 / 60);
            var bytes = residency.Geometry.Stats().Bytes.Used;
            if (i == 0) active = bytes;
            Assert.True(active > before);
            Assert.Equal(active, bytes);
            Assert.Equal($"icicle.mesh:{name}.mesh", Assert.Single(residency.Report().Assets, a => a.Kind == "icicle.mesh").Asset);
        }
        levels.Dispose();
        app.Step(1.0 / 60);
        Assert.Equal(before, residency.Geometry.Stats().Bytes.Used);
    }

    [Fact]
    public async Task PendingOpaqueMaterialDoesNotOccludeAReadyMaterialSharingItsPrepass()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        var device = new GpuCacheLifetimeTests.CountingDevice(native.Device);
        var host = new TestGpuHost(gpu) { SharedDeviceFactory = () => Task.FromResult<IGpuDevice>(device) };
        await using var app = await StartRenderAppAsync(host, 64, 64);
        var mesh = app.Assets.Create("icicle.mesh:box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        var white = app.Assets.Create("icicle.material:white", MaterialData.Create(BuiltInShadingModels.Unlit));
        app.World.Spawn(CoreComponents.Transform.Init(),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", white)));
        app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
            CameraComponents.Camera.Init(("path", "icicle.forwardPlus")));

        var state = Renderer.StateOf(app);
        async Task<byte[]> CenterAsync()
        {
            app.Step(1.0 / 60.0);
            var pixels = await state.Session.ReadTextureAsync(state.Windows.GetOrThrow("main").LastTarget!);
            const int offset = 4 * (32 * 64 + 32);
            return pixels[offset..(offset + 3)];
        }

        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        var background = await CenterAsync();
        Assert.All(background, channel => Assert.True(channel > 120));
        var compiled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.HoldPipelines = compiled.Task;
        try
        {
            var red = app.Assets.Create("icicle.material:red", MaterialData.Create(BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?> { ["baseColorFactor"] = new JsonArray(1.0, 0.0, 0.0, 1.0) }));
            app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 1.25f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", red)));
            var pending = await CenterAsync();
            Assert.True(state.Session.Pipelines.HasPending);
            Assert.Equal(background, pending);
        }
        finally
        {
            compiled.SetResult();
            await state.Session.Pipelines.ReadyAsync();
        }
        var foreground = await CenterAsync();
        Assert.True(foreground[0] > foreground[1] + 60);
    }

    [Fact]
    public async Task GizmosAndTheGridAreDrawnOnlyInTheViewTheEditorsCameraTakesOver()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        await using var app = await StartRenderAppAsync(host, 96, 96);
        Entity Camera(float height, params (string, object?)[] fields) => app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })),
            CameraComponents.Projection.Init(("kind", "orthographic"), ("scaling", "fixedHeight"), ("height", height), ("near", 0.1f), ("far", 100f)),
            CameraComponents.Camera.Init(fields));
        Camera(10f, ("path", "icicle.forwardPlus"), ("clearColor", new[] { 0f, 0f, 0f, 1f }));
        var hud = Camera(2f, ("path", "icicle.2d"), ("order", 1), ("clear", "none"));
        await CallRpcAsync(app, "render.set_view_override", JsonNode.Parse("""
            {"override":{"transform":{"translation":[0,0,5],"rotation":[0,0,0,1]},"projection":{"kind":"orthographic","height":10,"near":0.1,"far":100}}}
            """)!.AsObject());
        await CallRpcAsync(app, "render.set_grid", new JsonObject { ["grid"] = new JsonObject { ["plane"] = "xy" } });
        await CallRpcAsync(app, "render.debug_draw", JsonNode.Parse("""
            {"layer":"gizmo","windows":["main"],"shapes":[{"kind":"polyline","points":[[-0.5,0.5,0],[0.5,0.5,0]],"width":3,"color":[1,1,0,1]}]}
            """)!.AsObject());
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        async Task<string> ShotAsync()
        {
            app.Step(1.0 / 60.0);
            return (await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "shot/views.png" }))!["pixelHash"]!.GetValue<string>();
        }

        var withHud = await ShotAsync();
        // The line is 1 of the 10 units of the Editor's View, and half the View of the other Camera.
        Assert.True(ReadPixel(host.Images["shot/views.png"], 48, 43)[0] > 100, "the line shows");
        app.World.Despawn(hud);

        Assert.Equal(await ShotAsync(), withHud);
    }

    [Fact]
    public async Task ForwardPlusRendersPbrCubeAndSupportsPickAndRpcSuite()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        await using var app = await StartRenderAppAsync(host, 96, 96);

        var meshHandle = app.Assets.Create("icicle.mesh:test/cube.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        var matData = MaterialData.Create(
            BuiltInShadingModels.Pbr,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
            {
                ["baseColorFactor"] = new JsonArray
                {
                    (JsonNode?)JsonValue.Create(0.95),
                    (JsonNode?)JsonValue.Create(0.15),
                    (JsonNode?)JsonValue.Create(0.1),
                    (JsonNode?)JsonValue.Create(1.0),
                },
                ["roughnessFactor"] = JsonValue.Create(0.5),
            });
        var matHandle = app.Assets.Create("icicle.material:test/red.mat", matData);

        var cube = app.World.Spawn();
        app.World.Insert(cube, CoreComponents.SceneId, "hero-cube");
        app.World.Insert(cube, CoreComponents.Transform.Init());
        app.World.Insert(cube, MeshRendererComponents.MeshRenderer.Init(("mesh", meshHandle), ("material", matHandle)));

        var cam = app.World.Spawn();
        app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })));
        app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
        app.World.Insert(cam, CameraComponents.Camera.Init(("path", "icicle.forwardPlus"), ("clearColor", new[] { 0.05f, 0.08f, 0.16f, 1.0f })));

        // Step once to ingest assets, compile pipelines, and render.
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);

        // 1. Screenshot + inline preview + PNG validity + foreground vs background contrast.
        var shotJson = (await CallRpcAsync(app, "render.screenshot", new JsonObject
        {
            ["path"] = "shot/pbr.png",
            ["inline"] = "preview",
        }))!.AsObject();
        Assert.False(shotJson["likelyBlank"]!.GetValue<bool>());
        Assert.Null(shotJson["failedPipelines"]);
        Assert.Null(shotJson["stale"]);
        Assert.Equal(96, shotJson["width"]!.GetValue<int>());
        Assert.Equal(96, shotJson["height"]!.GetValue<int>());
        Assert.NotNull(shotJson["preview"]?["base64"]?.GetValue<string>());

        var png = host.PngBytes["shot/pbr.png"];
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);

        var img = host.Images["shot/pbr.png"];
        var bg = ReadPixel(img, 2, 2);
        var center = ReadPixel(img, 48, 48);
        // Center of red cube must be clearly red-dominant and distinct from dark blue background.
        Assert.True(center[0] > center[2] + 60, $"Expected red cube center, got RGBA=({center[0]},{center[1]},{center[2]},{center[3]})");
        Assert.True(Math.Abs(center[0] - bg[0]) > 60, $"Expected foreground != background, center={center[0]}, bg={bg[0]}");

        // 2. render.pick center hit + world point + corner miss.
        var hit = (await CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 48, ["y"] = 48 }))!.AsObject();
        Assert.Equal(cube.Raw, hit["entity"]!.GetValue<ulong>());
        Assert.Equal("hero-cube", hit["sceneId"]!.GetValue<string>());
        var pt = hit["point"]!.AsArray();
        Assert.InRange(pt[2]!.GetValue<double>(), 0.45, 0.55);

        var miss = await CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 2, ["y"] = 2 });
        Assert.Null(miss);

        // 3. render.pick_rect finds cube.
        var rectRes = (await CallRpcAsync(app, "render.pick_rect", new JsonObject
        {
            ["x"] = 24,
            ["y"] = 24,
            ["width"] = 48,
            ["height"] = 48,
        }))!.AsObject();
        Assert.Single(rectRes["entities"]!.AsArray());
        Assert.Equal(cube.Raw, rectRes["entities"]!.AsArray()[0]!["entity"]!.GetValue<ulong>());

        // 4. View modes (normals, depth, instances, unlit, wireframe, lit).
        foreach (var mode in new[] { "normals", "depth", "instances", "unlit", "wireframe" })
        {
            await CallRpcAsync(app, "render.set_view_mode", new JsonObject { ["mode"] = mode });
            var mShot = (await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"shot/{mode}.png" }))!.AsObject();
            Assert.False(mShot["likelyBlank"]!.GetValue<bool>());
            Assert.Null(mShot["failedPipelines"]);
        }
        await CallRpcAsync(app, "render.set_view_mode", new JsonObject { ["mode"] = "lit" });

        // 5. Highlight, DebugDraw, Grid, and RenderHiding.
        await CallRpcAsync(app, "render.set_highlight", new JsonObject
        {
            ["entities"] = new JsonArray { (JsonNode?)JsonValue.Create("hero-cube") },
            ["color"] = new JsonArray { (JsonNode?)JsonValue.Create(0.0), (JsonNode?)JsonValue.Create(1.0), (JsonNode?)JsonValue.Create(0.0), (JsonNode?)JsonValue.Create(1.0) },
        });
        await CallRpcAsync(app, "render.debug_draw", new JsonObject
        {
            ["layer"] = "gizmo",
            ["shapes"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["kind"] = "polyline",
                    ["points"] = new JsonArray
                    {
                        (JsonNode?)new JsonArray { (JsonNode?)JsonValue.Create(-1.0), (JsonNode?)JsonValue.Create(0.0), (JsonNode?)JsonValue.Create(0.0) },
                        (JsonNode?)new JsonArray { (JsonNode?)JsonValue.Create(1.0), (JsonNode?)JsonValue.Create(0.0), (JsonNode?)JsonValue.Create(0.0) },
                    },
                    ["width"] = 3.0,
                    ["color"] = new JsonArray { (JsonNode?)JsonValue.Create(1.0), (JsonNode?)JsonValue.Create(1.0), (JsonNode?)JsonValue.Create(0.0), (JsonNode?)JsonValue.Create(1.0) },
                },
            },
        });
        await CallRpcAsync(app, "render.set_grid", new JsonObject { ["grid"] = new JsonObject { ["plane"] = "xz" } });
        var overlayShot = (await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "shot/overlay.png" }))!.AsObject();
        Assert.NotEqual(shotJson["pixelHash"]!.GetValue<string>(), overlayShot["pixelHash"]!.GetValue<string>());
        Assert.Null(overlayShot["failedPipelines"]);

        await CallRpcAsync(app, "render.set_hidden", new JsonObject
        {
            ["entities"] = new JsonArray { (JsonNode?)JsonValue.Create(cube.Raw) },
        });
        app.Step(1.0 / 60.0);
        Assert.Null(await CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 48, ["y"] = 48 }));
        await CallRpcAsync(app, "render.set_hidden", new JsonObject
        {
            ["entities"] = new JsonArray(),
        });
        app.Step(1.0 / 60.0);

        // 6. Thumbnails (texture cached, mesh, material).
        var texData = new byte[4 * 4 * 4];
        for (var i = 0; i < texData.Length; i += 4) { texData[i] = 40; texData[i + 1] = 200; texData[i + 2] = 90; texData[i + 3] = 255; }
        app.Assets.Create("icicle.texture:test/green.tex", new BakedTexture
        {
            ColorSpace = TextureColorSpace.Srgb,
            Usage = TextureUsage.Atlas,
            Sampler = SamplerKind.LinearClamp,
            SourceSize = (4, 4),
            Width = 4,
            Height = 4,
            Levels = [texData],
        });
        app.Step(1.0 / 60.0);

        var t1 = (await CallRpcAsync(app, "render.thumbnail", new JsonObject { ["ref"] = "icicle.texture:test/green.tex", ["size"] = 32, ["inline"] = "preview", ["file"] = false }))!.AsObject();
        Assert.Null(t1["cached"]);
        var t2 = (await CallRpcAsync(app, "render.thumbnail", new JsonObject { ["ref"] = "icicle.texture:test/green.tex", ["size"] = 32, ["inline"] = "preview", ["file"] = false }))!.AsObject();
        Assert.True(t2["cached"]!.GetValue<bool>());

        var meshThumb = (await CallRpcAsync(app, "render.thumbnail", new JsonObject { ["ref"] = "icicle.mesh:test/cube.mesh", ["size"] = 48, ["inline"] = "preview", ["file"] = false }))!.AsObject();
        Assert.Equal(48, meshThumb["width"]!.GetValue<int>());
        var matThumb = (await CallRpcAsync(app, "render.thumbnail", new JsonObject { ["ref"] = "icicle.material:test/red.mat", ["size"] = 48, ["inline"] = "preview", ["file"] = false }))!.AsObject();
        Assert.Equal(48, matThumb["width"]!.GetValue<int>());

        // 7. Window management & remaining render.* RPCs.
        await CallRpcAsync(app, "render.add_window", new JsonObject { ["window"] = "aux", ["width"] = 64, ["height"] = 64 });
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["window"] = "aux", ["width"] = 48, ["height"] = 48 });
        await CallRpcAsync(app, "render.set_screen_layout", new JsonObject { ["window"] = "aux", ["scale"] = 1.5 });
        var vInfo = (await CallRpcAsync(app, "render.view_info"))!.AsObject();
        Assert.Equal(2, vInfo["windows"]!.AsArray().Count);
        await CallRpcAsync(app, "render.remove_window", new JsonObject { ["window"] = "aux" });

        var bounds = (await CallRpcAsync(app, "render.bounds", new JsonObject { ["entities"] = new JsonArray { (JsonNode?)JsonValue.Create(cube.Raw) } }))!.AsObject();
        var stringBounds = await CallRpcAsync(app, "render.bounds", new JsonObject
        {
            ["entities"] = new JsonArray(JsonValue.Create(cube.Raw.ToString(System.Globalization.CultureInfo.InvariantCulture))),
        });
        Assert.True(JsonNode.DeepEquals(bounds, stringBounds));
        Assert.InRange(bounds["min"]!.AsArray()[0]!.GetValue<double>(), -0.51, -0.49);
        Assert.InRange(bounds["max"]!.AsArray()[0]!.GetValue<double>(), 0.49, 0.51);

        // Spawned under a parent since the last Step.
        var holder = app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 0f, 100f, 0f })));
        var child = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 10f, 0f })),
            CoreComponents.ChildOf.Init(("parent", holder)),
            MeshRendererComponents.MeshRenderer.Init(("mesh", meshHandle), ("material", matHandle)));
        var childBounds = (await CallRpcAsync(app, "render.bounds", new JsonObject { ["entities"] = new JsonArray { (JsonNode?)JsonValue.Create(child.Raw) } }))!.AsObject();
        Assert.Equal(109.5, childBounds["min"]!.AsArray()[1]!.GetValue<double>(), 3);
        Assert.Equal(110.5, childBounds["max"]!.AsArray()[1]!.GetValue<double>(), 3);
        app.World.Despawn(holder);

        var snap = (await CallRpcAsync(app, "render.graph_snapshot"))!.AsObject();
        var snapPasses = snap["passes"]!.AsArray();
        Assert.True(snapPasses.Count >= 4);
        Assert.All(snapPasses, p => Assert.True(p!.AsObject().ContainsKey("culled")));
        var dev = (await CallRpcAsync(app, "render.device_info"))!.AsObject();
        Assert.Equal("vulkan-llvmpipe", dev["backend"]!.GetValue<string>());
        double Counter(string id) => app.Registry.GetEntries(PerfCounter.Kind).Single(e => e.Id == id).Value.Read(app.World);
        Assert.True(Counter("icicle.render.draws") >= 1);
        Assert.True(Counter("icicle.render.passes") >= 4);
        Assert.True(Counter("icicle.render.dispatches") >= 1);
        var frame = (await CallRpcAsync(app, "render.frame_stats"))!.AsObject();
        var gpuMemory = frame["gpuMemory"]!.AsObject();
        Assert.True(gpuMemory["buffers"]!.GetValue<int>() > 0);
        Assert.True(gpuMemory["bufferBytes"]!.GetValue<ulong>() > 0);
        Assert.True(gpuMemory["textures"]!.GetValue<int>() > 0);
        Assert.True(gpuMemory["textureBytes"]!.GetValue<ulong>() > 0);
        await CallRpcAsync(app, "render.set_pass_timing", new JsonObject { ["enabled"] = true });
        Assert.True((await CallRpcAsync(app, "render.gpu_profiles"))!.AsObject()["passTiming"]!.GetValue<bool>());
        var paths = (await CallRpcAsync(app, "render.paths"))!.AsObject();
        Assert.True(paths["paths"]!.AsArray().Count >= 2);
        var fpPath = (await CallRpcAsync(app, "render.get_path", new JsonObject { ["id"] = "icicle.forwardPlus" }))!.AsObject();
        Assert.Equal("icicle.forwardPlus", fpPath["id"]!.GetValue<string>());
        Assert.Equal(["3d", "3d", "2d"], new[] { "icicle.forwardPlus", "icicle.deferred", "icicle.2d" }.Select(id => paths["paths"]!.AsArray().Single(path => path!["id"]!.GetValue<string>() == id)!["kind"]!.GetValue<string>()));
        Assert.Equal("2d", (await CallRpcAsync(app, "render.set_path", new JsonObject { ["id"] = "icicle.2d", ["features"] = new JsonArray() }))!["kind"]!.GetValue<string>());
        var models = (await CallRpcAsync(app, "render.shading_models"))!.AsObject();
        Assert.StartsWith("icicle.pbr@", models["default"]!.GetValue<string>());
        Assert.NotNull(await CallRpcAsync(app, "render.lighting_info"));
        var res = (await CallRpcAsync(app, "render.residency"))!.AsObject();
        Assert.True(res["assets"]!.AsArray().Count >= 3);
        var one = (await CallRpcAsync(app, "render.residency", new JsonObject { ["ref"] = "icicle.mesh:test/cube.mesh" }))!.AsObject();
        Assert.Equal("icicle.mesh:test/cube.mesh", Assert.Single(one["assets"]!.AsArray())!["asset"]!.GetValue<string>());
        foreach (var none in new[] { "icicle.mesh:test/cone.mesh", "cube" })
        {
            var unknown = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, "render.residency", new JsonObject { ["ref"] = none }));
            Assert.Equal(IcicleErrorCodes.UnknownName, unknown.Code);
        }
        var cStats = (await CallRpcAsync(app, "render.cluster_stats"))!.AsObject();
        Assert.True(cStats["candidateClusters"]!.GetValue<uint>() >= 1u);
    }

    [Theory]
    [InlineData("world.mutate_components", """{"entity": "eye", "components": {"icicle.Transform": {"translation": [0, 0, 4]}}}""")]
    [InlineData("world.apply", """{"ops": [{"op": "set_resource", "resource": "icicle.LightmapGI", "value": {"intensity": 2}}]}""")]
    [InlineData("render.set_hidden", """{"entities": ["eye"]}""")]
    [InlineData("render.set_view_override", """{"override": {"transform": {"translation": [0, 0, 5], "rotation": [0, 0, 0, 1]}, "projection": {"kind": "perspective", "fovY": 1, "near": 0.1, "far": 50}}}""")]
    public async Task AnAnswerFromTheLastFrameSaysThatSomethingWasWrittenSince(string method, string parameters)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = await StartRenderAppAsync(new TestGpuHost(gpu), 32, 32);
        app.World.Spawn(
            CoreComponents.SceneId.Init("eye"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("near", 0.1f), ("far", 100f)),
            CameraComponents.Camera.Init(("path", "icicle.forwardPlus")));
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
        async Task<(bool Shot, bool Pick)> StaleAsync()
        {
            var shot = await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "shot/stale.png" });
            var pick = await CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 16, ["y"] = 16 });
            return (shot!["stale"] is not null, pick?["stale"] is not null);
        }

        // Writing the picture to a file writes nothing in the App.
        Assert.Equal((false, false), await StaleAsync());
        await CallRpcAsync(app, method, JsonNode.Parse(parameters)!.AsObject());
        Assert.Equal((true, true), await StaleAsync());
        app.Step(1.0 / 60.0);
        Assert.Equal((false, false), await StaleAsync());
    }

    [Fact]
    public async Task ToonHullOutlineProducesDistinctSilhouettePixels()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        await using var app = await StartRenderAppAsync(host, 96, 96);

        var meshHandle = app.Assets.Create("icicle.mesh:test/toon_box.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        var toonMat = MaterialData.Create(
            BuiltInShadingModels.Toon,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
            {
                ["baseColorFactor"] = new JsonArray { (JsonNode?)JsonValue.Create(0.9), (JsonNode?)JsonValue.Create(0.1), (JsonNode?)JsonValue.Create(0.1), (JsonNode?)JsonValue.Create(1.0) },
                ["shadeColorFactor"] = new JsonArray { (JsonNode?)JsonValue.Create(0.7), (JsonNode?)JsonValue.Create(0.05), (JsonNode?)JsonValue.Create(0.05) },
                ["outlineWidthMode"] = JsonValue.Create("worldCoordinates"),
                ["outlineWidthFactor"] = JsonValue.Create(0.14),
                ["outlineColorFactor"] = new JsonArray { (JsonNode?)JsonValue.Create(0.0), (JsonNode?)JsonValue.Create(0.95), (JsonNode?)JsonValue.Create(1.0) },
                ["outlineLightingMixFactor"] = JsonValue.Create(0.0),
            });
        var matHandle = app.Assets.Create("icicle.material:test/toon.mat", toonMat);

        var entity = app.World.Spawn();
        app.World.Insert(entity, CoreComponents.Transform.Init());
        app.World.Insert(entity, MeshRendererComponents.MeshRenderer.Init(("mesh", meshHandle), ("material", matHandle)));

        var cam = app.World.Spawn();
        app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.2f })));
        app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
        app.World.Insert(cam, CameraComponents.Camera.Init(("path", "icicle.forwardPlus"), ("clearColor", new[] { 0.0f, 0.0f, 0.0f, 1.0f })));

        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);

        var shot = (await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "shot/toon.png" }))!.AsObject();
        Assert.Null(shot["failedPipelines"]);
        var img = host.Images["shot/toon.png"];
        var bodyPixels = 0;
        var outlinePixels = 0;
        for (var i = 0; i < img.Pixels.Length; i += 4)
        {
            byte r = img.Pixels[i], g = img.Pixels[i + 1], b = img.Pixels[i + 2];
            if (r > 180 && r > g + 60 && r > b + 60) bodyPixels++;
            if (r < 90 && g > 140 && b > 140) outlinePixels++;
        }
        var tc = ReadPixel(img, 48, 48);
        var te = ReadPixel(img, 32, 48);
        Assert.True(bodyPixels > 100, $"Expected >100 red toon body pixels, got {bodyPixels} (outline={outlinePixels}, center=({tc[0]},{tc[1]},{tc[2]},{tc[3]}), edge=({te[0]},{te[1]},{te[2]},{te[3]}), mean={shot["meanColor"]})");
        Assert.True(outlinePixels > 40, $"Expected >40 cyan hull outline pixels, got {outlinePixels} (body={bodyPixels}, center=({tc[0]},{tc[1]},{tc[2]},{tc[3]}), edge=({te[0]},{te[1]},{te[2]},{te[3]}))");
    }

    [Fact]
    public async Task Path2dDrawsOverlappingSpritesInSortKeyOrderAndDecodesHighBitPickIds()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        await using var app = await StartRenderAppAsync(host, 100, 100);

        // Orthographic 2D camera: height = 10m -> 10 px/m, centered at (0,0,5).
        var cam = app.World.Spawn();
        app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })));
        app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "orthographic"), ("scaling", "fixedHeight"), ("height", 10f), ("near", 0.1f), ("far", 20f)));
        app.World.Insert(cam, CameraComponents.Camera.Init(("path", "icicle.2d"), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

        // Back sprite (red, order = 0) centered at (-1, 0), size 4x4 -> spans [-3..+1, -2..+2].
        var back = app.World.Spawn();
        app.World.Insert(back, CoreComponents.Transform.Init(("translation", new[] { -1f, 0f, 0f })));
        app.World.Insert(back, SpriteComponents.Sorting.Init(("layer", 0u), ("order", 0)));
        app.World.Insert(back, SpriteComponents.Sprite.Init(
            ("size", new[] { 4f, 4f }),
            ("color", new[] { 1f, 0f, 0f, 1f })));

        // Front sprite (blue, order = 1) centered at (+1, 0), size 4x4 -> spans [-1..+3, -2..+2].
        // Overlap region is x in [-1..+1] (screen pixel x = 40..60), center x = 50, y = 50.
        var front = app.World.Spawn();
        app.World.Insert(front, CoreComponents.Transform.Init(("translation", new[] { 1f, 0f, 0f })));
        app.World.Insert(front, SpriteComponents.Sorting.Init(("layer", 0u), ("order", 1)));
        app.World.Insert(front, SpriteComponents.Sprite.Init(
            ("size", new[] { 4f, 4f }),
            ("color", new[] { 0f, 0f, 1f, 1f })));

        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);

        var shot = (await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "shot/2d.png" }))!.AsObject();
        Assert.Null(shot["failedPipelines"]);
        var img = host.Images["shot/2d.png"];

        var leftOnly = ReadPixel(img, 30, 50); // x = -2 -> red back sprite
        var overlap = ReadPixel(img, 50, 50);  // x =  0 -> blue front sprite wins!
        var rightOnly = ReadPixel(img, 70, 50); // x = +2 -> blue front sprite
        Assert.True(leftOnly[0] > 200 && leftOnly[2] < 30, $"Expected red at left, got ({leftOnly[0]},{leftOnly[1]},{leftOnly[2]})");
        Assert.True(overlap[2] > 200 && overlap[0] < 30, $"Expected blue on top in overlap, got ({overlap[0]},{overlap[1]},{overlap[2]})");
        Assert.True(rightOnly[2] > 200 && rightOnly[0] < 30, $"Expected blue at right, got ({rightOnly[0]},{rightOnly[1]},{rightOnly[2]})");

        // Verify Pick decodes high-bit sprite ID (0x80000000 | (slot + 1)) back to exact Entities.
        var pickOverlap = (await CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 50, ["y"] = 50 }))!.AsObject();
        Assert.Equal(front.Raw, pickOverlap["entity"]!.GetValue<ulong>());
        var pickLeft = (await CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 30, ["y"] = 50 }))!.AsObject();
        Assert.Equal(back.Raw, pickLeft["entity"]!.GetValue<ulong>());
        var pickRect = (await CallRpcAsync(app, "render.pick_rect", new JsonObject { ["x"] = 0, ["y"] = 0, ["width"] = 100, ["height"] = 100 }))!.AsObject();
        var rectEntities = pickRect["entities"]!.AsArray().Select(n => n!["entity"]!.GetValue<ulong>()).ToArray();
        Assert.Equal([front.Raw, back.Raw], rectEntities);
    }

    [Fact]
    public async Task ASpriteWithoutASizeIsAsLargeAsTheImageThatItShows()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        await using var app = await StartRenderAppAsync(host, 100, 100);
        app.World.Spawn(CameraComponents.Camera.Init(
            ("path", "icicle.2d"), ("target", "image"), ("image", 1u), ("width", 400u), ("height", 200u), ("order", -1), ("clearColor", new[] { 0f, 1f, 0f, 1f })));
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })),
            CameraComponents.Projection.Init(("kind", "orthographic"), ("scaling", "fixedHeight"), ("height", 10f), ("near", 0.1f), ("far", 20f)),
            CameraComponents.Camera.Init(("path", "icicle.2d"), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
        var screen = app.World.Spawn(CoreComponents.Transform.Init(), SpriteComponents.Sprite.Init(("source", "image"), ("image", 1u)));

        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "shot/image-sprite.png" });

        // 400 x 200 pixels are 4 x 2 m, and a meter is 10 pixels of this picture.
        var img = host.Images["shot/image-sprite.png"];
        var green = Enumerable.Range(0, 100 * 100).Where(i => img.Pixels[i * 4 + 1] > 200).ToArray();
        Assert.Equal((30, 69, 40, 59), (green.Min(static i => i % 100), green.Max(static i => i % 100), green[0] / 100, green[^1] / 100));

        var bounds = (await CallRpcAsync(app, "render.bounds", new JsonObject { ["entities"] = new JsonArray { (JsonNode?)screen.Raw } }))!.AsObject();
        Assert.Equal("[-2,-1,0]", bounds["min"]!.ToJsonString());
        Assert.Equal("[2,1,0]", bounds["max"]!.ToJsonString());
    }

    [Fact]
    public async Task DeformerComputePassAppliesMorphAndSkinningAndUpdatesInstanceBounds()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var geometry = new GeometryPool(session);
        using var instances = new InstancePool(session);

        var quad = Primitives.CreateQuad(1f, 1f);
        var vCount = quad.Positions.Length / 3;
        var ibm = new float[16];
        ibm[0] = ibm[5] = ibm[10] = ibm[15] = 1f;
        var joints = new ushort[vCount * 4];
        var weights = new ushort[vCount * 4];
        for (var v = 0; v < vCount; v++) weights[v * 4] = 65535;
        var offsets = new uint[vCount + 1];
        for (var v = 0; v <= vCount; v++) offsets[v] = (uint)v;
        var morphTargets = new byte[vCount];
        var morphPos = new float[vCount * 3];
        var morphNorm = new float[vCount * 3];
        for (var v = 0; v < vCount; v++)
            morphPos[v * 3 + 1] = 2.0f; // +2Y morph delta on every vertex

        var baked = BakedMesh.FromMeshData(quad) with
        {
            Skin = new BakedSkin { Joints = ["j0"], InverseBindMatrices = ibm, SkeletonIndices = [0u] },
            Joints = joints,
            Weights = weights,
            MorphDeltas = new BakedMorphDeltas
            {
                Offsets = offsets,
                Targets = morphTargets,
                Positions = morphPos,
                Normals = morphNorm,
            },
        };
        var deformWords = Deformer.BuildDeformData(baked)!;
        var geomMesh = geometry.Add(baked with { Deform = deformWords });

        using var deformer = new Deformer(session, geometry, instances);
        var entity = new Entity(101ul);
        var regionBase = deformer.Place(entity, geomMesh);
        Assert.NotNull(regionBase);

        var slot = instances.Allocate(entity.Raw, 1);
        instances.Write(slot, new InstanceRecord
        {
            World = ViewMath.Identity3x4,
            Bounds = [0f, 0f, 0f, 0.5f],
            FirstCluster = 0u,
            ClusterCount = 1u,
            Material = 0u,
            Flags = InstancePool.FlagDeformed,
            DeformVertexBase = regionBase.Value,
            StaticVertexBase = (uint)geomMesh.StaticVertexBase,
        });

        // Joint 0 translates +5 on X; morph target 0 has weight 0.5 -> +1 on Y.
        float[] jointWorld = [1, 0, 0, 5, 0, 1, 0, 0, 0, 0, 1, 0];
        deformer.Pose(new DeformFrame(
            jointWorld,
            [0.5f],
            new Dictionary<Entity, DeformPose>
            {
                [entity] = new DeformPose(ViewMath.Identity3x4, Joints: 0u, Weights: 0u),
            }));

        await deformer.ReadyAsync();
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [.. deformer.Features] });
        graph.Render([]);

        var headerBytes = await session.ReadBufferAsync(geometry.Buffer, 0, 48);
        var posStreamBase = MemoryMarshal.Cast<byte, uint>(headerBytes.AsSpan())[0];
        var dstOffsetBytes = (ulong)(posStreamBase + regionBase.Value * 3u) * 4ul;
        var deformedBytes = await session.ReadBufferAsync(geometry.Buffer, dstOffsetBytes, (ulong)(vCount * 12));
        var deformed = MemoryMarshal.Cast<byte, float>(deformedBytes.AsSpan());
        for (var v = 0; v < vCount; v++)
        {
            Assert.InRange(deformed[v * 3 + 0], quad.Positions[v * 3 + 0] + 4.99f, quad.Positions[v * 3 + 0] + 5.01f);
            Assert.InRange(deformed[v * 3 + 1], quad.Positions[v * 3 + 1] + 0.99f, quad.Positions[v * 3 + 1] + 1.01f);
            Assert.InRange(deformed[v * 3 + 2], quad.Positions[v * 3 + 2] - 0.01f, quad.Positions[v * 3 + 2] + 0.01f);
        }

        // Verify bounds pass updated InstancePool.bounds (words 12..15 = sphere center xyz + radius).
        var instBuf = instances.Upload(session);
        var instBytes = await session.ReadBufferAsync(instBuf, (ulong)(slot * InstancePool.RecordBytes + 48), 16);
        var bounds = MemoryMarshal.Cast<byte, float>(instBytes.AsSpan());
        Assert.InRange(bounds[0], 4.99f, 5.01f);
        Assert.InRange(bounds[1], 0.99f, 1.01f);
        Assert.True(bounds[3] > 0.6f);
    }

    private sealed class ActionFrameFeature(string id, Action<IGraphBuilder> setup, IReadOnlyList<string>? after = null) : IFrameFeature
    {
        public string Id { get; } = id;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After { get; } = after;
        public void Setup(IGraphBuilder graph) => setup(graph);
    }

    [Fact]
    public async Task DeformerTracksPreviousPositionsAcrossFramesAndPreservesThemOnRedraw()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var geometry = new GeometryPool(session);
        using var instances = new InstancePool(session);

        var quad = Primitives.CreateQuad(1f, 1f);
        var vCount = quad.Positions.Length / 3;
        var ibm = new float[16];
        ibm[0] = ibm[5] = ibm[10] = ibm[15] = 1f;
        var joints = new ushort[vCount * 4];
        var weights = new ushort[vCount * 4];
        for (var v = 0; v < vCount; v++) weights[v * 4] = 65535;
        var offsets = new uint[vCount + 1];
        for (var v = 0; v <= vCount; v++) offsets[v] = (uint)v;
        var morphTargets = new byte[vCount];
        var morphPos = new float[vCount * 3];
        var morphNorm = new float[vCount * 3];
        for (var v = 0; v < vCount; v++) morphPos[v * 3 + 1] = 2.0f;

        var baked = BakedMesh.FromMeshData(quad) with
        {
            Skin = new BakedSkin { Joints = ["j0"], InverseBindMatrices = ibm, SkeletonIndices = [0u] },
            Joints = joints,
            Weights = weights,
            MorphDeltas = new BakedMorphDeltas
            {
                Offsets = offsets,
                Targets = morphTargets,
                Positions = morphPos,
                Normals = morphNorm,
            },
        };
        var geomMesh = geometry.Add(baked with { Deform = Deformer.BuildDeformData(baked)! });

        using var deformer = new Deformer(session, geometry, instances);
        var entity = new Entity(202ul);
        var regionBase = deformer.Place(entity, geomMesh);
        Assert.NotNull(regionBase);

        var slot = instances.Allocate(entity.Raw, 1);
        instances.Write(slot, new InstanceRecord
        {
            World = ViewMath.Identity3x4,
            Bounds = [0f, 0f, 0f, 0.5f],
            FirstCluster = 0u,
            ClusterCount = 1u,
            Material = 0u,
            Flags = InstancePool.FlagDeformed,
            DeformVertexBase = regionBase.Value,
            StaticVertexBase = (uint)geomMesh.StaticVertexBase,
        });

        using var prevReadback = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "test.prevDeform.rb",
            Size = (ulong)(vCount * 12),
            Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc,
        });
        var sawPrevPublished = false;
        var copyPrev = new ActionFrameFeature(
            "test.copyPrev",
            g =>
            {
                var prev = g.TryPublished<GraphBuffer>(PublishedResources.PrevDeformPositions);
                sawPrevPublished = prev.HasValue;
                if (!prev.HasValue) return;
                var dst = g.ImportBuffer("prev-rb", prevReadback);
                g.CopyPass(
                    "copy-prev",
                    new PassDeclaration
                    {
                        Reads = [GraphAccess.Read(prev.Value, GraphBufferUsage.CopySrc)],
                        Writes = [GraphAccess.Write(dst, GraphBufferUsage.CopyDst)],
                    },
                    (enc, r) => enc.CopyBufferToBuffer(r.Buffer(prev.Value), 0, r.Buffer(dst), 0, (ulong)(vCount * 12)));
                g.Output(dst);
            },
            after: ["icicle.deform"]);

        await deformer.ReadyAsync();
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [.. deformer.Features, copyPrev] });

        async Task<(float[] Curr, float[] Prev)> ReadBothAsync()
        {
            var headerBytes = await session.ReadBufferAsync(geometry.Buffer, 0, 48);
            var posStreamBase = MemoryMarshal.Cast<byte, uint>(headerBytes.AsSpan())[0];
            var currBytes = await session.ReadBufferAsync(geometry.Buffer, (ulong)(posStreamBase + regionBase.Value * 3u) * 4ul, (ulong)(vCount * 12));
            var prevBytes = await session.ReadBufferAsync(prevReadback, 0, (ulong)(vCount * 12));
            return (
                MemoryMarshal.Cast<byte, float>(currBytes.AsSpan()).ToArray(),
                MemoryMarshal.Cast<byte, float>(prevBytes.AsSpan()).ToArray());
        }

        // Frame 1 (advancing): joint X = +2.0, morph Y = +0.5 -> init_prev writes Frame 1 into both curr and prev.
        float[] jointFrame1 = [1, 0, 0, 2, 0, 1, 0, 0, 0, 0, 1, 0];
        deformer.Pose(new DeformFrame(
            jointFrame1,
            [0.25f],
            new Dictionary<Entity, DeformPose> { [entity] = new DeformPose(ViewMath.Identity3x4, Joints: 0u, Weights: 0u) }));
        graph.Render([], new RenderFrameOptions { Advances = true });
        Assert.True(sawPrevPublished, "Expected icicle.deform to publish icicle.prevDeformPositions.");
        var (curr1, prev1) = await ReadBothAsync();
        for (var v = 0; v < vCount; v++)
        {
            Assert.InRange(curr1[v * 3 + 0], quad.Positions[v * 3 + 0] + 1.99f, quad.Positions[v * 3 + 0] + 2.01f);
            Assert.InRange(curr1[v * 3 + 1], quad.Positions[v * 3 + 1] + 0.49f, quad.Positions[v * 3 + 1] + 0.51f);
            Assert.InRange(prev1[v * 3 + 0], quad.Positions[v * 3 + 0] + 1.99f, quad.Positions[v * 3 + 0] + 2.01f);
            Assert.InRange(prev1[v * 3 + 1], quad.Positions[v * 3 + 1] + 0.49f, quad.Positions[v * 3 + 1] + 0.51f);
        }

        // Frame 2 (advancing): joint X = +5.0, morph Y = +1.5 -> prev saves Frame 1, curr becomes Frame 2.
        float[] jointFrame2 = [1, 0, 0, 5, 0, 1, 0, 0, 0, 0, 1, 0];
        deformer.Pose(new DeformFrame(
            jointFrame2,
            [0.75f],
            new Dictionary<Entity, DeformPose> { [entity] = new DeformPose(ViewMath.Identity3x4, Joints: 0u, Weights: 0u) }));
        graph.Render([], new RenderFrameOptions { Advances = true });
        var (curr2, prev2) = await ReadBothAsync();
        for (var v = 0; v < vCount; v++)
        {
            Assert.InRange(curr2[v * 3 + 0], quad.Positions[v * 3 + 0] + 4.99f, quad.Positions[v * 3 + 0] + 5.01f);
            Assert.InRange(curr2[v * 3 + 1], quad.Positions[v * 3 + 1] + 1.49f, quad.Positions[v * 3 + 1] + 1.51f);
            Assert.InRange(prev2[v * 3 + 0], quad.Positions[v * 3 + 0] + 1.99f, quad.Positions[v * 3 + 0] + 2.01f);
            Assert.InRange(prev2[v * 3 + 1], quad.Positions[v * 3 + 1] + 0.49f, quad.Positions[v * 3 + 1] + 0.51f);
        }

        // Redraw (Advances = false): must NOT overwrite prev positions with Frame 2.
        graph.Render([], new RenderFrameOptions { Advances = false });
        var (currRedraw, prevRedraw) = await ReadBothAsync();
        for (var v = 0; v < vCount; v++)
        {
            Assert.InRange(currRedraw[v * 3 + 0], quad.Positions[v * 3 + 0] + 4.99f, quad.Positions[v * 3 + 0] + 5.01f);
            Assert.InRange(prevRedraw[v * 3 + 0], quad.Positions[v * 3 + 0] + 1.99f, quad.Positions[v * 3 + 0] + 2.01f);
            Assert.InRange(prevRedraw[v * 3 + 1], quad.Positions[v * 3 + 1] + 0.49f, quad.Positions[v * 3 + 1] + 0.51f);
        }

        // Free and re-place: range allocator reuses the freed previous-position region.
        deformer.Free(entity);
        instances.Free(entity.Raw);
        var entity2 = new Entity(203ul);
        var region2 = deformer.Place(entity2, geomMesh);
        Assert.NotNull(region2);
        var slot2 = instances.Allocate(entity2.Raw, 1);
        instances.Write(slot2, new InstanceRecord
        {
            World = ViewMath.Identity3x4,
            Bounds = [0f, 0f, 0f, 0.5f],
            FirstCluster = 0u,
            ClusterCount = 1u,
            Material = 0u,
            Flags = InstancePool.FlagDeformed,
            DeformVertexBase = region2.Value,
            StaticVertexBase = (uint)geomMesh.StaticVertexBase,
        });
        deformer.Pose(new DeformFrame(
            jointFrame2,
            [0.75f],
            new Dictionary<Entity, DeformPose> { [entity2] = new DeformPose(ViewMath.Identity3x4, Joints: 0u, Weights: 0u) }));
        graph.Render([], new RenderFrameOptions { Advances = true });
        var prev2ReusedBytes = await session.ReadBufferAsync(prevReadback, 0, (ulong)(vCount * 12));
        var prev2Reused = MemoryMarshal.Cast<byte, float>(prev2ReusedBytes.AsSpan());
        for (var v = 0; v < vCount; v++)
        {
            Assert.InRange(prev2Reused[v * 3 + 0], quad.Positions[v * 3 + 0] + 4.99f, quad.Positions[v * 3 + 0] + 5.01f);
            Assert.InRange(prev2Reused[v * 3 + 1], quad.Positions[v * 3 + 1] + 1.49f, quad.Positions[v * 3 + 1] + 1.51f);
        }
    }

    [Fact]
    public async Task ScreenOverlayAppliesSetScreenLayoutOnRedrawWindowRemovalAndDeviceLoss()
    {
        static int CountGreenTextPixels(ReadOnlySpan<byte> rgba, int width, int yStart, int yEnd, int xStart = 0, int xEnd = -1)
        {
            var maxX = xEnd < 0 ? width : xEnd;
            var count = 0;
            for (var y = yStart; y < yEnd; y++)
            {
                for (var x = xStart; x < maxX; x++)
                {
                    var i = (y * width + x) * 4;
                    if (rgba[i + 1] > 100 && rgba[i] < 40 && rgba[i + 2] < 40) count++;
                }
            }
            return count;
        }

        const int width = 192;
        const int height = 128;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            var rpc = new InspectionServer(app).CreateDirectTransport();
            var redraw = new CountingRedraw();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);

            await rpc.CallNodeAsync("render.set_window_size", new JsonObject { ["width"] = width, ["height"] = height });

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "orthographic"), ("scaling", "fixedHeight"), ("height", 10f), ("near", 0.1f), ("far", 20f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", "icicle.2d"), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            await rpc.CallNodeAsync("screen.print", new JsonObject
            {
                ["text"] = "HELLO",
                ["duration"] = null,
                ["color"] = new JsonArray { (JsonNode?)0.0, (JsonNode?)1.0, (JsonNode?)0.0 },
            });

            app.Step(1.0 / 60.0);
            await Renderer.StateOf(app).ScreenOverlay!.ReadyAsync();
            await rpc.CallNodeAsync("render.ready");
            app.Step(1.0 / 60.0);

            var mainTexBefore = Renderer.StateOf(app).Windows.GetOrThrow("main").LastTarget!;
            var beforeBytes = await Renderer.StateOf(app).Session.ReadTextureAsync(mainTexBefore);
            Assert.True(CountGreenTextPixels(beforeBytes, width, 0, 40) > 10, "Default screen inset should draw text near top.");
            Assert.Equal(0, CountGreenTextPixels(beforeBytes, width, 48, height));

            // Paused App: render.set_screen_layout requests a redraw and moves pixels on Redraw() without stepping.
            var stepBefore = app.World.GetObjectResource<StepNumber>(CoreResources.StepNumber)!.Value;
            var redrawsBefore = redraw.Requests;
            await rpc.CallNodeAsync("render.set_screen_layout", new JsonObject
            {
                ["window"] = "main",
                ["inset"] = new JsonObject { ["top"] = 48.0, ["left"] = 24.0 },
            });
            Assert.True(redraw.Requests > redrawsBefore, "render.set_screen_layout should request a redraw.");

            Assert.True(app.Redraw());
            Assert.Equal(stepBefore, app.World.GetObjectResource<StepNumber>(CoreResources.StepNumber)!.Value);

            var mainTexAfter = Renderer.StateOf(app).Windows.GetOrThrow("main").LastTarget!;
            var afterBytes = await Renderer.StateOf(app).Session.ReadTextureAsync(mainTexAfter);
            Assert.Equal(0, CountGreenTextPixels(afterBytes, width, 0, 40));
            Assert.Equal(0, CountGreenTextPixels(afterBytes, width, 0, height, 0, 24));
            Assert.True(CountGreenTextPixels(afterBytes, width, 48, height, 24, width) > 10, "Shifted text should render at y >= 48, x >= 24.");

            await rpc.CallNodeAsync("render.screenshot", new JsonObject { ["path"] = "shot/screen-layout-main.png", ["messages"] = true });
            var mainShot = host.Images["shot/screen-layout-main.png"];
            Assert.Equal(0, CountGreenTextPixels(mainShot.Pixels, width, 0, 40));
            Assert.True(CountGreenTextPixels(mainShot.Pixels, width, 48, height, 24, width) > 10);

            // render.remove_window clears that window's custom layout so a newly added window with the same id uses defaults.
            JsonObject AuxOverride() => new()
            {
                ["window"] = "aux",
                ["override"] = new JsonObject
                {
                    ["transform"] = new JsonObject
                    {
                        ["translation"] = new JsonArray { (JsonNode?)0.0, (JsonNode?)0.0, (JsonNode?)5.0 },
                        ["rotation"] = new JsonArray { (JsonNode?)0.0, (JsonNode?)0.0, (JsonNode?)0.0, (JsonNode?)1.0 },
                    },
                    ["projection"] = new JsonObject { ["kind"] = "orthographic", ["height"] = 10.0, ["near"] = 0.1, ["far"] = 20.0 },
                },
            };

            await rpc.CallNodeAsync("render.add_window", new JsonObject { ["window"] = "aux", ["width"] = width, ["height"] = height });
            await rpc.CallNodeAsync("render.set_view_override", AuxOverride());
            await rpc.CallNodeAsync("render.set_screen_layout", new JsonObject
            {
                ["window"] = "aux",
                ["inset"] = new JsonObject { ["top"] = 48.0 },
            });
            app.Redraw();
            await rpc.CallNodeAsync("render.screenshot", new JsonObject { ["window"] = "aux", ["path"] = "shot/aux-shifted.png", ["messages"] = true });
            var auxShifted = host.Images["shot/aux-shifted.png"];
            Assert.Equal(0, CountGreenTextPixels(auxShifted.Pixels, width, 0, 40));
            Assert.True(CountGreenTextPixels(auxShifted.Pixels, width, 48, height) > 10);

            await rpc.CallNodeAsync("render.remove_window", new JsonObject { ["window"] = "aux" });
            await rpc.CallNodeAsync("render.add_window", new JsonObject { ["window"] = "aux", ["width"] = width, ["height"] = height });
            await rpc.CallNodeAsync("render.set_view_override", AuxOverride());
            app.Redraw();
            await rpc.CallNodeAsync("render.screenshot", new JsonObject { ["window"] = "aux", ["path"] = "shot/aux-reset.png", ["messages"] = true });
            var auxReset = host.Images["shot/aux-reset.png"];
            Assert.True(CountGreenTextPixels(auxReset.Pixels, width, 0, 40) > 10, "Removed and re-added window should reset to default inset.");
            Assert.Equal(0, CountGreenTextPixels(auxReset.Pixels, width, 48, height));

            // GPU device-loss rebuild preserves screen layouts on surviving windows.
            var first = Renderer.Of(app);
            first.Session.Device.Destroy();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!first.Rebuilding && DateTime.UtcNow < deadline) await Task.Delay(5);
            var consumed = 0;
            while ((ReferenceEquals(Renderer.Of(app), first) || Renderer.Of(app).Rebuilding) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5);
                if (redraw.Requests == consumed) continue;
                consumed = redraw.Requests;
                app.Step(1.0 / 60.0);
            }
            Assert.Equal(2, Renderer.Of(app).Session.Generation);
            app.Step(1.0 / 60.0);
            await rpc.CallNodeAsync("render.screenshot", new JsonObject { ["path"] = "shot/after-device-loss.png", ["messages"] = true });
            var rebuiltShot = host.Images["shot/after-device-loss.png"];
            Assert.Equal(0, CountGreenTextPixels(rebuiltShot.Pixels, width, 0, 40));
            Assert.Equal(0, CountGreenTextPixels(rebuiltShot.Pixels, width, 0, height, 0, 24));
            Assert.True(CountGreenTextPixels(rebuiltShot.Pixels, width, 48, height, 24, width) > 10, "Screen layout should survive GPU device-loss rebuild.");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}

[Collection("RenderLlvmpipeGpu")]
public sealed class GpuCacheLifetimeTests
{
    private sealed class CountingBindGroup(IGpuBindGroup inner, CountingDevice device) : IGpuBindGroup, IGpuUnwrappable
    {
        private bool _disposed;
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }

        public void Dispose()
        {
            if (!_disposed) device.LiveBindGroups--;
            _disposed = true;
            inner.Dispose();
        }
    }

    private sealed class CountingPipelineLayout(IGpuPipelineLayout inner, CountingDevice device) : IGpuPipelineLayout, IGpuUnwrappable
    {
        private bool _disposed;
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }

        public void Dispose()
        {
            if (!_disposed) device.LivePipelineLayouts--;
            _disposed = true;
            inner.Dispose();
        }
    }

    internal sealed class CountingDevice(IGpuDevice inner, Task? holdPipelines = null) : IGpuDevice, IGpuUnwrappable
    {
        public Task? HoldPipelines { get; set; } = holdPipelines;
        public int LiveBindGroups;
        public int LivePipelineLayouts;
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }
        public IReadOnlySet<string> Features => inner.Features;
        public GpuLimits Limits => inner.Limits;
        public GpuAdapterInfo AdapterInfo => inner.AdapterInfo;
        public IGpuQueue Queue => inner.Queue;
        public Task<GpuDeviceLostInfo> Lost => inner.Lost;
        public event Action<GpuError>? UncapturedError
        {
            add => inner.UncapturedError += value;
            remove => inner.UncapturedError -= value;
        }

        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => inner.CreateBuffer(descriptor);
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => inner.CreateTexture(descriptor);
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => inner.CreateSampler(descriptor);
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => inner.CreateBindGroupLayout(descriptor);
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor)
        {
            LivePipelineLayouts++;
            return new CountingPipelineLayout(inner.CreatePipelineLayout(descriptor), this);
        }

        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor)
        {
            LiveBindGroups++;
            return new CountingBindGroup(inner.CreateBindGroup(descriptor), this);
        }

        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => inner.CreateShaderModule(descriptor);
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipeline(descriptor);
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) =>
            Held(inner.CreateComputePipelineAsync(descriptor));
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipeline(descriptor);
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) =>
            Held(inner.CreateRenderPipelineAsync(descriptor));
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => inner.CreateCommandEncoder(descriptor);
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => inner.CreateRenderBundleEncoder(descriptor);
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => inner.CreateQuerySet(descriptor);
        public void PushErrorScope(GpuErrorFilter filter) => inner.PushErrorScope(filter);
        public Task<GpuError?> PopErrorScopeAsync() => inner.PopErrorScopeAsync();
        public void Destroy() => inner.Destroy();
        public void Dispose() { }

        private async Task<T> Held<T>(Task<T> created)
        {
            if (HoldPipelines is { } hold) await hold.ConfigureAwait(false);
            return await created.ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task BindGroupsBuiltOnATextureOrTableBufferGoWithIt()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        var device = new CountingDevice(native.Device);
        using var session = GpuSession.CreateBorrowed(device);

        // HZB pyramid: its groups go with the pyramid texture, the mip-0 group also with the depth texture, the rest with the builder.
        var hzb = new Icicle.Render.Cull.HzbBuilder(session);
        await hzb.ReadyAsync();
        var dims = Icicle.Render.Cull.HzbBuilder.ComputeDimensions(64, 64);
        var depth = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "depth",
            Size = new GpuExtent3D(64, 64, 1),
            Format = GpuTextureFormat.Depth32Float,
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.RenderAttachment,
        });
        IGpuTexture Pyramid() => session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "hzb",
            Size = new GpuExtent3D(dims.Width, dims.Height, 1),
            MipLevelCount = dims.MipLevelCount,
            Format = GpuTextureFormat.R32Float,
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.StorageBinding,
        });
        void Encode(IGpuTexture dst)
        {
            using var encoder = session.Device.CreateCommandEncoder();
            using (var pass = encoder.BeginComputePass())
            {
                hzb.Encode(pass, depth, dst);
                pass.End();
            }
            using var cmd = encoder.Finish();
            session.Device.Queue.Submit([cmd]);
        }

        var first = Pyramid();
        Encode(first);
        Assert.Equal((int)dims.MipLevelCount, device.LiveBindGroups);
        first.Destroy();
        Assert.Equal(0, device.LiveBindGroups);
        Encode(Pyramid());
        depth.Destroy();
        Assert.Equal((int)dims.MipLevelCount - 1, device.LiveBindGroups);
        hzb.Dispose();
        Assert.Equal(0, device.LiveBindGroups);
        Assert.Equal(0, device.LivePipelineLayouts);

        // Texture pages: groups are rebuilt, not stacked, on page growth and go with their table buffer.
        var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 4, 1), bindGroup: 1);
        IGpuBuffer Table() => session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.textures",
            Size = 64,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
        });
        var table = Table();
        for (var images = 1; images <= 16; images *= 2)
        {
            pages.PlaceImages(Enumerable.Repeat((4u, 4u), images).ToArray());
            pages.GetBindGroup(table);
            pages.GetBindGroup(table, sampleRenderTargets: false);
        }
        Assert.Equal(2, device.LiveBindGroups);
        table.Destroy();
        Assert.Equal(0, device.LiveBindGroups);
        pages.GetBindGroup(Table());
        pages.Dispose();
        Assert.Equal(0, device.LiveBindGroups);
    }
}
