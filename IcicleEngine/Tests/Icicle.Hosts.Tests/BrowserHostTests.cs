using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Browser;
using Icicle.Render;
using Icicle.Render.Extract;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Text;

namespace Icicle.Hosts.Tests;

public sealed class BrowserHostTests
{
    [Fact]
    public async Task BrowserDeviceLossKeepsSteppingAMovingMeshWhileWaitingForTheReplacement()
    {
        var bridge = new FakeBrowserBridge();
        using var host = new BrowserHost(bridge);
        await using var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default],
            Host: new BrowserRenderHostAdapter(host), ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        var mesh = app.Assets.Create("icicle.mesh:test/cube.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(1f, 1f, 1f)));
        var material = app.Assets.Create("icicle.material:test/red.mat",
            MaterialData.Create(BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?>()));
        var cube = app.World.Spawn(CoreComponents.Transform.Init(),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));
        app.Step(1.0 / 60.0);
        var renderer = Renderer.Of(app);
        var replacement = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.NextAdapter = replacement.Task;
        bridge.DeviceLostTcs.SetResult("""{"reason":"unknown","message":"device lost"}""");
        await renderer.Session.Device.Lost.WaitAsync(TimeSpan.FromSeconds(5));
        bridge.DeviceLostTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Step(1.0 / 60.0);
        Assert.True(renderer.Rebuilding);
        app.World.Insert(cube, CoreComponents.Transform.Init(("translation", new[] { 1f, 0f, 0f })));
        app.Step(1.0 / 60.0);

        bridge.NextAdapter = null;
        replacement.SetResult(await bridge.GpuRequestAdapterAsync(false, ""));
        for (var i = 0; i < 100 && Renderer.Of(app).Rebuilding; i++)
        {
            await Task.Delay(5);
            app.Step(1.0 / 60.0);
        }
        var live = Renderer.LiveOf(app);
        Assert.Equal(2, live.Session.Generation);
        var target = app.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!;
        Assert.Same(live.Session, target.Session);
        Assert.NotNull(target.Instances.SlotsOf(cube.Raw));
    }

    [Fact]
    public void BrowserRenderHostAdapterCachesPresentationTargetsWithoutPerReadAllocation()
    {
        var bridge = new FakeBrowserBridge();
        using var host = new BrowserHost(bridge);
        IRenderHost adapter = new BrowserRenderHostAdapter(host);

        var first = adapter.PresentationTargets;
        var second = adapter.PresentationTargets;
        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Empty(first);

        host.AttachWindow("main", "#canvas");
        Assert.Same(first, adapter.PresentationTargets);
        Assert.True(adapter.PresentationTargets!.ContainsKey("main"));

        host.DetachWindow("main");
        Assert.Same(first, adapter.PresentationTargets);
        Assert.False(adapter.PresentationTargets!.ContainsKey("main"));
    }

    [Fact]
    public void BrowserHostCapsCoreBudgetAndDegradesToSingleThreadWhenNotCrossOriginIsolated()
    {
        var bridge = new FakeBrowserBridge
        {
            Environment = new BrowserEnvironmentInfo(
                CrossOriginIsolated: false,
                HardwareConcurrency: 32,
                HasWorker: true,
                HasGpu: true,
                TimeOrigin: 1234.5,
                DevicePixelRatio: 2.0),
            NowMs = 42.25,
        };

        using var host = new BrowserHost(bridge);

        Assert.Equal("browser", host.Name);
        Assert.False(host.SharedMemory);
        Assert.False(host.CanBlock);
        Assert.True(host.Threads);
        Assert.Equal(10, host.CoreBudget);
        Assert.Equal(42.25, host.Now());
        Assert.Equal(1234.5, host.TimeOrigin);
        Assert.NotNull(host.Gpu);

        var app = App.Create(new AppOptions([], Host: host, ExecutorMode: ExecutorMode.Auto));
        Assert.Equal("single", app.ExecutorKind);

        var ex = Assert.Throws<AppBuildError>(() =>
            App.Create(new AppOptions([], Host: host, ExecutorMode: ExecutorMode.Parallel)));
        Assert.Contains(ex.Issues, i => i.Code == "executor/unsupported-host");
    }

    [Fact]
    public void BrowserHostEnablesSharedMemoryWhenCrossOriginIsolatedAndClampsMinBudget()
    {
        var bridge = new FakeBrowserBridge
        {
            Environment = new BrowserEnvironmentInfo(
                CrossOriginIsolated: true,
                HardwareConcurrency: 0,
                HasWorker: true,
                HasGpu: false,
                TimeOrigin: 0,
                DevicePixelRatio: 1),
        };

        using var host = new BrowserHost(bridge);

        Assert.True(host.SharedMemory);
        Assert.True(host.CanBlock);
        Assert.Equal(1, host.CoreBudget);
        Assert.Null(host.Gpu);
    }

    [Fact]
    public void BrowserHostFallsBackToSingleExecutorWhenRuntimeCannotSpawnOrBlockThreads()
    {
        var bridge = new FakeBrowserBridge
        {
            Environment = new BrowserEnvironmentInfo(
                CrossOriginIsolated: true,
                HardwareConcurrency: 8,
                HasWorker: true,
                HasGpu: false,
                TimeOrigin: 0,
                DevicePixelRatio: 1),
        };

        using var noThreads = new BrowserHost(bridge, managedThreads: false, canBlockOnThread: false);
        Assert.True(noThreads.SharedMemory);
        Assert.False(noThreads.Threads);
        Assert.False(noThreads.CanBlock);

        var app = App.Create(new AppOptions([], Host: noThreads, ExecutorMode: ExecutorMode.Auto));
        Assert.Equal("single", app.ExecutorKind);
    }

    [Fact]
    public async Task BrowserHostWritesPngViaBridgeAndAttachesWindows()
    {
        var bridge = new FakeBrowserBridge
        {
            CanvasMetrics = new BrowserCanvasMetrics(7, 1200, 800, 600, 2f, 2),
        };
        var written = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var files = new HttpHostFiles(
            bridge,
            "https://example.test/proj",
            write: (path, data, _) =>
            {
                written[path] = data.ToArray();
                return Task.CompletedTask;
            });

        using var host = new BrowserHost(bridge, files);
        var target = host.AttachWindow("main", "#icicle-canvas");
        Assert.Equal(1200u, target.Width);
        Assert.Equal(800u, target.Height);
        Assert.Equal(2f, target.ScaleFactor);
        Assert.Equal(2.5f, BrowserPresentationTarget.ComputeScaleFactor(1000, 400));
        Assert.True(host.DetachWindow("main"));
        Assert.Empty(host.PresentationTargets);

        await host.WriteImageAsync("shots/out.png", 1, 1, new byte[] { 255, 0, 0, 255 });
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, written["shots/out.png"]);
    }

    [Fact]
    public void JsBridgeModuleIsCopiedToOutputWithoutDuplicateEmbedding()
    {
        var asm = typeof(BrowserHost).Assembly;
        Assert.Null(asm.GetManifestResourceStream("Icicle.Host.Browser.icicle-browser.js"));
        var jsPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "icicle-browser.js");
        Assert.True(File.Exists(jsPath), $"Expected canonical icicle-browser.js at {jsPath}");
        var text = File.ReadAllText(jsPath, Encoding.UTF8);
        Assert.Contains("gpuRequestAdapter", text, StringComparison.Ordinal);
        Assert.Contains("gpuReplayCommands", text, StringComparison.Ordinal);
        Assert.Contains("textProbeFace", text, StringComparison.Ordinal);
        Assert.Contains("icicle.save:", text, StringComparison.Ordinal);
        Assert.Contains("panningModel = \"HRTF\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void JoltLoad_LeavesTheAbiVersionCheckToTheManagedPhysicsWorld()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "wwwroot", "icicle-browser.js"), Encoding.UTF8);
        var start = text.IndexOf("export function joltLoad(", StringComparison.Ordinal);
        Assert.True(start >= 0, "icicle-browser.js must export joltLoad.");
        var end = text.IndexOf("\nexport function ", start + 1, StringComparison.Ordinal);
        var joltLoad = text[start..end];
        // A second copy of the ABI version here drifts from JoltAbi.AbiVersion and rejects the shipped icicle-jolt.wasm.
        Assert.DoesNotContain("ij_version", joltLoad, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BrowserStorageCommitsThroughOneBridgeCallAndKeepsPrimaryOnQuotaFailure()
    {
        var bridge = new FakeBrowserBridge();
        IHostStorage storage = new BrowserStorage(bridge);
        await storage.SetAsync("slot", "old");
        Assert.True(await storage.TryReplaceAsync("slot", "old", "new", "previous"));
        Assert.False(await storage.TryReplaceAsync("slot", "old", "stale", "previous"));
        Assert.Equal("old", await storage.GetAsync("previous"));
        bridge.ThrowOnStorage = true;
        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await storage.TryReplaceAsync("slot", "new", "lost", "previous"));
        Assert.Contains("QuotaExceededError", error.Message, StringComparison.Ordinal);
        bridge.ThrowOnStorage = false;
        Assert.Equal("new", await storage.GetAsync("slot"));
    }

    [Fact]
    public async Task BrowserStoragePersistsAndSurfacesLocalStorageFailuresWithoutMemoryFallback()
    {
        var bridge = new FakeBrowserBridge();
        var storage = new BrowserStorage(bridge);

        Assert.Equal("localStorage", storage.Backend);
        await storage.SetAsync("k:2", "two");
        await storage.SetAsync("k:1", "one");
        Assert.Equal("one", await storage.GetAsync("k:1"));
        Assert.Equal(["k:1", "k:2"], await storage.KeysAsync("k:"));
        await storage.RemoveAsync("k:1");
        Assert.Null(await storage.GetAsync("k:1"));

        await storage.SetAsync("slot1", "A");
        bridge.ThrowOnStorage = true;
        var write = await Assert.ThrowsAsync<IOException>(async () => await storage.SetAsync("slot1", "B"));
        Assert.Contains("slot1", write.Message, StringComparison.Ordinal);
        Assert.Contains("QuotaExceededError", write.InnerException?.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<IOException>(async () => await storage.GetAsync("slot1"));
        await Assert.ThrowsAsync<IOException>(async () => await storage.RemoveAsync("slot1"));
        await Assert.ThrowsAsync<IOException>(async () => await storage.KeysAsync("slot"));

        bridge.ThrowOnStorage = false;
        Assert.Equal("A", await storage.GetAsync("slot1"));
        Assert.Equal(["slot1"], await storage.KeysAsync("slot"));
    }

    [Fact]
    public async Task BrowserWebGpuSerializesDescriptorsTracksBuffersAndIntegratesWithGpuSession()
    {
        var bridge = new FakeBrowserBridge();
        using var gpu = new BrowserWebGpu(bridge);
        Assert.True(gpu.IsAvailable);
        Assert.Equal(GpuTextureFormat.Bgra8Unorm, gpu.GetPreferredCanvasFormat());

        using var session = await GpuSession.CreateAsync(gpu, new GpuSessionOptions
        {
            AdapterOptions = new GpuRequestAdapterOptions
            {
                ForceFallbackAdapter = true,
                PowerPreference = GpuPowerPreference.HighPerformance,
            },
        });
        Assert.Equal(("high-performance", true), bridge.LastAdapterRequest);
        Assert.Equal(CapabilityTier.T1, session.Tier);
        Assert.Equal("test-vendor", session.Device.AdapterInfo.Vendor);
        Assert.Equal(16384u, session.Limits.MaxTextureDimension2D);

        var receivedErrors = new List<GpuError>();
        session.Device.UncapturedError += receivedErrors.Add;

        // MappedAtCreation writes flush on Unmap.
        using var mapped = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "vertex",
            Size = 4,
            Usage = GpuBufferUsage.Vertex | GpuBufferUsage.CopySrc,
            MappedAtCreation = true,
        });
        Assert.Equal(GpuBufferMapState.Mapped, mapped.MapState);
        var span = mapped.GetMappedRange(0, 4);
        span[0] = 10;
        span[1] = 20;
        span[2] = 30;
        span[3] = 40;
        mapped.Unmap();
        Assert.Equal(GpuBufferMapState.Unmapped, mapped.MapState);
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, bridge.LastWrittenMappedRange);

        // Readback through GpuSession unwraps TrackedBuffer seamlessly.
        bridge.MappedReadData = [1, 2, 3, 4];
        var readback = await session.ReadBufferAsync(mapped, 0, 4);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, readback);

        // Texture, View, Sampler, BindGroupLayout, PipelineLayout, BindGroup, Shader, Pipelines, QuerySet, Bundle.
        using var tex = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "albedo",
            Size = new GpuExtent3D(64, 32, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding,
            ViewFormats = [GpuTextureFormat.Rgba8UnormSrgb],
        });
        using (var doc = JsonDocument.Parse(bridge.LastTextureJson))
        {
            Assert.Equal("albedo", doc.RootElement.GetProperty("label").GetString());
            Assert.Equal(64, doc.RootElement.GetProperty("width").GetInt32());
            Assert.Equal("rgba8unorm", doc.RootElement.GetProperty("format").GetString());
            Assert.Equal("rgba8unorm-srgb", doc.RootElement.GetProperty("viewFormats")[0].GetString());
        }

        using var view = tex.CreateView(new GpuTextureViewDescriptor { Label = "v0", Aspect = GpuTextureAspect.All });
        using var sampler = session.Device.CreateSampler(new GpuSamplerDescriptor
        {
            Label = "linear",
            MagFilter = GpuFilterMode.Linear,
            MinFilter = GpuFilterMode.Linear,
            Compare = GpuCompareFunction.LessEqual,
        });
        using var bgl = session.Device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "bgl",
            Entries =
            [
                new GpuBindGroupLayoutEntry { Binding = 0, Visibility = GpuShaderStage.Vertex, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform, HasDynamicOffset = true, MinBindingSize = 16 } },
                new GpuBindGroupLayoutEntry { Binding = 1, Visibility = GpuShaderStage.Fragment, Sampler = new GpuSamplerBindingLayout() },
                new GpuBindGroupLayoutEntry { Binding = 2, Visibility = GpuShaderStage.Fragment, Texture = new GpuTextureBindingLayout() },
            ],
        });
        using var pl = session.Device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { Label = "pl", BindGroupLayouts = [bgl] });
        using var bg = session.Device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "bg",
            Layout = bgl,
            Entries =
            [
                GpuBindGroupEntry.FromBuffer(0, mapped, 0, 4),
                GpuBindGroupEntry.FromSampler(1, sampler),
                GpuBindGroupEntry.FromTextureView(2, view),
            ],
        });
        using var shader = session.Device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "s", Code = "@vertex fn vs() -> @builtin(position) vec4f { return vec4f(0); }" });
        var compInfo = await shader.GetCompilationInfoAsync();
        Assert.Single(compInfo.Messages);
        Assert.Equal(GpuCompilationMessageType.Warning, compInfo.Messages[0].Type);

        using var rPipe = await session.Device.CreateRenderPipelineAsync(new GpuRenderPipelineDescriptor
        {
            Label = "rp",
            Layout = pl,
            Vertex = new GpuVertexState
            {
                Module = shader,
                EntryPoint = "vs",
                Buffers =
                [
                    new GpuVertexBufferLayout
                    {
                        ArrayStride = 12,
                        Attributes = [new GpuVertexAttribute { Format = GpuVertexFormat.Float32x3, Offset = 0, ShaderLocation = 0 }],
                    },
                ],
            },
            Primitive = new GpuPrimitiveState { Topology = GpuPrimitiveTopology.TriangleList, CullMode = GpuCullMode.Back },
            Fragment = new GpuFragmentState
            {
                Module = shader,
                EntryPoint = "fs",
                Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Bgra8Unorm, Blend = new GpuBlendState() }],
            },
        });
        using (var doc = JsonDocument.Parse(bridge.LastRenderPipelineJson))
        {
            Assert.Equal("rp", doc.RootElement.GetProperty("label").GetString());
            Assert.Equal("float32x3", doc.RootElement.GetProperty("vertex").GetProperty("buffers")[0].GetProperty("attributes")[0].GetProperty("format").GetString());
            Assert.Equal("back", doc.RootElement.GetProperty("primitive").GetProperty("cullMode").GetString());
            Assert.Equal("bgra8unorm", doc.RootElement.GetProperty("fragment").GetProperty("targets")[0].GetProperty("format").GetString());
        }

        using var cPipe = await session.Device.CreateComputePipelineAsync(new GpuComputePipelineDescriptor
        {
            Label = "cp",
            Compute = new GpuProgrammableStage { Module = shader, EntryPoint = "cs" },
        });
        using var qs = session.Device.CreateQuerySet(new GpuQuerySetDescriptor { Label = "ts", Type = GpuQueryType.Timestamp, Count = 2 });

        using var rbe = session.Device.CreateRenderBundleEncoder(new GpuRenderBundleEncoderDescriptor { ColorFormats = [GpuTextureFormat.Bgra8Unorm] });
        rbe.SetPipeline(rPipe);
        rbe.Draw(3);
        using var bundle = rbe.Finish();

        using var enc = session.Device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "frame" });
        using (var rp = enc.BeginRenderPass(new GpuRenderPassDescriptor
        {
            Label = "main-pass",
            ColorAttachments = [new GpuRenderPassColorAttachment { View = view, LoadOp = GpuLoadOp.Clear, StoreOp = GpuStoreOp.Store, ClearValue = new GpuColor(0.1, 0.2, 0.3, 1.0) }],
            TimestampWrites = new GpuPassTimestampWrites(qs, 0, 1),
        }))
        {
            rp.SetPipeline(rPipe);
            rp.SetBindGroup(0, bg, [256u]);
            rp.SetVertexBuffer(0, mapped);
            rp.SetIndexBuffer(mapped, GpuIndexFormat.Uint16);
            rp.SetViewport(0, 0, 64, 32, 0, 1);
            rp.SetScissorRect(0, 0, 64, 32);
            rp.SetBlendConstant(new GpuColor(1, 1, 1, 1));
            rp.SetStencilReference(1);
            rp.Draw(3);
            rp.DrawIndexed(3);
            rp.ExecuteBundles([bundle]);
            rp.End();
        }
        using (var cp = enc.BeginComputePass(new GpuComputePassDescriptor { Label = "compute" }))
        {
            cp.SetPipeline(cPipe);
            cp.SetBindGroup(0, bg);
            cp.DispatchWorkgroups(4, 2, 1);
            cp.End();
        }
        enc.ResolveQuerySet(qs, 0, 2, mapped, 0);
        using var cmd = enc.Finish();

        // ReadBufferAsync copy, render bundle, and full multi-pass frame encoder each flush in a single binary replay call.
        Assert.Equal(3, bridge.ReplayedCommandBatches.Count);
        var frameOps = BrowserCommandStream.Decode(bridge.ReplayedCommandBatches[^1]);
        Assert.Contains(frameOps, c => c.Opcode == BrowserGpuOpcode.BeginRenderPass);
        Assert.Contains(frameOps, c => c.Opcode == BrowserGpuOpcode.Draw && c.U0 == 3);
        Assert.Contains(frameOps, c => c.Opcode == BrowserGpuOpcode.DrawIndexed && c.U0 == 3);
        Assert.Contains(frameOps, c => c.Opcode == BrowserGpuOpcode.BeginComputePass);
        Assert.Contains(frameOps, c => c.Opcode == BrowserGpuOpcode.DispatchWorkgroups && c.U0 == 4 && c.U1 == 2);
        Assert.Contains(frameOps, c => c.Opcode == BrowserGpuOpcode.ResolveQuerySet);

        bridge.PendingGpuErrors.Add("""{"type":"out-of-memory","message":"oom"}""");
        session.Device.Queue.Submit([cmd]);
        Assert.Single(receivedErrors);
        Assert.Equal(GpuErrorType.OutOfMemory, receivedErrors[0].Type);

        session.Device.PushErrorScope(GpuErrorFilter.Validation);
        var scoped = await session.Device.PopErrorScopeAsync();
        Assert.NotNull(scoped);
        Assert.Equal(GpuErrorType.Validation, scoped!.Type);

        // Pipeline & abort error translation.
        bridge.ThrowPipelineError = true;
        var pex = await Assert.ThrowsAsync<GpuPipelineException>(() => session.Device.CreateComputePipelineAsync(new GpuComputePipelineDescriptor
        {
            Compute = new GpuProgrammableStage { Module = shader, EntryPoint = "bad" },
        }));
        Assert.Equal("validation", pex.Reason);
        bridge.ThrowPipelineError = false;

        // Device lost resolves cleanly.
        bridge.DeviceLostTcs.TrySetResult("""{"reason":"destroyed","message":"disposed"}""");
        var lost = await session.Device.Lost;
        Assert.Equal(GpuDeviceLostReason.Destroyed, lost.Reason);

        // Canvas presentation target configure & current texture.
        using var target = gpu.AttachCanvas("main", "#c");
        target.Configure(session.Device);
        using var curTex = target.GetCurrentTexture();
        Assert.Equal(800u, curTex.Width);
        Assert.Equal(600u, curTex.Height);
        target.Unconfigure();
    }

    [Fact]
    public async Task BrowserInputScalesCoordinatesConvertsWheelAndParsesAllEventVariants()
    {
        // Wheel conversion: 0=px/100, 1=lines/3, 2=pages/1, negated.
        Assert.Equal(-1.5, BrowserInput.WheelNotches(150, 0), 6);
        Assert.Equal(2.0, BrowserInput.WheelNotches(-6, 1), 6);
        Assert.Equal(-1.0, BrowserInput.WheelNotches(1, 2), 6);
        Assert.Equal(0.0, BrowserInput.WheelNotches(0, 0), 6);

        // Coordinate scaling & chorded button bits.
        var (sx, sy) = BrowserInput.ScalePoint(150, 75, 50, 25, 200, 100, 800, 400);
        Assert.Equal(400.0, sx, 6);
        Assert.Equal(200.0, sy, 6);
        Assert.Equal(1, BrowserInput.ButtonBit(0));
        Assert.Equal(4, BrowserInput.ButtonBit(1));
        Assert.Equal(2, BrowserInput.ButtonBit(2));
        Assert.Equal(8, BrowserInput.ButtonBit(3));

        var bridge = new FakeBrowserBridge
        {
            InputEventsJson = """
            [
              {"kind":"pointer","window":"main","phase":"move","pointerId":2,"x":10,"y":20,"button":-1,"buttons":1,"modifiers":3,"dx":4.5,"dy":-2.5},
              {"kind":"wheel","window":"main","x":10,"y":20,"dx":0,"dy":1.25,"modifiers":2},
              {"kind":"key","window":"main","phase":"down","code":"KeyA","key":"a","repeat":true,"modifiers":1},
              {"kind":"text","window":"main","text":"你好"},
              {"kind":"ime","window":"main","phase":"update","text":"ni","cursor":2},
              {"kind":"drop","window":"main","x":5,"y":6,"paths":["hero.glb","sky.hdr"]},
              {"kind":"focus","window":"main","focused":false},
              {"kind":"gamepad","window":"main","gamepadId":0,"connected":true,"buttons":5,"axes":[0.5,-0.5,0,0,0.8,0.2]},
              {"kind":"touch","window":"main","phase":"start","touchId":9,"x":33,"y":44}
            ]
            """,
            RecentPaste = "from-ctrl-v",
            ClipboardText = "from-navigator",
        };

        using var input = new BrowserInput(bridge);
        input.AttachWindow("main", "#c");
        var events = input.Drain();
        Assert.Equal(9, events.Count);

        var pe = Assert.IsType<PointerInputEvent>(events[0]);
        Assert.Equal(4.5, pe.Dx);
        Assert.Equal(-2.5, pe.Dy);
        Assert.Equal(InputModifier.Shift | InputModifier.Control, pe.Modifiers);
        Assert.Equal(1.25, Assert.IsType<WheelInputEvent>(events[1]).Dy);
        Assert.True(Assert.IsType<KeyInputEvent>(events[2]).Repeat);
        Assert.Equal("你好", Assert.IsType<TextInputEvent>(events[3]).Text);
        var ime = Assert.IsType<ImeInputEvent>(events[4]);
        Assert.Equal(ImePhase.Update, ime.Phase);
        Assert.Equal(2, ime.Cursor);
        Assert.Equal(["hero.glb", "sky.hdr"], Assert.IsType<DropInputEvent>(events[5]).Paths);
        Assert.False(Assert.IsType<FocusInputEvent>(events[6]).Focused);
        var gp = Assert.IsType<GamepadInputEvent>(events[7]);
        Assert.Equal(GamepadButton.A | GamepadButton.X, gp.Buttons);
        Assert.Equal(0.8f, gp.Axes[(int)GamepadAxis.LeftTrigger], 4);
        Assert.Equal(9, Assert.IsType<TouchInputEvent>(events[8]).TouchId);

        // Ctrl+V paste takes priority over navigator.clipboard on first read.
        Assert.Equal("from-ctrl-v", await input.ReadClipboardAsync());
        Assert.Equal("from-navigator", await input.ReadClipboardAsync());
        await input.WriteClipboardAsync("copied");
        Assert.Equal("copied", bridge.ClipboardText);

        input.SetImeState("main", new HostImeState((10, 20, 100, 24)));
        Assert.True(bridge.LastImeActive);
        input.SetImeState("main", null);
        Assert.False(bridge.LastImeActive);
        input.SetCursor("main", "pointer");
        Assert.Equal("pointer", bridge.LastCursor);
        input.SetPointerLock("main", true);
        Assert.True(bridge.LastPointerLock);
    }

    [Fact]
    public void BrowserAudioForwardsCommandsAndReportsHeadlessOrClosed()
    {
        var bridge = new FakeBrowserBridge { AudioState = "headless", AudioSampleRate = 48000 };
        using var audio = new BrowserAudio(bridge);

        Assert.Equal("webaudio", audio.Backend);
        Assert.Equal(AudioBackendState.Headless, audio.State);
        Assert.Equal(48000, audio.SampleRate);

        audio.LoadClip(1, new byte[] { 1, 2, 3 }, AudioFormat.Wav);
        audio.PlayVoice(10, new AudioVoiceParams(1, 0.75f, 1.2f, true, 0.5f, true, (1, 2, 3), 2f, 50f, 1.5f));
        Assert.Equal(1, bridge.LastAudioPlay.ClipId);
        Assert.True(bridge.LastAudioPlay.Spatial);
        Assert.Equal(2f, bridge.LastAudioPlay.PosY, 4);
        Assert.Equal(0.75f, bridge.LastAudioPlay.Gain, 4);
        Assert.Equal(50f, bridge.LastAudioPlay.MaxDistance, 4);

        audio.UpdateVoice(10, new AudioVoiceUpdate(0.5f, 1f, false, true, (4, 5, 6)));
        Assert.True(float.IsNaN(bridge.LastAudioUpdateRefDistance));
        audio.SetListener(new AudioListenerPose((0, 1, 2), (0, 0, -1), (0, 1, 0), 0.9f));
        Assert.Equal(0.9f, bridge.LastAudioListenerGain, 4);
        audio.Resume();
        audio.StopVoice(10);
        audio.UnloadClip(1);
        audio.Dispose();

        Assert.Equal(AudioBackendState.Closed, audio.State);
        Assert.Equal(0, audio.SampleRate);
    }

    [Fact]
    public async Task HttpAssetSourceHandlesNoStore404HtmlFallbackTraversalAndWatch()
    {
        var bridge = new FakeBrowserBridge();
        bridge.HttpResponses["https://game.test/app/assets/hero%201.scene?icicle-file"] =
            new BrowserFetchResult(200, "OK", "text/plain", Encoding.UTF8.GetBytes("format = 'icicle.scene@1'"));
        bridge.HttpResponses["https://game.test/app/assets/missing.scene?icicle-file"] =
            new BrowserFetchResult(404, "Not Found", "text/plain", []);
        bridge.HttpResponses["https://game.test/app/assets/spa-fallback.scene?icicle-file"] =
            new BrowserFetchResult(200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes("<!doctype html>"));
        bridge.HttpResponses["https://game.test/app/assets/manual.html?icicle-file"] =
            new BrowserFetchResult(200, "OK", "text/html", Encoding.UTF8.GetBytes("<h1>Manual</h1>"));
        bridge.HttpResponses["https://game.test/app/assets/boom.bin?icicle-file"] =
            new BrowserFetchResult(500, "Server Error", "text/plain", []);

        var source = new HttpAssetSource(
            "icicle.project",
            "assets/",
            bridge,
            "https://game.test/app",
            ids: [("assets/a.scene", "id-a"), ("src/Game.cs", "id-g")]);

        var bytes = await source.ReadAsync("hero 1.scene");
        Assert.Contains("icicle.scene@1", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.True(bridge.LastFetchNoStore);

        await Assert.ThrowsAsync<NotFoundError>(() => source.ReadAsync("missing.scene"));
        await Assert.ThrowsAsync<NotFoundError>(() => source.ReadAsync("spa-fallback.scene"));
        await Assert.ThrowsAsync<IOException>(() => source.ReadAsync("boom.bin"));
        Assert.Throws<ArgumentOutOfRangeException>(() => HttpFileFetcher.ValidateInsideProject("../escape"));
        Assert.Throws<ArgumentOutOfRangeException>(() => HttpFileFetcher.ValidateInsideProject("/abs"));

        // Actual .html files with text/html content-type must succeed.
        var html = await source.ReadAsync("manual.html");
        Assert.Equal("<h1>Manual</h1>", Encoding.UTF8.GetString(html));

        Assert.Equal([("a.scene", "id-a")], source.GetIds([".scene"]).ToArray());

        IReadOnlyList<string>? seenChanges = null;
        using (source.Watch(paths => seenChanges = paths))
        {
            source.NotifyFilesChanged(["src/Game.cs", "assets/sub/a.scene", "assets/b.png"]);
        }
        Assert.Equal(["sub/a.scene", "b.png"], seenChanges);
    }

    [Fact]
    public async Task BrowserContentAssetsLoadsVersionedPacksAndAppliesHigherVersionOverrides()
    {
        static async Task<byte[]> BuildPackAsync(ContentPackWriteRequest req)
        {
            using var ms = new MemoryStream();
            await ContentPack.WriteAsync(ms, req);
            return ms.ToArray();
        }

        var basePack = await BuildPackAsync(new ContentPackWriteRequest
        {
            BuildTimestamp = 1_796_507_438_000L,
            Assets = new Dictionary<string, byte[]>
            {
                ["assets/tex.png"] = [1, 2, 3],
                ["assets/old.png"] = [7, 7],
            },
            Ids = new Dictionary<string, string>
            {
                ["assets/tex.png"] = "uid-tex",
                ["assets/old.png"] = "uid-old",
            },
            Chunks = new Dictionary<string, byte[]>
            {
                ["assets/tex.png"] = [4, 5],
            },
        });
        var patchPack = await BuildPackAsync(new ContentPackWriteRequest
        {
            BuildTimestamp = 1_796_507_439_000L,
            Assets = new Dictionary<string, byte[]>
            {
                ["assets/tex.png"] = [9, 8, 7],
            },
            Deleted = ["assets/old.png"],
        });

        var bridge = new FakeBrowserBridge();
        bridge.HttpResponses["https://cdn.test/game/content/packs.json"] =
            new BrowserFetchResult(200, "OK", "application/json",
                Encoding.UTF8.GetBytes(ContentPack.FormatPackIndex(["base-1796507438000.icpak", "patch-1796507439000.icpak"])));
        bridge.HttpResponses["https://cdn.test/game/content/base-1796507438000.icpak"] =
            new BrowserFetchResult(200, "OK", "application/octet-stream", basePack);
        bridge.HttpResponses["https://cdn.test/game/content/patch-1796507439000.icpak"] =
            new BrowserFetchResult(200, "OK", "application/octet-stream", patchPack);

        var baked = await BrowserContentAssets.LoadAsync(bridge, "https://cdn.test/game");
        Assert.Equal(1_796_507_439_000L, baked.HighestBuildTimestamp);
        var source = baked.CreateSource("icicle.project", "assets/");
        Assert.True(source.IsBaked);
        Assert.Equal(new byte[] { 9, 8, 7 }, await source.ReadAsync("tex.png"));
        Assert.Equal(new byte[] { 4, 5 }, await source.ReadChunkAsync("tex.png"));
        Assert.Equal(["tex.png"], await source.ListAsync());
        Assert.Equal([("tex.png", "uid-tex")], source.GetIds([]).ToArray());
        await Assert.ThrowsAsync<NotFoundError>(() => source.ReadAsync("old.png"));
        await Assert.ThrowsAsync<NotFoundError>(() => source.ReadAsync("missing.png"));
    }

    [Fact]
    public async Task BrowserContentAssetsFetchesOnlyHeadersAndWinningSlicesViaHttpRange()
    {
        static async Task<(byte[] Bytes, ContentPackHeader Header)> BuildPackAsync(ContentPackWriteRequest req)
        {
            using var ms = new MemoryStream();
            var (header, _) = await ContentPack.WriteAsync(ms, req);
            return (ms.ToArray(), header);
        }

        var (basePack, baseHeader) = await BuildPackAsync(new ContentPackWriteRequest
        {
            BuildTimestamp = 1_796_507_438_000L,
            Assets = new Dictionary<string, byte[]>
            {
                ["assets/tex.png"] = [1, 2, 3, 4],
                ["assets/keep.txt"] = "kept"u8.ToArray(),
                ["assets/empty.txt"] = [],
                ["assets/unused.bin"] = new byte[512],
                ["assets/old.png"] = [7, 7],
            },
            Ids = new Dictionary<string, string>
            {
                ["assets/tex.png"] = "uid-tex",
                ["assets/keep.txt"] = "uid-keep",
            },
            Chunks = new Dictionary<string, byte[]>
            {
                ["assets/tex.png#c0"] = [4, 5],
            },
        });
        var (patchPack, patchHeader) = await BuildPackAsync(new ContentPackWriteRequest
        {
            BuildTimestamp = 1_796_507_439_000L,
            Assets = new Dictionary<string, byte[]>
            {
                ["assets/tex.png"] = [9, 8, 7],
            },
            Deleted = ["assets/old.png"],
        });

        const string baseUrl = "https://cdn.test/game/content/base-1796507438000.icpak";
        const string patchUrl = "https://cdn.test/game/content/patch-1796507439000.icpak";
        var bridge = new FakeBrowserBridge { SupportRange = true };
        bridge.HttpResponses["https://cdn.test/game/content/packs.json"] =
            new BrowserFetchResult(200, "OK", "application/json",
                Encoding.UTF8.GetBytes(ContentPack.FormatPackIndex(["base-1796507438000.icpak", "patch-1796507439000.icpak"])));
        bridge.HttpResponses[baseUrl] = new BrowserFetchResult(200, "OK", "application/octet-stream", basePack);
        bridge.HttpResponses[patchUrl] = new BrowserFetchResult(200, "OK", "application/octet-stream", patchPack);

        // Mount fetches ONLY 40B fixed headers + front-loaded TOCs (zero payload bytes!).
        var baked = await BrowserContentAssets.LoadAsync(bridge, "https://cdn.test/game");
        var source = baked.CreateSource("icicle.project", "assets/");
        var hostFiles = baked.CreateHostFiles();
        Assert.Equal(["empty.txt", "keep.txt", "tex.png", "unused.bin"], await source.ListAsync());
        Assert.Equal(["empty.txt", "keep.txt", "tex.png", "unused.bin"], await hostFiles.ListAsync("assets"));
        Assert.Equal(4, bridge.RecordedRanges.Count);
        Assert.Equal((baseUrl, 0L, 39L), bridge.RecordedRanges[0]);
        Assert.Equal((baseUrl, 40L, baseHeader.PayloadOffset - 1), bridge.RecordedRanges[1]);
        Assert.Equal((patchUrl, 0L, 39L), bridge.RecordedRanges[2]);
        Assert.Equal((patchUrl, 40L, patchHeader.PayloadOffset - 1), bridge.RecordedRanges[3]);

        // Empty 0-byte asset triggers ZERO Range requests.
        bridge.RecordedRanges.Clear();
        Assert.Empty(await source.ReadAsync("empty.txt"));
        Assert.Empty(bridge.RecordedRanges);

        // Overridden asset fetches ONLY the winning patch pack's exact 3-byte slice.
        Assert.Equal(new byte[] { 9, 8, 7 }, await source.ReadAsync("tex.png"));
        Assert.Single(bridge.RecordedRanges);
        Assert.Equal(patchUrl, bridge.RecordedRanges[0].Url);
        Assert.Equal(3, bridge.RecordedRanges[0].End - bridge.RecordedRanges[0].Start + 1);

        // HostFiles reads through the same merged index lazily.
        bridge.RecordedRanges.Clear();
        Assert.Equal("kept", Encoding.UTF8.GetString(await hostFiles.ReadAsync("assets/keep.txt")));
        Assert.Single(bridge.RecordedRanges);
        Assert.Equal(baseUrl, bridge.RecordedRanges[0].Url);
        Assert.Equal(4, bridge.RecordedRanges[0].End - bridge.RecordedRanges[0].Start + 1);

        // Chunk read fetches only its exact 2-byte slice from base pack.
        bridge.RecordedRanges.Clear();
        Assert.Equal(new byte[] { 4, 5 }, await source.ReadChunkAsync("tex.png#c0"));
        Assert.Single(bridge.RecordedRanges);
        Assert.Equal(2, bridge.RecordedRanges[0].End - bridge.RecordedRanges[0].Start + 1);

        // Deleted asset rejects without issuing any HTTP request.
        bridge.RecordedRanges.Clear();
        await Assert.ThrowsAsync<NotFoundError>(() => hostFiles.ReadAsync("assets/old.png"));
        Assert.Empty(bridge.RecordedRanges);
    }

    [Fact]
    public async Task BrowserContentAssetsRejectsCorruptSlice200FallbackAndBackslashPaths()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => HttpFileFetcher.ValidateInsideProject(@"assets\evil.png"));

        using var ms = new MemoryStream();
        await ContentPack.WriteAsync(ms, new ContentPackWriteRequest
        {
            BuildTimestamp = 500L,
            Assets = new Dictionary<string, byte[]>
            {
                ["assets/a.txt"] = "alpha"u8.ToArray(),
                ["assets/b.txt"] = "bravo"u8.ToArray(),
            },
        });
        var validPack = ms.ToArray();
        const string packUrl = "https://cdn.test/game/content/base-500.icpak";
        var bridge = new FakeBrowserBridge { SupportRange = true };
        bridge.HttpResponses["https://cdn.test/game/content/packs.json"] =
            new BrowserFetchResult(200, "OK", "application/json",
                Encoding.UTF8.GetBytes(ContentPack.FormatPackIndex(["base-500.icpak"])));
        bridge.HttpResponses[packUrl] = new BrowserFetchResult(200, "OK", "application/octet-stream", validPack);

        var baked = await BrowserContentAssets.LoadAsync(bridge, "https://cdn.test/game");
        var source = baked.CreateSource("icicle.project", "assets/");

        // Simulate server downgrading slice fetch to HTTP 200 OK with tampered header bytes (same total length).
        var tampered = (byte[])validPack.Clone();
        tampered[41] ^= 0xFF;
        bridge.SupportRange = false;
        bridge.HttpResponses[packUrl] = new BrowserFetchResult(200, "OK", "application/octet-stream", tampered);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync("a.txt"));

        // Valid 200 OK fallback succeeds and caches full buffer so subsequent slice read makes zero requests.
        bridge.HttpResponses[packUrl] = new BrowserFetchResult(200, "OK", "application/octet-stream", validPack);
        Assert.Equal("alpha", Encoding.UTF8.GetString(await source.ReadAsync("a.txt")));
        bridge.HttpResponses.Remove(packUrl);
        Assert.Equal("bravo", Encoding.UTF8.GetString(await source.ReadAsync("b.txt")));
    }

    [Fact]
    public async Task BrowserTextBackendUnpacksProtocolTranslatesTrapsAndRebuilds()
    {
        var bridge = new FakeBrowserBridge();
        var backend = await BrowserTextBackend.LoadAsync(bridge, "./icicle-text.wasm");

        Assert.Equal("freetype 2.15.0; harfbuzz 15.1.0", backend.Version);
        Assert.Equal("deadbeef", backend.BackendSha256);
        Assert.True(backend.CanRebuild);

        var face = backend.LoadFace([1, 2, 3], 0, Hinting.Light);
        var inst = backend.GetInstance(face, 400f, 14f);
        var shaped = backend.Shape(inst, "AB", "kern", 0x4C61746Eu, "en");
        Assert.Equal(2, shaped.Length);
        Assert.Equal(new ShapedGlyph(inst, 11, 0, 600, 1, -2), shaped[0]);
        Assert.Equal(new ShapedGlyph(inst, 12, 1, 620, 0, 0), shaped[1]);

        // FreeType returns negative descender (-494); FontMetrics exposes positive below baseline (494).
        var metrics = backend.GetMetrics(inst);
        Assert.Equal(2048, metrics.Upem);
        Assert.Equal(494, metrics.Descender);

        var glyph = backend.Rasterize(inst, 11, 16u * 64u, 0);
        Assert.Equal(2, glyph.Width);
        Assert.Equal(2, glyph.Height);
        Assert.Equal(1, glyph.Left);
        Assert.Equal(12, glyph.Top);
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, glyph.Coverage);
        Assert.Throws<ArgumentOutOfRangeException>(() => backend.Rasterize(inst, 11, 16u * 64u, 4));

        Assert.Equal(ProbeVerdict.Ok, backend.ProbeFace([1], 0, Hinting.Light, 65));
        bridge.ProbeVerdictCode = 1;
        Assert.Equal(ProbeVerdict.Uncovered, backend.ProbeFace([1], 0, Hinting.Light, 0x1F600));
        bridge.ProbeVerdictCode = 2;
        Assert.Equal(ProbeVerdict.Broken, backend.ProbeFace([1], 0, Hinting.Light));

        bridge.ThrowTextTrap = true;
        Assert.Throws<TextBackendTrapException>(() => backend.Shape(inst, "X", "", 0, "en"));
        bridge.ThrowTextTrap = false;

        backend.Rebuild();
        Assert.Equal([false], bridge.TextRebuildCalls);
        backend.RebuildAndReplay();
        Assert.Equal([false, true], bridge.TextRebuildCalls);

        // RegisterAsDefault wires TextEngine.LoadAsync; restore immediately afterwards.
        try
        {
            BrowserTextBackend.RegisterAsDefault(bridge, "./icicle-text.wasm");
            var engine = await TextEngine.LoadAsync();
            Assert.Equal("freetype 2.15.0; harfbuzz 15.1.0", engine.Version);
        }
        finally
        {
            TextEngine.RegisterDefaultBackendFactory(null);
        }
    }

    [Fact]
    public async Task PublishedBrowserFailsOnceWithOnlyASafeCodeAndFrame()
    {
        var bridge = new FakeBrowserBridge();
        await using var host = new BrowserAppHost(bridge);
        var reports = new List<string>();
        int attempted = 0;
        var plugin = new PluginDefinition("game.fail", register: [
            SystemDefinition.Define("game.failOnce", _ =>
            {
                attempted++;
                throw new InvalidOperationException("private path /home/player/progress");
            }, on: CoreSchedules.Update),
        ]);
        await host.MountAsync(new BrowserAppMountOptions("main",
            (platform, mode, exec) => App.Create(new AppOptions([plugin], Host: platform, Mode: mode, ExecutorMode: exec)),
            Inspect: false, OnFailure: reports.Add));
        bridge.PumpOneFrame(10);
        Assert.Equal(1, attempted);
        Assert.Equal(0, bridge.PendingFrameCount);
        Assert.Matches("^ICICLE-STEP-[0-9]+$", Assert.Single(reports));
    }

    [Fact]
    public async Task PublishedWebGameLoadsItsStartSceneBeforeTheFirstFrameAndScopesPlayerStorage()
    {
        const string storageId = "0123456789abcdef0123456789abcdef";
        using var ms = new MemoryStream();
        await ContentPack.WriteAsync(ms, new ContentPackWriteRequest
        {
            BuildTimestamp = 1,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/Main.scene"] = "format = \"icicle.scene@1\"\nid = \"sc00000001\"\n\n[[entities]]\nid = \"hero\"\n"u8.ToArray(),
            },
            Ids = new Dictionary<string, string> { ["Assets/Main.scene"] = "sc00000001" },
        });
        var bridge = new FakeBrowserBridge();
        bridge.HttpResponses["https://cdn.test/game/content/packs.json"] =
            new BrowserFetchResult(200, "OK", "application/json", Encoding.UTF8.GetBytes(ContentPack.FormatPackIndex(["base-1.icpak"])));
        bridge.HttpResponses["https://cdn.test/game/content/base-1.icpak"] =
            new BrowserFetchResult(200, "OK", "application/octet-stream", ms.ToArray());
        bridge.HttpResponses["https://cdn.test/game/project.icicle"] = new BrowserFetchResult(200, "OK", "text/plain", Encoding.UTF8.GetBytes($"""
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            startScene = "icicle.scene:sc00000001"
            assets = "Assets"
            code = "Src"

            [settings]
            storageId = "{storageId}"
            """));
        World? world = null;
        var entitiesAtFirstFrame = -1;
        bridge.OnRequestFrame = () =>
        {
            if (entitiesAtFirstFrame < 0) entitiesAtFirstFrame = world?.AliveEntityCount ?? 0;
        };
        var game = new PluginDefinition("test.game", startSync: (ctx, _) => world = ctx.World);

        await using var host = await PublishedWebGame.StartAsync(bridge, "https://cdn.test/game", game, [], onFailure: _ => { });

        Assert.Equal(1, entitiesAtFirstFrame);
        var app = host.TryGetApp("main")!;
        Assert.Equal("running", Assert.Single(host.ListApps()).Status);
        // A Web Game reads no saved ECS settings; this page is not cross-origin isolated, so it runs Single.
        Assert.Equal(new LaunchPolicy(EcsPreference: false, ExecutorMode.Single, Workers: 1, Baked: true),
            app.World.GetObjectResource<LaunchPolicy>(LaunchPolicy.Resource));
        await app.World.GetObjectResource<IHostStorage>(CoreResources.Storage)!.SetAsync("slot", "1");
        Assert.Equal("1", bridge.Store[$"project/{storageId}/slot"]);
    }

    [Fact]
    public async Task PublishedWebGameWithAStartSceneButNoMainAppFailsAndDisposesTheHost()
    {
        var disposed = false;
        var game = new PluginDefinition("test.game", disposeSync: (_, _) => disposed = true);
        var mount = new BrowserAppMountOptions(
            "other",
            (host, mode, exec) => App.Create(new AppOptions([game], Host: host, Mode: mode, ExecutorMode: exec)),
            Paused: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => PublishedWebGame.StartAsync(new BrowserAppHost(new FakeBrowserBridge()), mount, "Assets/Main.scene"));

        Assert.Equal("The start Scene \"Assets/Main.scene\" has no App \"main\" to load into.", error.Message);
        Assert.True(disposed);
    }

    [Fact]
    public async Task PublishedGamesResolveTheSamePluginOrderOnDesktopMobileAndWeb()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"icicle-order-{Guid.NewGuid():N}");
        try
        {
            var bundle = await PublishedGameTests.WriteBundleAsync(Path.Combine(dir, "bundle"));
            var tool = new PluginDefinition("test.tool");
            IReadOnlyList<PluginRef> extras = [new PluginDefinition("test.extra"), tool];
            IPlugin Game() => new PluginDefinition("test.game", requires: [tool]);
            static string[] Order(App app) => app.GetRegistryReport().Plugins.Select(static p => p.Name).ToArray();

            using var published = await Icicle.Host.Native.PublishedGame.OpenAsync(new Icicle.Host.Native.PublishedGameOptions
            {
                BundleDir = bundle,
                Game = Game(),
                ExtraPlugins = extras,
                SettingsDir = dir,
                PlayerStorage = _ => new MemoryStorage(),
            });
            await using var desktop = await Icicle.Host.Native.OpenedLaunch.StartAsync(published.Launch);
            await using var mobile = new Icicle.Host.Native.MobileGame();
            await mobile.StartAsync(bundle, Path.Combine(dir, "player"), Game(), extras, audio: false, default);
            var bridge = new FakeBrowserBridge();
            foreach (var file in new[] { "project.icicle", "content/base-1.icpak" })
            {
                bridge.HttpResponses[$"https://cdn.test/game/{file}"] =
                    new BrowserFetchResult(200, "OK", "application/octet-stream", await File.ReadAllBytesAsync(Path.Combine(bundle, file)));
            }
            bridge.HttpResponses["https://cdn.test/game/content/packs.json"] =
                new BrowserFetchResult(200, "OK", "application/json", Encoding.UTF8.GetBytes(ContentPack.FormatPackIndex(["base-1.icpak"])));
            await using var web = await PublishedWebGame.StartAsync(bridge, "https://cdn.test/game", Game(), extras, onFailure: _ => { });

            var order = Order(desktop.App);
            Assert.Equal(["icicle.storage", "icicle.content", "test.tool", "test.game", "test.extra"], order[^5..]);
            Assert.Equal(order, Order(mobile.App!));
            Assert.Equal(order, Order(web.TryGetApp("main")!));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* Best-effort cleanup. */ }
        }
    }

    [Fact]
    public async Task BrowserAppHostRoutesHostMethodsRelayFramesPacingAndRebuild()
    {
        var bridge = new FakeBrowserBridge();
        var itemComp = ComponentDefinition.Define("game.Item", ComponentSchema.Create(("count", FieldSchema.I32)));
        var gamePlugin = new PluginDefinition("game.test", register: [itemComp]);
        var failBuild = false;

        App BuildApp(BrowserHost host, AppMode mode, ExecutorMode exec)
        {
            if (failBuild) throw new InvalidOperationException("simulated compile error");
            return App.Create(new AppOptions(
                [InspectionPlugin.Instance, gamePlugin],
                Host: host,
                Mode: mode,
                ExecutorMode: exec));
        }

        var manifest = new ProjectManifest(ProjectManifest.CurrentFormat, "icicle.script:src/Game.cs", "assets", "src", "0123456789abcdef0123456789abcdef");
        await using var appHost = new BrowserAppHost(
            bridge,
            projectProvider: () => Task.FromResult<ProjectInfo?>(new ProjectInfo(manifest, "src/Game.cs")),
            defaultAppFactory: (_, mode, exec, host) => BuildApp(host, mode, exec));

        var notifications = new List<string>();
        var send = appHost.Connect("main", new BrowserConnectOptions(Notify: notifications.Add));

        var mounted = await appHost.MountAsync(new BrowserAppMountOptions(
            "main",
            BuildApp,
            Mode: AppMode.Play,
            CanvasSelector: "#main-canvas",
            Paused: false,
            Inspect: true));
        Assert.Equal(1, mounted.Generation);
        Assert.Equal("running", mounted.Status);
        Assert.Contains(notifications, n => n.Contains("host.apps_changed", StringComparison.Ordinal));

        // Frame pacing backpressure: skip step while Ready() is false.
        var mainApp = appHost.TryGetApp("main")!;
        var pacing = new TogglePacing { IsReady = false };
        mainApp.World.InsertObjectResource<IFramePacing>(CoreResources.FramePacing, pacing);
        bridge.PumpOneFrame(100);
        Assert.Equal(0u, mainApp.World.GetResourceWords(CoreResources.Time)[2]);
        pacing.IsReady = true;
        bridge.PumpOneFrame(116);
        Assert.Equal(1u, mainApp.World.GetResourceWords(CoreResources.Time)[2]);

        // Seed an entity to verify RebuildAppAsync preserves scene state & extra windows.
        mainApp.World.Spawn(itemComp.Init(("count", 42)), CoreComponents.SceneId.Init("hero"));
        appHost.AddWindow("main", "aux", "#aux-canvas");

        // Failing rebuild preserves previous App and records lastError.
        failBuild = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => appHost.RebuildAppAsync("main"));
        Assert.Equal("simulated compile error", appHost.ListApps().Single().LastError);
        Assert.Equal(1, appHost.ListApps().Single().Generation);

        // Successful rebuild increments generation, restores entity & extra window.
        failBuild = false;
        var rebuilt = await appHost.RebuildAppAsync("main", keepWorld: true);
        Assert.Equal(2, rebuilt.Generation);
        var newApp = appHost.TryGetApp("main")!;
        Assert.True(appHost.TryGetHost("main")!.PresentationTargets.ContainsKey("aux"));
        var saved = SceneCodec.SaveScene(newApp.World);
        Assert.Contains(saved.Scene.Entities, e => e.Id == "hero");

        // Host RPC methods: host.apps, host.project, host.create_app, add/remove window, rebuild, rpc.discover.
        var appsReply = JsonNode.Parse((await send("""{"jsonrpc":"2.0","id":1,"method":"host.apps","params":{}}"""))!)!;
        Assert.Equal("main", appsReply["result"]![0]!["appId"]!.GetValue<string>());
        var projReply = JsonNode.Parse((await send("""{"jsonrpc":"2.0","id":2,"method":"host.project","params":{}}"""))!)!;
        Assert.Equal("src/Game.cs", projReply["result"]!["game"]!.GetValue<string>());
        var badCreate = JsonNode.Parse((await send("""{"jsonrpc":"2.0","id":3,"method":"host.create_app","params":{"appId":"x","mode":"play","scene":"a.scene","sceneFrom":"main"}}"""))!)!;
        Assert.NotNull(badCreate["error"]);

        var createdReply = JsonNode.Parse((await send("""{"jsonrpc":"2.0","id":4,"method":"host.create_app","params":{"appId":"editor-view","mode":"edit","sceneFrom":"main","paused":true}}"""))!)!;
        Assert.Equal("editor-view", createdReply["result"]!["appId"]!.GetValue<string>());
        var clonedSaved = SceneCodec.SaveScene(appHost.TryGetApp("editor-view")!.World);
        Assert.Contains(clonedSaved.Scene.Entities, e => e.Id == "hero");

        var addWin = JsonNode.Parse((await send("""{"jsonrpc":"2.0","id":5,"method":"host.add_window","params":{"appId":"editor-view","window":"side","selector":"#side"}}"""))!)!;
        Assert.Equal("side", addWin["result"]!["window"]!.GetValue<string>());
        await send("""{"jsonrpc":"2.0","id":6,"method":"host.remove_window","params":{"appId":"editor-view","window":"side"}}""");
        Assert.False(appHost.TryGetHost("editor-view")!.PresentationTargets.ContainsKey("side"));

        var discover = JsonNode.Parse((await send("""{"jsonrpc":"2.0","id":7,"method":"rpc.discover","params":{}}"""))!)!;
        var methodNames = discover["result"]!["methods"]!.AsArray().Select(m => m!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("host.apps", methodNames);
        Assert.Contains("host.add_window", methodNames);
        Assert.Contains("host.remove_window", methodNames);
        Assert.Contains("host.rebuild_app", methodNames);

        // Relay client: announce icicle:apps, dispatch icicle:rpc (including readOnly block), broadcast icicle:files-changed, rebuild edit apps on game-changed.
        var relay = appHost.ConnectRelay("ws://127.0.0.1:4173");
        bridge.TriggerRelayState("open");
        Assert.Contains(bridge.RelaySent, s => s.Contains("icicle:apps", StringComparison.Ordinal) && s.Contains("\"main\"", StringComparison.Ordinal));

        IReadOnlyList<string>? watched = null;
        using (appHost.OnFilesChanged(p => watched = p))
        {
            bridge.TriggerRelayMessage("""{"type":"custom","event":"icicle:files-changed","data":{"paths":["assets/a.scene"]}}""");
        }
        Assert.Equal(["assets/a.scene"], watched);

        var replyCountBefore = bridge.RelaySent.Count;
        bridge.TriggerRelayMessage("""{"type":"custom","event":"icicle:rpc","data":{"id":99,"appId":"main","readOnly":true,"message":"{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"host.apps\",\"params\":{}}"}}""");
        for (var i = 0; i < 50 && bridge.RelaySent.Count == replyCountBefore; i++)
            await Task.Delay(5);
        Assert.Contains(bridge.RelaySent.Skip(replyCountBefore), s => s.Contains("\"icicle:rpc\"", StringComparison.Ordinal) && s.Contains("\"id\":99", StringComparison.Ordinal));

        // icicle:game-changed rebuilds edit-mode apps only (leaves play-mode "main" at generation 2).
        bridge.TriggerRelayMessage("""{"type":"custom","event":"icicle:game-changed"}""");
        for (var i = 0; i < 50 && appHost.ListApps().First(a => a.AppId == "editor-view").Generation < 2; i++)
            await Task.Delay(5);
        Assert.Equal(2, appHost.ListApps().First(a => a.AppId == "editor-view").Generation);
        Assert.Equal(2, appHost.ListApps().First(a => a.AppId == "main").Generation);

        await send("""{"jsonrpc":"2.0","id":8,"method":"host.dispose_app","params":{"appId":"editor-view"}}""");
        await appHost.DisposeAppAsync("main");
        Assert.Empty(appHost.ListApps());
        _ = relay;
    }

    [Fact]
    public async Task BrowserBufferPreservesActiveWritesAndInvalidatesMappedMemoryOnUnmap()
    {
        var bridge = new FakeBrowserBridge();
        using var gpu = new BrowserWebGpu(bridge);
        using var session = await GpuSession.CreateAsync(gpu);
        using var buffer = session.CreateBuffer(new GpuBufferDescriptor { Size = 16, Usage = GpuBufferUsage.MapWrite });
        await Assert.ThrowsAsync<GpuException>(() => buffer.MapAsync(GpuMapMode.None));
        await Assert.ThrowsAsync<GpuException>(() => buffer.MapAsync(GpuMapMode.Write, 8, ulong.MaxValue));
        await buffer.MapAsync(GpuMapMode.Write, 8, 4);
        await Assert.ThrowsAsync<GpuException>(() => buffer.MapAsync(GpuMapMode.Write));
        Assert.Throws<GpuException>(() => buffer.GetMappedMemory(0));
        Assert.Throws<GpuException>(() => buffer.GetMappedMemory(8, 8));
        var memory = buffer.GetMappedMemory(8);
        memory.Span[1] = 42;
        buffer.Unmap();
        Assert.Equal(new byte[] { 0, 42, 0, 0 }, bridge.LastWrittenMappedRange);
        Assert.Throws<ObjectDisposedException>(() => _ = memory.Span);
    }

    [Fact]
    public async Task BrowserBufferIgnoresLateMapCompletionAfterUnmapAndRemap()
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new FakeBrowserBridge { MapCompletion = pending.Task };
        using var gpu = new BrowserWebGpu(bridge);
        using var session = await GpuSession.CreateAsync(gpu);
        using var buffer = session.CreateBuffer(new GpuBufferDescriptor { Size = 16, Usage = GpuBufferUsage.MapWrite });
        var oldMap = buffer.MapAsync(GpuMapMode.Write, 0, 8);
        buffer.Unmap();
        bridge.MapCompletion = Task.CompletedTask;
        await buffer.MapAsync(GpuMapMode.Write, 8, 8);
        buffer.GetMappedRange(8)[0] = 42;
        pending.SetResult();
        await Assert.ThrowsAsync<GpuAbortException>(() => oldMap);
        Assert.Equal(GpuBufferMapState.Mapped, buffer.MapState);
        Assert.Equal(42, buffer.GetMappedRange(8)[0]);
    }

    [Fact]
    public async Task BrowserWebGpuTranslatesAbortErrorAndHandlesMissingAdapter()
    {
        var bridge = new FakeBrowserBridge { ReturnNullAdapter = true };
        using var gpu = new BrowserWebGpu(bridge);
        Assert.Null(await gpu.RequestAdapterAsync());

        bridge.ReturnNullAdapter = false;
        using var adapter = (await gpu.RequestAdapterAsync())!;
        using var device = await adapter.RequestDeviceAsync();
        using var buf = device.CreateBuffer(new GpuBufferDescriptor { Size = 16, Usage = GpuBufferUsage.MapRead });
        bridge.ThrowAbortOnMap = true;
        await Assert.ThrowsAsync<GpuAbortException>(() => buf.MapAsync(GpuMapMode.Read));
        Assert.Equal(GpuBufferMapState.Unmapped, buf.MapState);
    }

    [Fact]
    public async Task TextEngineRebuildsBrowserTextBackendAfterTrap()
    {
        var bridge = new FakeBrowserBridge();
        var backend = await BrowserTextBackend.LoadAsync(bridge, "./icicle-text.wasm");
        var engine = TextEngine.Create(backend);
        var revBefore = engine.Revision;
        bridge.TrapOnceOnShape = true;
        // Bundled faces cannot be evicted, so TextEngine rebuilds the backend and rethrows; subsequent calls succeed.
        Assert.Throws<TextBackendTrapException>(() => engine.Shape("AB", new ShapeStyle("ui", 16)));
        Assert.Contains(false, bridge.TextRebuildCalls);
        Assert.True(engine.Revision > revBefore);
        var glyphs = engine.Shape("AB", new ShapeStyle("ui", 16));
        Assert.NotEmpty(glyphs);
    }

    [Fact]
    public void BrowserCommandStreamRoundTripsAllBatchableOpcodes()
    {
        var stream = new BrowserCommandStream(initialCapacity: 16);
        var rp = stream.WriteBeginRenderPass(10, new GpuRenderPassDescriptor { Label = "rp", ColorAttachments = [] }, static _ => 0, static _ => 0);
        Assert.Equal(-1, rp);
        stream.WriteSetPipeline(rp, 20);
        stream.WriteSetBindGroup(rp, 1, 21, [64u, 128u]);
        stream.WriteSetVertexBuffer(rp, 0, 22, 16, 256);
        stream.WriteSetVertexBuffer(rp, 1, 23, 0, -1);
        stream.WriteSetIndexBuffer(rp, 24, GpuIndexFormat.Uint32, 8, -1);
        stream.WriteSetViewport(rp, 1f, 2f, 800f, 600f, 0f, 1f);
        stream.WriteSetScissorRect(rp, 4, 8, 400, 300);
        stream.WriteSetBlendConstant(rp, 0.25, 0.5, 0.75, 1.0);
        stream.WriteSetStencilReference(rp, 7);
        stream.WriteDraw(rp, 36, 2, 3, 1);
        stream.WriteDrawIndexed(rp, 12, 4, 2, -5, 3);
        stream.WriteDrawIndirect(rp, 25, 32);
        stream.WriteDrawIndexedIndirect(rp, 26, 64);
        stream.WriteMultiDrawIndirect(rp, 27, 16, 8, 28, 4);
        stream.WriteMultiDrawIndexedIndirect(rp, 29, 32, 16, 0, 0);
        stream.WriteExecuteBundles(rp, [30, 31]);
        stream.WriteBeginOcclusionQuery(rp, 2);
        stream.WriteEndOcclusionQuery(rp);
        stream.WriteSetLabel(rp, "renamed");
        stream.WriteEndPass(rp);

        var cp = stream.WriteBeginComputePass(10, new GpuComputePassDescriptor { Label = "cp" }, static _ => 0);
        Assert.Equal(-2, cp);
        stream.WriteSetPipeline(cp, 40);
        stream.WriteSetBindGroup(cp, 0, 41, []);
        stream.WriteDispatchWorkgroups(cp, 8, 4, 2);
        stream.WriteDispatchWorkgroupsIndirect(cp, 42, 128);
        stream.WriteEndPass(cp);

        stream.WriteCopyBufferToBuffer(10, 50, 12, 51, 24, 96);
        stream.WriteCopyBufferToTexture(10, "{\"a\":1}");
        stream.WriteCopyTextureToBuffer(10, "{\"b\":2}");
        stream.WriteCopyTextureToTexture(10, "{\"c\":3}");
        stream.WriteClearBuffer(10, 52, 4, 64);
        stream.WriteResolveQuerySet(10, 53, 0, 4, 54, 16);
        stream.WritePushDebugGroup(10, "frame");
        stream.WriteInsertDebugMarker(10, "mark");
        stream.WritePopDebugGroup(10);

        var decoded = BrowserCommandStream.Decode(stream.WrittenSpan);
        Assert.Equal(36, decoded.Count);
        Assert.Equal(BrowserGpuOpcode.BeginRenderPass, decoded[0].Opcode);
        Assert.Equal(-1, decoded[0].Target);
        Assert.Equal(10, decoded[0].HandleA);
        Assert.Equal("{\"label\":\"rp\",\"colorAttachments\":[]}", decoded[0].Text);

        Assert.Equal(BrowserGpuOpcode.SetBindGroup, decoded[2].Opcode);
        Assert.Equal([64u, 128u], decoded[2].UIntArgs!);

        Assert.Equal(BrowserGpuOpcode.SetIndexBuffer, decoded[5].Opcode);
        Assert.Equal(1u, decoded[5].U0); // uint32
        Assert.Equal(8.0, decoded[5].D0);
        Assert.Equal(-1.0, decoded[5].D1);

        Assert.Equal(BrowserGpuOpcode.SetViewport, decoded[6].Opcode);
        Assert.Equal(800f, decoded[6].F2);

        Assert.Equal(BrowserGpuOpcode.DrawIndexed, decoded[11].Opcode);
        Assert.Equal(12u, decoded[11].U0);
        Assert.Equal(-5, decoded[11].HandleA);

        Assert.Equal(BrowserGpuOpcode.ExecuteBundles, decoded[16].Opcode);
        Assert.Equal([30, 31], decoded[16].IntArgs!);

        Assert.Equal(BrowserGpuOpcode.SetLabel, decoded[19].Opcode);
        Assert.Equal("renamed", decoded[19].Text);

        Assert.Equal(BrowserGpuOpcode.DispatchWorkgroups, decoded[24].Opcode);
        Assert.Equal((8u, 4u, 2u), (decoded[24].U0, decoded[24].U1, decoded[24].U2));

        Assert.Equal(BrowserGpuOpcode.CopyBufferToBuffer, decoded[27].Opcode);
        Assert.Equal((50, 12.0, 51, 24.0, 96.0), (decoded[27].HandleA, decoded[27].D0, decoded[27].HandleB, decoded[27].D1, decoded[27].D2));

        Assert.Equal(BrowserGpuOpcode.PopDebugGroup, decoded[35].Opcode);

        stream.Reset();
        Assert.True(stream.IsEmpty);
        Assert.Equal(-1, stream.WriteBeginComputePass(10, null, static _ => 0));
    }

    [Fact]
    public void BrowserPresentationTargetCachesMetricsWithoutPollingBridgeOnWidthRead()
    {
        var bridge = new FakeBrowserBridge
        {
            CanvasMetrics = new BrowserCanvasMetrics(7, 1280, 720, 640, 2f, 2.0),
        };
        using var host = new BrowserHost(bridge);
        var target = host.AttachWindow("main", "#c");
        var before = bridge.CanvasGetMetricsCalls;

        Assert.Equal(1280u, target.Width);
        Assert.Equal(720u, target.Height);
        Assert.Equal(2f, target.ScaleFactor);
        Assert.Equal(1280u, target.Width);
        Assert.Equal(before, bridge.CanvasGetMetricsCalls);

        // ResizeObserver push callback updates cached metrics without synchronous polling.
        bridge.TriggerCanvasResize("main", 1920, 1080, 960, 2f, 2.0);
        Assert.Equal(1920u, target.Width);
        Assert.Equal(1080u, target.Height);
        Assert.Equal(2f, target.ScaleFactor);
        Assert.Equal(before, bridge.CanvasGetMetricsCalls);

        // Explicit RefreshMetrics reads the bridge once.
        bridge.CanvasMetrics = new BrowserCanvasMetrics(7, 800, 600, 800, 1f, 1.0);
        target.RefreshMetrics();
        Assert.Equal(before + 1, bridge.CanvasGetMetricsCalls);
        Assert.Equal(800u, target.Width);
        Assert.Equal(600u, target.Height);
        Assert.Equal(1f, target.ScaleFactor);
    }

    [Fact]
    public void BrowserHostDetectsWorkerBlockingCapabilityAndParsesEnvIsWorker()
    {
        var workerEnv = BrowserHost.ParseEnvironmentInfo("""{"crossOriginIsolated":true,"hardwareConcurrency":8,"hasWorker":true,"hasGpu":true,"timeOrigin":10,"devicePixelRatio":1,"isWorker":true}""");
        var mainEnv = BrowserHost.ParseEnvironmentInfo("""{"crossOriginIsolated":true,"hardwareConcurrency":8,"hasWorker":true,"hasGpu":true,"timeOrigin":10,"devicePixelRatio":1,"isWorker":false}""");

        Assert.True(workerEnv.IsWorker);
        Assert.False(mainEnv.IsWorker);
        Assert.False(BrowserHost.ResolveCanBlockOnThread(isBrowser: true, isWorker: false));
        Assert.True(BrowserHost.ResolveCanBlockOnThread(isBrowser: true, isWorker: true));
        Assert.True(BrowserHost.ResolveCanBlockOnThread(isBrowser: false, isWorker: false));

        var bridge = new FakeBrowserBridge { Environment = workerEnv };
        using var host = new BrowserHost(bridge);
        Assert.True(host.IsWorker);
        Assert.True(host.CanBlock);
    }

    [Fact]
    public void BrowserInputBinaryDrainDecodesEventsHandlesGrowthAndShortCircuitsIdle()
    {
        // Build a tiny binary payload covering pointer (with delta), key, text, and focus.
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        static void WriteStr(BinaryWriter w, string s)
        {
            var utf8 = Encoding.UTF8.GetBytes(s);
            w.Write(utf8.Length);
            w.Write(utf8);
        }

        // pointer: move with delta on "main"
        bw.Write((byte)1);
        WriteStr(bw, "main");
        bw.Write((byte)0); // move
        bw.Write((byte)1); // hasDelta
        bw.Write(2);       // pointerId
        bw.Write(10.0);
        bw.Write(20.0);
        bw.Write(-1);
        bw.Write(1);
        bw.Write(3);       // Shift | Control
        bw.Write(4.5);
        bw.Write(-2.5);

        // key: down KeyA 'a' repeat=true
        bw.Write((byte)3);
        WriteStr(bw, "main");
        bw.Write((byte)0);
        WriteStr(bw, "KeyA");
        WriteStr(bw, "a");
        bw.Write((byte)1);
        bw.Write(1);

        // text: "你好"
        bw.Write((byte)4);
        WriteStr(bw, "main");
        WriteStr(bw, "你好");

        // focus: false
        bw.Write((byte)7);
        WriteStr(bw, "main");
        bw.Write((byte)0);
        bw.Flush();

        var payload = ms.ToArray();
        var bridge = new FakeBrowserBridge { UseBinaryInput = true };
        using var input = new BrowserInput(bridge);

        // Idle frame returns empty immediately without touching JSON.
        Assert.Empty(input.Drain());
        Assert.Equal(0, bridge.InputDrainJsonCalls);

        bridge.InputEventsBin = payload;
        var events = input.Drain();
        Assert.Equal(4, events.Count);
        Assert.Equal(0, bridge.InputDrainJsonCalls);
        var ptr = Assert.IsType<PointerInputEvent>(events[0]);
        Assert.Same("main", ptr.Window);
        Assert.Equal((4.5, -2.5), (ptr.Dx, ptr.Dy));
        var key = Assert.IsType<KeyInputEvent>(events[1]);
        Assert.Equal(("KeyA", "a", true), (key.Code, key.Key, key.Repeat));
        Assert.Equal("你好", Assert.IsType<TextInputEvent>(events[2]).Text);
        Assert.False(Assert.IsType<FocusInputEvent>(events[3]).Focused);

        // Oversized payload triggers scratch buffer growth (-needed -> retry).
        using var big = new MemoryStream();
        using var bbw = new BinaryWriter(big, Encoding.UTF8, leaveOpen: true);
        bbw.Write((byte)4);
        WriteStr(bbw, "main");
        var longText = new string('z', 5000);
        WriteStr(bbw, longText);
        bbw.Flush();
        bridge.InputEventsBin = big.ToArray();
        var grown = input.Drain();
        Assert.Equal(longText, Assert.IsType<TextInputEvent>(Assert.Single(grown)).Text);
    }

    [Fact]
    public async Task BrowserGpuObjectDisposedWhileRecordingStaysAliveUntilItsCommandsReplay()
    {
        var bridge = new FakeBrowserBridge();
        using var gpu = new BrowserWebGpu(bridge);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter.RequestDeviceAsync();
        using var bgl = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor { Entries = [] });

        using var encoder = device.CreateCommandEncoder();
        using (var pass = encoder.BeginComputePass())
        {
            using var bg = device.CreateBindGroup(new GpuBindGroupDescriptor { Layout = bgl, Entries = [] });
            pass.SetBindGroup(0, bg);
            pass.End();
        }
        using var cmd = encoder.Finish();

        var bgHandle = Assert.Single(BrowserCommandStream.Decode(bridge.ReplayedCommandBatches[^1]), c => c.Opcode == BrowserGpuOpcode.SetBindGroup).HandleA;
        Assert.DoesNotContain(bgHandle, bridge.ReleasedAtReplay[^1]);
        Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == bgHandle));
    }

    [Fact]
    public async Task BrowserPassDescriptorsReachReplayWithEveryAttachmentFieldIntact()
    {
        var bridge = new FakeBrowserBridge();
        using var gpu = new BrowserWebGpu(bridge);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter.RequestDeviceAsync();
        using var tex = device.CreateTexture(new GpuTextureDescriptor
        {
            Size = new GpuExtent3D(4, 4, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        using var color = tex.CreateView(new GpuTextureViewDescriptor { Label = "color" });
        var colorH = bridge.CreatedTextureViewCalls[^1].ViewHandle;
        using var resolve = tex.CreateView(new GpuTextureViewDescriptor { Label = "resolve" });
        var resolveH = bridge.CreatedTextureViewCalls[^1].ViewHandle;
        using var depth = tex.CreateView(new GpuTextureViewDescriptor { Label = "depth" });
        var depthH = bridge.CreatedTextureViewCalls[^1].ViewHandle;
        using var occlusion = device.CreateQuerySet(new GpuQuerySetDescriptor { Type = GpuQueryType.Occlusion, Count = 1 });
        using var timestamps = device.CreateQuerySet(new GpuQuerySetDescriptor { Type = GpuQueryType.Timestamp, Count = 2 });
        var (occlusionH, timestampsH) = (bridge.CreatedQuerySetHandles[0], bridge.CreatedQuerySetHandles[1]);

        using var encoder = device.CreateCommandEncoder();
        encoder.BeginRenderPass(new GpuRenderPassDescriptor
        {
            Label = "main \"pass\"",
            ColorAttachments =
            [
                new GpuRenderPassColorAttachment { ClearValue = new GpuColor(1, 1, 1, 1) },
                new GpuRenderPassColorAttachment
                {
                    View = color,
                    ResolveTarget = resolve,
                    DepthSlice = 2,
                    LoadOp = GpuLoadOp.Clear,
                    StoreOp = GpuStoreOp.Discard,
                    ClearValue = new GpuColor(0.25, 0.1, 0.75, 1),
                },
                new GpuRenderPassColorAttachment { View = color, LoadOp = GpuLoadOp.Load, StoreOp = GpuStoreOp.Store },
            ],
            DepthStencilAttachment = new GpuRenderPassDepthStencilAttachment
            {
                View = depth,
                DepthClearValue = 0.1f,
                DepthLoadOp = GpuLoadOp.Clear,
                DepthStoreOp = GpuStoreOp.Store,
                StencilClearValue = 3,
                StencilReadOnly = true,
            },
            OcclusionQuerySet = occlusion,
            TimestampWrites = new GpuPassTimestampWrites(timestamps, BeginningOfPassWriteIndex: 0),
        }).End();
        encoder.BeginRenderPass(new GpuRenderPassDescriptor
        {
            ColorAttachments = [],
            DepthStencilAttachment = new GpuRenderPassDepthStencilAttachment
            {
                View = depth,
                DepthReadOnly = true,
                StencilLoadOp = GpuLoadOp.Load,
                StencilStoreOp = GpuStoreOp.Discard,
            },
        }).End();
        encoder.BeginComputePass(new GpuComputePassDescriptor
        {
            Label = "cull",
            TimestampWrites = new GpuPassTimestampWrites(timestamps, EndOfPassWriteIndex: 1),
        }).End();
        encoder.BeginComputePass(new GpuComputePassDescriptor()).End();
        using var cmd = encoder.Finish();

        var begins = BrowserCommandStream.Decode(bridge.ReplayedCommandBatches[^1])
            .Where(c => c.Opcode is BrowserGpuOpcode.BeginRenderPass or BrowserGpuOpcode.BeginComputePass)
            .Select(c => c.Text!)
            .ToArray();
        Assert.Equal(
            [
                $$$"""{"label":"main \u0022pass\u0022","colorAttachments":[null,{"view":{{{colorH}}},"resolveTarget":{{{resolveH}}},"depthSlice":2,"loadOp":"clear","storeOp":"discard","clearValue":{"r":0.25,"g":0.1,"b":0.75,"a":1}},{"view":{{{colorH}}},"loadOp":"load","storeOp":"store"}],"depthStencilAttachment":{"view":{{{depthH}}},"depthClearValue":0.1,"depthLoadOp":"clear","depthStoreOp":"store","depthReadOnly":false,"stencilClearValue":3,"stencilReadOnly":true},"occlusionQuerySet":{{{occlusionH}}},"timestampWrites":{"querySet":{{{timestampsH}}},"beginningOfPassWriteIndex":0}}""",
                $$$"""{"label":"","colorAttachments":[],"depthStencilAttachment":{"view":{{{depthH}}},"depthReadOnly":true,"stencilClearValue":0,"stencilLoadOp":"load","stencilStoreOp":"discard","stencilReadOnly":false}}""",
                $$$"""{"label":"cull","timestampWrites":{"querySet":{{{timestampsH}}},"endOfPassWriteIndex":1}}""",
                "{}",
            ],
            begins);
    }

    [Fact]
    public async Task BrowserBeginRenderPassOnAWarmEncoderAllocatesOnlyThePassEncoder()
    {
        var bridge = new FakeBrowserBridge();
        using var gpu = new BrowserWebGpu(bridge);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter.RequestDeviceAsync();
        using var tex = device.CreateTexture(new GpuTextureDescriptor
        {
            Size = new GpuExtent3D(4, 4, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        using var view = tex.CreateView();
        var descriptor = new GpuRenderPassDescriptor
        {
            Label = "opaque",
            ColorAttachments = [new GpuRenderPassColorAttachment { View = view, LoadOp = GpuLoadOp.Clear, StoreOp = GpuStoreOp.Store, ClearValue = new GpuColor(0, 0, 0, 1) }],
            DepthStencilAttachment = new GpuRenderPassDepthStencilAttachment { View = view, DepthClearValue = 1, DepthLoadOp = GpuLoadOp.Clear, DepthStoreOp = GpuStoreOp.Store },
        };
        var compute = new GpuComputePassDescriptor { Label = "cull" };
        const int Passes = 100;
        const int Runs = 5;
        // A previous frame grows the pooled command stream so the warm-up and measured runs never resize it.
        using (var warm = device.CreateCommandEncoder())
        {
            for (var i = 0; i < Passes * (Runs + 1); i++)
            {
                warm.BeginRenderPass(descriptor).End();
                warm.BeginComputePass(compute).End();
            }
            using var warmCmd = warm.Finish();
        }

        using var encoder = device.CreateCommandEncoder();
        var perPassPair = Allocations.Measure(() =>
        {
            for (var i = 0; i < Passes; i++)
            {
                encoder.BeginRenderPass(descriptor).End();
                encoder.BeginComputePass(compute).End();
            }
        }, Runs) / Passes;

        // Two small pass-encoder objects; descriptors go straight into the command stream.
        Assert.True(perPassPair < 200, $"Allocated {perPassPair} bytes per render+compute pass pair.");
        using var cmd = encoder.Finish();
    }

    [Fact]
    public async Task BrowserCanvasReleasesEachFramesTextureAndReacquiresAfterAFrameThatNeverPresented()
    {
        var bridge = new FakeBrowserBridge();
        using var gpu = new BrowserWebGpu(bridge);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter.RequestDeviceAsync();
        using var target = gpu.AttachCanvas("main", "#c");
        target.Configure(device);

        // Frame 1 presents; frame 2 throws before Present; frame 3 is current.
        var textures = new List<IGpuTexture>();
        var frames = new List<(int Texture, int View)>();
        for (var i = 0; i < 3; i++)
        {
            var tex = target.GetCurrentTexture();
            textures.Add(tex);
            tex.CreateView();
            frames.Add((bridge.CreatedTextureViewCalls[^1].TextureHandle, bridge.CreatedTextureViewCalls[^1].ViewHandle));
            if (i == 0) target.Present();
        }

        Assert.NotSame(textures[1], textures[2]);
        Assert.NotEqual(frames[1].Texture, frames[2].Texture);
        foreach (var (texture, view) in frames.Take(2))
        {
            Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == texture));
            Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == view));
        }
        Assert.DoesNotContain(frames[2].Texture, bridge.ReleasedHandles);
        Assert.DoesNotContain(frames[2].View, bridge.ReleasedHandles);
    }

    [Fact]
    public async Task BrowserGpuTextureCachesDefaultViewIgnoresExternalDisposeAndReleasesOnParentDispose()
    {
        var bridge = new FakeBrowserBridge();
        using var gpu = new BrowserWebGpu(bridge);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter.RequestDeviceAsync();

        var tex = device.CreateTexture(new GpuTextureDescriptor
        {
            Label = "cached-tex",
            Size = new GpuExtent3D(16, 16, 1),
            MipLevelCount = 3,
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.TextureBinding,
            ViewFormats = [GpuTextureFormat.Rgba8UnormSrgb],
        });
        var texHandle = bridge.LastCreatedTextureHandle;

        var defaultView = tex.CreateView();
        var explicitDefaultView = tex.CreateView(new GpuTextureViewDescriptor());
        Assert.Same(defaultView, explicitDefaultView);
        var defaultViewCall = Assert.Single(bridge.CreatedTextureViewCalls);
        Assert.Equal(texHandle, defaultViewCall.TextureHandle);

        // External Dispose() on cached default view must be a safe no-op.
        defaultView.Dispose();
        explicitDefaultView.Dispose();
        Assert.DoesNotContain(defaultViewCall.ViewHandle, bridge.ReleasedHandles);
        Assert.Same(defaultView, tex.CreateView());
        Assert.Single(bridge.CreatedTextureViewCalls);

        // Non-default descriptors allocate independent views released on their own Dispose().
        var fmtView = tex.CreateView(new GpuTextureViewDescriptor { Format = GpuTextureFormat.Rgba8UnormSrgb });
        var mipView = tex.CreateView(new GpuTextureViewDescriptor { BaseMipLevel = 1, MipLevelCount = 1 });
        var aspectView = tex.CreateView(new GpuTextureViewDescriptor { Aspect = GpuTextureAspect.DepthOnly });
        var labeledView = tex.CreateView(new GpuTextureViewDescriptor { Label = "custom" });
        Assert.Equal(5, bridge.CreatedTextureViewCalls.Count);
        Assert.NotSame(defaultView, fmtView);
        Assert.NotSame(defaultView, mipView);
        Assert.NotSame(defaultView, aspectView);
        Assert.NotSame(defaultView, labeledView);
        Assert.NotSame(fmtView, mipView);

        var nonDefaultHandles = bridge.CreatedTextureViewCalls.Skip(1).Select(static c => c.ViewHandle).ToArray();
        fmtView.Dispose();
        mipView.Dispose();
        aspectView.Dispose();
        labeledView.Dispose();
        foreach (var h in nonDefaultHandles)
            Assert.Contains(h, bridge.ReleasedHandles);
        Assert.DoesNotContain(defaultViewCall.ViewHandle, bridge.ReleasedHandles);

        // Disposing parent texture finally releases the cached default view (once).
        tex.Dispose();
        tex.Dispose();
        Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == defaultViewCall.ViewHandle));
        Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == texHandle));
        Assert.Throws<ObjectDisposedException>(() => tex.CreateView());

        // Destroying a texture also releases its cached default view.
        using var destroyedTex = device.CreateTexture(new GpuTextureDescriptor
        {
            Size = new GpuExtent3D(4, 4, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.TextureBinding,
        });
        _ = destroyedTex.CreateView();
        var destroyedDefaultHandle = bridge.CreatedTextureViewCalls[^1].ViewHandle;
        destroyedTex.Destroy();
        Assert.Contains(destroyedDefaultHandle, bridge.ReleasedHandles);
    }

    [Fact]
    public async Task BrowserGpuPipelinesCacheBindGroupLayoutsIgnoreExternalDisposeAndReleaseOnParentDispose()
    {
        var bridge = new FakeBrowserBridge();
        using var gpu = new BrowserWebGpu(bridge);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter.RequestDeviceAsync();
        using var shader = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "s", Code = "@compute @workgroup_size(1) fn cs() {}" });

        var cPipe = device.CreateComputePipeline(new GpuComputePipelineDescriptor
        {
            Label = "cp",
            Compute = new GpuProgrammableStage { Module = shader, EntryPoint = "cs" },
        });
        var cPipeHandle = bridge.LastCreatedComputePipelineHandle;

        var c0a = cPipe.GetBindGroupLayout(0);
        var c0b = cPipe.GetBindGroupLayout(0);
        var c5 = cPipe.GetBindGroupLayout(5);
        Assert.Same(c0a, c0b);
        Assert.NotSame(c0a, c5);
        Assert.Equal(2, bridge.PipelineBindGroupLayoutCalls.Count);
        var c0Handle = bridge.PipelineBindGroupLayoutCalls[0].BglHandle;
        var c5Handle = bridge.PipelineBindGroupLayoutCalls[1].BglHandle;

        c0a.Dispose();
        c5.Dispose();
        Assert.DoesNotContain(c0Handle, bridge.ReleasedHandles);
        Assert.DoesNotContain(c5Handle, bridge.ReleasedHandles);
        Assert.Same(c0a, cPipe.GetBindGroupLayout(0));
        Assert.Same(c5, cPipe.GetBindGroupLayout(5));

        var c64 = cPipe.GetBindGroupLayout(64);
        var c64Handle = bridge.PipelineBindGroupLayoutCalls[^1].BglHandle;
        c64.Dispose();
        Assert.Contains(c64Handle, bridge.ReleasedHandles);

        cPipe.Dispose();
        cPipe.Dispose();
        Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == c0Handle));
        Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == c5Handle));
        Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == cPipeHandle));

        var rPipe = device.CreateRenderPipeline(new GpuRenderPipelineDescriptor
        {
            Label = "rp",
            Vertex = new GpuVertexState { Module = shader, EntryPoint = "vs" },
        });
        var rPipeHandle = bridge.LastCreatedRenderPipelineHandle;
        var beforeRenderCalls = bridge.PipelineBindGroupLayoutCalls.Count;

        var r0a = rPipe.GetBindGroupLayout(0);
        var r0b = rPipe.GetBindGroupLayout(0);
        var r2 = rPipe.GetBindGroupLayout(2);
        Assert.Same(r0a, r0b);
        Assert.NotSame(r0a, r2);
        Assert.Equal(beforeRenderCalls + 2, bridge.PipelineBindGroupLayoutCalls.Count);
        var r0Handle = bridge.PipelineBindGroupLayoutCalls[beforeRenderCalls].BglHandle;
        var r2Handle = bridge.PipelineBindGroupLayoutCalls[beforeRenderCalls + 1].BglHandle;

        r0a.Dispose();
        r2.Dispose();
        Assert.DoesNotContain(r0Handle, bridge.ReleasedHandles);
        Assert.DoesNotContain(r2Handle, bridge.ReleasedHandles);
        Assert.Same(r0a, rPipe.GetBindGroupLayout(0));

        rPipe.Dispose();
        rPipe.Dispose();
        Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == r0Handle));
        Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == r2Handle));
        Assert.Equal(1, bridge.ReleasedHandles.Count(h => h == rPipeHandle));
    }

    [Fact]
    public async Task CanvasPresentForwardsToBridgeAndAppHostResumeStartsPausedAppAfterSceneLoad()
    {
        var bridge = new FakeBrowserBridge();
        await using var appHost = new BrowserAppHost(bridge, defaultAppFactory: (_, mode, exec, host) =>
            App.Create(new AppOptions([TransformPlugin.Instance], Host: host, Mode: mode, ExecutorMode: exec)));

        var info = await appHost.MountAsync(new BrowserAppMountOptions(
            "main",
            static (host, mode, exec) => App.Create(new AppOptions([TransformPlugin.Instance], Host: host, Mode: mode, ExecutorMode: exec)),
            CanvasSelector: "#icicle-canvas",
            Paused: true));
        Assert.Equal("paused", info.Status);
        Assert.Equal(0, bridge.PendingFrameCount);

        var target = appHost.TryGetHost("main")!.PresentationTargets["main"];
        target.Present();
        Assert.Equal([bridge.CanvasMetrics.ContextHandle], bridge.PresentedContexts);

        appHost.Resume("main");
        Assert.Equal("running", Assert.Single(appHost.ListApps()).Status);
        Assert.Equal(1, bridge.PendingFrameCount);
        Assert.Throws<IcicleError>(() => appHost.Resume("missing"));

        // Cloning a scene in host.create_app with paused=false must populate the cloned entity before the first rAF runs.
        var mainApp = appHost.TryGetApp("main")!;
        mainApp.World.Spawn(CoreComponents.SceneId.Init("hero"));
        var send = appHost.Connect("main");
        var sawHeroOnFirstRaf = false;
        bridge.OnRequestFrame = () =>
        {
            if (appHost.TryGetApp("clone") is { } cloneApp)
                sawHeroOnFirstRaf = cloneApp.World.AliveEntityCount > 0;
        };
        var reply = await send("""{"jsonrpc":"2.0","id":1,"method":"host.create_app","params":{"appId":"clone","mode":"play","paused":false,"sceneFrom":"main"}}""");
        Assert.Contains("\"running\"", reply);
        Assert.True(sawHeroOnFirstRaf);
    }

    [Fact]
    public async Task RebuildAppKeepsCanvasAndInputAttachedWhetherTheRebuildFailsOrSucceeds()
    {
        var bridge = new FakeBrowserBridge();
        var failBuild = false;
        await using var appHost = new BrowserAppHost(bridge);
        await appHost.MountAsync(new BrowserAppMountOptions(
            "main",
            (host, mode, exec) => failBuild
                ? throw new InvalidOperationException("simulated compile error")
                : App.Create(new AppOptions([TransformPlugin.Instance], Host: host, Mode: mode, ExecutorMode: exec)),
            CanvasSelector: "#main-canvas",
            Paused: false));
        appHost.AddWindow("main", "aux", "#aux-canvas");
        var oldHost = appHost.TryGetHost("main")!;

        failBuild = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => appHost.RebuildAppAsync("main"));
        Assert.Same(oldHost, appHost.TryGetHost("main"));
        Assert.Equal(["aux", "main"], bridge.AttachedCanvases.Order(StringComparer.Ordinal));
        Assert.Equal(["aux", "main"], bridge.AttachedInputs.Order(StringComparer.Ordinal));
        bridge.TriggerCanvasResize("main", 640, 480, 320, 2f, 2.0);
        Assert.Equal(640u, oldHost.PresentationTargets["main"].Width);

        failBuild = false;
        await appHost.RebuildAppAsync("main");
        var newHost = appHost.TryGetHost("main")!;
        Assert.NotSame(oldHost, newHost);
        Assert.Equal(["aux", "main"], bridge.AttachedCanvases.Order(StringComparer.Ordinal));
        Assert.Equal(["aux", "main"], bridge.AttachedInputs.Order(StringComparer.Ordinal));
        bridge.TriggerCanvasResize("main", 1024, 768, 512, 2f, 2.0);
        Assert.Equal(1024u, newHost.PresentationTargets["main"].Width);
        Assert.Equal(["aux", "main"], newHost.PresentationTargets.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RebuildAppSuspendsTheOldFrameLoopAndRestoresItsCanvasConfigurationAndPictureWhenTheRebuildFails()
    {
        var bridge = new FakeBrowserBridge();
        var failBuild = false;
        App? oldApp = null;
        var oldFramesDuringBuild = new List<uint>();
        var postUpdateRuns = 0;
        var countPostUpdates = new PluginDefinition(
            "game.post_updates",
            register: [SystemDefinition.Define("game.post_update", on: CoreSchedules.PostUpdate, run: _ => postUpdateRuns++)]);
        uint FrameOf(App app) => app.World.GetResourceWords(CoreResources.Time)[2];
        await using var appHost = new BrowserAppHost(bridge);
        await appHost.MountAsync(new BrowserAppMountOptions(
            "main",
            (host, mode, exec) =>
            {
                var app = App.Create(new AppOptions([TransformPlugin.Instance, countPostUpdates], Host: host, Mode: mode, ExecutorMode: exec));
                var adapter = host.Gpu!.RequestAdapterAsync().GetAwaiter().GetResult()!;
                host.PresentationTargets["main"].Configure(adapter.RequestDeviceAsync().GetAwaiter().GetResult());
                if (oldApp is not null)
                {
                    var before = FrameOf(oldApp);
                    bridge.PumpOneFrame(200);
                    bridge.PumpOneFrame(216);
                    oldFramesDuringBuild.Add(FrameOf(oldApp) - before);
                }
                return failBuild ? throw new InvalidOperationException("simulated late start failure") : app;
            },
            CanvasSelector: "#main-canvas",
            Paused: false));
        oldApp = appHost.TryGetApp("main")!;
        Assert.Single(bridge.ConfiguredCanvasDevices);

        failBuild = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => appHost.RebuildAppAsync("main"));
        Assert.Equal([0u], oldFramesDuringBuild);
        var devices = bridge.ConfiguredCanvasDevices;
        Assert.Equal(3, devices.Count);
        Assert.NotEqual(devices[0], devices[1]);
        Assert.Equal(devices[0], devices[2]);
        var frame = FrameOf(oldApp);
        for (var i = 0; i < 4; i++) bridge.PumpOneFrame(300 + i * 16);
        Assert.True(FrameOf(oldApp) > frame, "the old App's frame loop resumes after a failed rebuild");

        // A paused old App draws its picture once into the restored canvas.
        ((AppDriver)oldApp.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)!).Pause();
        await Assert.ThrowsAsync<InvalidOperationException>(() => appHost.RebuildAppAsync("main"));
        Assert.Equal(5, devices.Count);
        Assert.Equal(devices[0], devices[4]);
        frame = FrameOf(oldApp);
        var postUpdatesBefore = postUpdateRuns;
        for (var i = 0; i < 4; i++) bridge.PumpOneFrame(400 + i * 16);
        Assert.Equal(postUpdatesBefore + 1, postUpdateRuns);
        Assert.Equal(frame, FrameOf(oldApp));
        Assert.Equal("paused", Assert.Single(appHost.ListApps()).Status);

        failBuild = false;
        await appHost.RebuildAppAsync("main");
        Assert.Equal([0u, 0u, 0u], oldFramesDuringBuild);
        Assert.Equal(6, devices.Count);
        Assert.NotEqual(devices[0], devices[5]);
    }

    [Fact]
    public async Task ContinuouslySteppingGamesDoNotEnterManagedCodeSynchronouslyWhenInputArrives()
    {
        var bridge = new FakeBrowserBridge();
        await using var host = new BrowserAppHost(bridge);
        await host.MountAsync(new BrowserAppMountOptions("main",
            (h, mode, exec) => App.Create(new AppOptions([TransformPlugin.Instance], Host: h, Mode: mode, ExecutorMode: exec)),
            Mode: AppMode.Play, CanvasSelector: "#main"));
        Assert.Contains("main", bridge.AttachedInputs);
        Assert.Equal(0, bridge.InputReadyRegistrations);
        bridge.PumpOneFrame(16);
        Assert.True(bridge.PendingFrameCount > 0);
        await host.RebuildAppAsync("main");
        Assert.Equal(0, bridge.InputReadyRegistrations);
    }

    [Fact]
    public async Task IdleEditAppStopsSteppingAndInputOrACanvasResizeWakesItAcrossRebuilds()
    {
        var bridge = new FakeBrowserBridge();
        var steps = 0;
        var countSteps = new PluginDefinition(
            "game.steps",
            register: [SystemDefinition.Define("game.step", on: CoreSchedules.PostUpdate, run: _ => steps++)]);
        await using var appHost = new BrowserAppHost(bridge);
        await appHost.MountAsync(new BrowserAppMountOptions(
            "main",
            (host, mode, exec) => App.Create(new AppOptions([TransformPlugin.Instance, countSteps], Host: host, Mode: mode, ExecutorMode: exec)),
            Mode: AppMode.Edit,
            CanvasSelector: "#main-canvas"));

        void Pump(double startMs)
        {
            for (var i = 0; i < 5; i++) bridge.PumpOneFrame(startMs + i * 16);
        }

        Pump(16);
        Assert.Equal(1, steps);
        Assert.Equal(0, bridge.PendingFrameCount);

        bridge.TriggerInputReady("main");
        Pump(200);
        Assert.Equal(2, steps);
        Assert.Equal(0, bridge.PendingFrameCount);

        bridge.TriggerCanvasResize("main", 1024, 768, 512, 2f, 2.0);
        Pump(400);
        Assert.Equal(3, steps);

        appHost.AddWindow("main", "aux", "#aux-canvas");
        Pump(500);
        Assert.Equal(4, steps);

        await appHost.RebuildAppAsync("main");
        Pump(600);
        var afterRebuild = steps;
        bridge.TriggerInputReady("main");
        Pump(800);
        Assert.Equal(afterRebuild + 1, steps);
        bridge.TriggerCanvasResize("main", 640, 480, 320, 2f, 2.0);
        Pump(1000);
        Assert.Equal(afterRebuild + 2, steps);
        Assert.Equal(0, bridge.PendingFrameCount);
    }

    private sealed class TogglePacing : IFramePacing
    {
        public bool IsReady { get; set; }
        public bool Ready() => IsReady;
    }

    private sealed class FakeBrowserBridge : IBrowserBridge
    {
        private int _nextHandle = 10;
        private readonly Queue<Action<double>> _frames = new();
        public int PendingFrameCount => _frames.Count;
        private Action<string>? _relayOnMessage;
        private Action<string>? _relayOnState;

        public BrowserEnvironmentInfo Environment { get; set; } = new(false, 4, true, true, 0, 1);
        public BrowserCanvasMetrics CanvasMetrics { get; set; } = new(5, 800, 600, 400, 2f, 2);
        public int CanvasGetMetricsCalls { get; private set; }
        private readonly Dictionary<string, Action<BrowserCanvasMetrics>> _resizeCallbacks = new(StringComparer.Ordinal);
        public List<byte[]> ReplayedCommandBatches { get; } = [];
        public double NowMs { get; set; }
        public bool ThrowOnStorage { get; set; }
        public Dictionary<string, string> Store { get; } = new(StringComparer.Ordinal);
        public (string Pref, bool Fallback) LastAdapterRequest { get; private set; }
        public byte[] LastWrittenMappedRange { get; private set; } = [];
        public byte[] MappedReadData { get; set; } = [];
        public string LastTextureJson { get; private set; } = string.Empty;
        public int LastCreatedTextureHandle { get; private set; }
        public int LastCreatedComputePipelineHandle { get; private set; }
        public int LastCreatedRenderPipelineHandle { get; private set; }
        public string LastRenderPipelineJson { get; private set; } = string.Empty;
        public List<int> ReleasedHandles { get; } = [];
        public List<(int TextureHandle, string DescriptorJson, int ViewHandle)> CreatedTextureViewCalls { get; } = [];
        public List<(int PipelineHandle, int Index, int BglHandle)> PipelineBindGroupLayoutCalls { get; } = [];
        public List<string> PendingGpuErrors { get; } = [];
        public bool ThrowPipelineError { get; set; }
        public bool ReturnNullAdapter { get; set; }
        public bool ThrowAbortOnMap { get; set; }
        public bool TrapOnceOnShape { get; set; }
        public TaskCompletionSource<string> DeviceLostTcs { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string>? NextAdapter { get; set; }

        public string InputEventsJson { get; set; } = "[]";
        public bool UseBinaryInput { get; set; }
        public byte[] InputEventsBin { get; set; } = [];
        public int InputDrainJsonCalls { get; private set; }
        public string? RecentPaste { get; set; }
        public string ClipboardText { get; set; } = string.Empty;
        public bool LastImeActive { get; private set; }
        public string LastCursor { get; private set; } = string.Empty;
        public bool LastPointerLock { get; private set; }

        public string AudioState { get; set; } = "headless";
        public int AudioSampleRate { get; set; } = 48000;
        public (int ClipId, float Gain, bool Spatial, float PosY, float MaxDistance) LastAudioPlay { get; private set; }
        public float LastAudioUpdateRefDistance { get; private set; }
        public float LastAudioListenerGain { get; private set; }

        public Dictionary<string, BrowserFetchResult> HttpResponses { get; } = new(StringComparer.Ordinal);
        public bool LastFetchNoStore { get; private set; }

        public int ProbeVerdictCode { get; set; }
        public bool ThrowTextTrap { get; set; }
        public List<bool> TextRebuildCalls { get; } = [];

        public List<string> RelaySent { get; } = [];

        public void PumpOneFrame(double nowMs)
        {
            if (_frames.TryDequeue(out var cb)) cb(nowMs);
        }

        public void TriggerCanvasResize(string windowId, uint width, uint height, double shownWidth, float scaleFactor, double dpr)
        {
            CanvasMetrics = CanvasMetrics with { Width = width, Height = height, ShownWidth = shownWidth, ScaleFactor = scaleFactor, DevicePixelRatio = dpr };
            if (_resizeCallbacks.TryGetValue(windowId, out var cb)) cb(CanvasMetrics);
        }

        public void TriggerRelayState(string state) => _relayOnState?.Invoke(state);
        public void TriggerRelayMessage(string json) => _relayOnMessage?.Invoke(json);

        public BrowserEnvironmentInfo GetEnvironmentInfo() => Environment;
        public double PerfNow() => NowMs;
        public int RequestAnimationFrame(Action<double> callback)
        {
            _frames.Enqueue(callback);
            OnRequestFrame?.Invoke();
            return _nextHandle++;
        }
        public void CancelAnimationFrame(int token) { }
        public Task<byte[]> EncodePngAsync(int width, int height, byte[] rgbaBytes) =>
            Task.FromResult(new byte[] { 137, 80, 78, 71 });

        public bool GpuHasNavigator() => Environment.HasGpu;
        public string GpuGetPreferredCanvasFormat() => "bgra8unorm";
        public Task<string> GpuRequestAdapterAsync(bool forceFallback, string powerPreference)
        {
            LastAdapterRequest = (powerPreference, forceFallback);
            if (NextAdapter is not null) return NextAdapter;
            if (ReturnNullAdapter) return Task.FromResult(string.Empty);
            return Task.FromResult($$"""
            {
              "handle": {{_nextHandle++}},
              "info": {"vendor":"test-vendor","architecture":"sim","device":"fake","description":"Fake GPU","subgroupMinSize":4,"subgroupMaxSize":32,"isFallbackAdapter":true},
              "features": ["indirect-first-instance","timestamp-query"],
              "limits": {"maxTextureDimension2D":16384}
            }
            """);
        }
        public Task<string> GpuAdapterRequestDeviceAsync(int adapterHandle, string descriptorJson) =>
            Task.FromResult($$"""
            {
              "handle": {{_nextHandle++}},
              "queue": {{_nextHandle++}},
              "timestampPeriod": 1.0,
              "info": {"vendor":"test-vendor","architecture":"sim","device":"fake","description":"Fake GPU","isFallbackAdapter":true},
              "features": ["indirect-first-instance"],
              "limits": {"maxTextureDimension2D":16384}
            }
            """);
        public Task<string> GpuDeviceAwaitLostAsync(int deviceHandle) => DeviceLostTcs.Task;
        public string GpuDeviceDrainErrors(int deviceHandle)
        {
            if (PendingGpuErrors.Count == 0) return "[]";
            var json = "[" + string.Join(',', PendingGpuErrors) + "]";
            PendingGpuErrors.Clear();
            return json;
        }
        public void GpuDevicePushErrorScope(int deviceHandle, string filter) { }
        public Task<string> GpuDevicePopErrorScopeAsync(int deviceHandle) =>
            Task.FromResult("""{"type":"validation","message":"bad call"}""");
        public void GpuDeviceDestroy(int deviceHandle) { }
        public void GpuSetLabel(int handle, string label) { }
        public void GpuRelease(int handle) => ReleasedHandles.Add(handle);

        public int GpuDeviceCreateBuffer(int deviceHandle, double size, double usage, bool mappedAtCreation, string label) => _nextHandle++;
        public Task MapCompletion { get; set; } = Task.CompletedTask;
        public Task GpuBufferMapAsync(int bufferHandle, double mode, double offset, double size) =>
            ThrowAbortOnMap
                ? Task.FromException(new InvalidOperationException("ICICLE_GPU_ABORT:device lost"))
                : MapCompletion;
        public byte[] GpuBufferReadMappedRange(int bufferHandle, double offset, double size) => (byte[])MappedReadData.Clone();
        public void GpuBufferWriteMappedRange(int bufferHandle, double offset, ReadOnlySpan<byte> data) => LastWrittenMappedRange = data.ToArray();
        public void GpuBufferUnmap(int bufferHandle) { }
        public void GpuBufferDestroy(int bufferHandle) { }

        public int GpuDeviceCreateTexture(int deviceHandle, string descriptorJson)
        {
            LastTextureJson = descriptorJson;
            return LastCreatedTextureHandle = _nextHandle++;
        }
        public int GpuTextureCreateView(int textureHandle, string descriptorJson)
        {
            var viewHandle = _nextHandle++;
            CreatedTextureViewCalls.Add((textureHandle, descriptorJson, viewHandle));
            return viewHandle;
        }
        public void GpuTextureDestroy(int textureHandle) { }
        public int GpuDeviceCreateSampler(int deviceHandle, string descriptorJson) => _nextHandle++;
        public int GpuDeviceCreateBindGroupLayout(int deviceHandle, string descriptorJson) => _nextHandle++;
        public int GpuDeviceCreatePipelineLayout(int deviceHandle, int[] layoutHandles, string label) => _nextHandle++;
        public int GpuDeviceCreateBindGroup(int deviceHandle, string descriptorJson) => _nextHandle++;
        public int GpuDeviceCreateShaderModule(int deviceHandle, string code, string label) => _nextHandle++;
        public Task<string> GpuShaderGetCompilationInfoAsync(int moduleHandle) =>
            Task.FromResult("""[{"message":"unused var","type":"warning","lineNum":1,"linePos":4,"offset":3,"length":2}]""");
        public int GpuDeviceCreateComputePipeline(int deviceHandle, string descriptorJson)
        {
            if (ThrowPipelineError) throw new InvalidOperationException("ICICLE_PIPELINE_ERROR:validation:invalid wgsl");
            return LastCreatedComputePipelineHandle = _nextHandle++;
        }
        public Task<int> GpuDeviceCreateComputePipelineAsync(int deviceHandle, string descriptorJson) =>
            ThrowPipelineError
                ? Task.FromException<int>(new InvalidOperationException("ICICLE_PIPELINE_ERROR:validation:invalid wgsl"))
                : Task.FromResult(LastCreatedComputePipelineHandle = _nextHandle++);
        public int GpuDeviceCreateRenderPipeline(int deviceHandle, string descriptorJson)
        {
            LastRenderPipelineJson = descriptorJson;
            return LastCreatedRenderPipelineHandle = _nextHandle++;
        }
        public Task<int> GpuDeviceCreateRenderPipelineAsync(int deviceHandle, string descriptorJson)
        {
            LastRenderPipelineJson = descriptorJson;
            return Task.FromResult(LastCreatedRenderPipelineHandle = _nextHandle++);
        }
        public int GpuPipelineGetBindGroupLayout(int pipelineHandle, int index)
        {
            var bglHandle = _nextHandle++;
            PipelineBindGroupLayoutCalls.Add((pipelineHandle, index, bglHandle));
            return bglHandle;
        }
        public List<int> CreatedQuerySetHandles { get; } = [];
        public int GpuDeviceCreateQuerySet(int deviceHandle, string type, int count, string label)
        {
            CreatedQuerySetHandles.Add(_nextHandle);
            return _nextHandle++;
        }
        public void GpuQuerySetDestroy(int querySetHandle) { }
        public int GpuDeviceCreateRenderBundleEncoder(int deviceHandle, string descriptorJson) => _nextHandle++;
        public int GpuRbeFinish(int rbeHandle, string label) => _nextHandle++;

        public int GpuDeviceCreateCommandEncoder(int deviceHandle, string label) => _nextHandle++;
        public int GpuEncoderFinish(int encoderHandle, string label) => _nextHandle++;

        public List<int[]> ReleasedAtReplay { get; } = [];
        public void GpuReplayCommands(ReadOnlySpan<byte> commands)
        {
            ReplayedCommandBatches.Add(commands.ToArray());
            ReleasedAtReplay.Add([.. ReleasedHandles]);
        }
        public void GpuQueueSubmit(int queueHandle, int[] commandBufferHandles) { }
        public void GpuQueueWriteBuffer(int queueHandle, int bufferHandle, double bufferOffset, ReadOnlySpan<byte> data) { }
        public void GpuQueueWriteTexture(int queueHandle, string descriptorJson, ReadOnlySpan<byte> data) { }
        public Task GpuQueueOnSubmittedWorkDoneAsync(int queueHandle) => Task.CompletedTask;

        public HashSet<string> AttachedCanvases { get; } = new(StringComparer.Ordinal);
        public HashSet<string> AttachedInputs { get; } = new(StringComparer.Ordinal);
        public BrowserCanvasMetrics CanvasAttach(string windowId, string selectorOrId, bool syncDpr)
        {
            AttachedCanvases.Add(windowId);
            return CanvasMetrics;
        }
        public BrowserCanvasMetrics CanvasGetMetrics(string windowId)
        {
            CanvasGetMetricsCalls++;
            return CanvasMetrics;
        }
        public void CanvasSetResizeCallback(string windowId, Action<BrowserCanvasMetrics>? onResize)
        {
            if (onResize is null) _resizeCallbacks.Remove(windowId);
            else _resizeCallbacks[windowId] = onResize;
        }
        public void CanvasSetSize(string windowId, int width, int height) =>
            CanvasMetrics = CanvasMetrics with { Width = (uint)width, Height = (uint)height };
        public void CanvasDetach(string windowId)
        {
            AttachedCanvases.Remove(windowId);
            _resizeCallbacks.Remove(windowId);
        }
        public List<int> PresentedContexts { get; } = [];
        public Action? OnRequestFrame { get; set; }
        public List<int> ConfiguredCanvasDevices { get; } = [];
        public void GpuCanvasConfigure(int contextHandle, string descriptorJson) =>
            ConfiguredCanvasDevices.Add(JsonNode.Parse(descriptorJson)!["device"]!.GetValue<int>());
        public void GpuCanvasUnconfigure(int contextHandle) { }
        public void GpuCanvasPresent(int contextHandle) => PresentedContexts.Add(contextHandle);
        public string GpuCanvasGetCurrentTexture(int contextHandle) =>
            $$"""{"handle":{{_nextHandle++}},"width":800,"height":600,"format":"bgra8unorm","usage":16}""";

        private readonly Dictionary<string, Action> _inputReadyCallbacks = new(StringComparer.Ordinal);
        public int InputReadyRegistrations { get; private set; }
        public void TriggerInputReady(string windowId)
        {
            if (_inputReadyCallbacks.TryGetValue(windowId, out var cb)) cb();
        }
        public void InputAttach(string windowId, string selectorOrId) => AttachedInputs.Add(windowId);
        public void InputDetach(string windowId)
        {
            AttachedInputs.Remove(windowId);
            _inputReadyCallbacks.Remove(windowId);
        }
        public void InputSetReadyCallback(string windowId, Action? onReady)
        {
            InputReadyRegistrations++;
            if (onReady is null) _inputReadyCallbacks.Remove(windowId);
            else _inputReadyCallbacks[windowId] = onReady;
        }
        public string InputDrainJson()
        {
            InputDrainJsonCalls++;
            var json = InputEventsJson;
            InputEventsJson = "[]";
            return json;
        }
        public int InputDrainBin(Span<byte> destination)
        {
            if (!UseBinaryInput) return int.MinValue;
            if (InputEventsBin.Length == 0) return 0;
            if (InputEventsBin.Length > destination.Length) return -InputEventsBin.Length;
            InputEventsBin.CopyTo(destination);
            var len = InputEventsBin.Length;
            InputEventsBin = [];
            return len;
        }
        public void InputSetImeState(string windowId, bool active, float x, float y, float width, float height) => LastImeActive = active;
        public void InputSetCursor(string windowId, string cursor) => LastCursor = cursor;
        public void InputSetPointerLock(string windowId, bool locked) => LastPointerLock = locked;
        public string? InputTakeRecentPaste(double maxAgeMs)
        {
            var v = RecentPaste;
            RecentPaste = null;
            return v;
        }
        public Task<string> ClipboardReadTextAsync() => Task.FromResult(ClipboardText);
        public Task ClipboardWriteTextAsync(string text)
        {
            RecentPaste = null;
            ClipboardText = text;
            return Task.CompletedTask;
        }

        public int AudioCreate() => _nextHandle++;
        public string AudioGetState(int audioId) => AudioState;
        public int AudioGetSampleRate(int audioId) => AudioSampleRate;
        public void AudioLoadClip(int audioId, int clipId, ReadOnlySpan<byte> bytes) { }
        public void AudioUnloadClip(int audioId, int clipId) { }
        public void AudioPlayVoice(
            int audioId, int voiceId, int clipId, float gain, float pitch, bool loop, float offset, bool spatial,
            float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
            LastAudioPlay = (clipId, gain, spatial, posY, maxDistance);
        public void AudioUpdateVoice(
            int audioId, int voiceId, float gain, float pitch, bool loop, bool spatial,
            float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
            LastAudioUpdateRefDistance = refDistance;
        public void AudioStopVoice(int audioId, int voiceId) { }
        public void AudioSetListener(
            int audioId,
            float px, float py, float pz,
            float fx, float fy, float fz,
            float ux, float uy, float uz,
            float gain) => LastAudioListenerGain = gain;
        public void AudioResume(int audioId) { }
        public void AudioDispose(int audioId) { }

        // Rejected promises: localStorage failures arrive asynchronously, as they do when a worker forwards them.
        public Task<string?> StorageGetAsync(string key) =>
            ThrowOnStorage ? Task.FromException<string?>(new InvalidOperationException("SecurityError")) : Task.FromResult(Store.GetValueOrDefault(key));
        public Task<bool> StorageTryReplaceAsync(string key, string? expected, string value, string? backupKey)
        {
            if (Store.GetValueOrDefault(key) != expected) return Task.FromResult(false);
            if (ThrowOnStorage) return Task.FromException<bool>(new InvalidOperationException("QuotaExceededError"));
            if (backupKey is not null && expected is not null) Store[backupKey] = expected;
            Store[key] = value;
            return Task.FromResult(true);
        }

        public Task StorageSetAsync(string key, string value)
        {
            if (ThrowOnStorage) return Task.FromException(new InvalidOperationException("QuotaExceededError"));
            Store[key] = value;
            return Task.CompletedTask;
        }
        public Task StorageRemoveAsync(string key)
        {
            if (ThrowOnStorage) return Task.FromException(new InvalidOperationException("SecurityError"));
            Store.Remove(key);
            return Task.CompletedTask;
        }
        public Task<string> StorageKeysJsonAsync(string prefix)
        {
            if (ThrowOnStorage) return Task.FromException<string>(new InvalidOperationException("SecurityError"));
            return Task.FromResult(JsonUtil.ToCompactJson(JsonUtil.StringArray(
                Store.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal))));
        }

        public bool SupportRange { get; set; }
        public List<(string Url, long Start, long End)> RecordedRanges { get; } = [];

        public Task<BrowserFetchResult> FetchAsync(string url, bool noStore, CancellationToken cancellationToken = default)
        {
            LastFetchNoStore = noStore;
            return Task.FromResult(HttpResponses.TryGetValue(url, out var r)
                ? r
                : new BrowserFetchResult(404, "Not Found", "text/plain", []));
        }

        public Task<BrowserFetchResult> FetchRangeAsync(
            string url,
            long start,
            long endInclusive,
            bool noStore = false,
            CancellationToken cancellationToken = default)
        {
            LastFetchNoStore = noStore;
            if (!SupportRange)
                return FetchAsync(url, noStore, cancellationToken);
            RecordedRanges.Add((url, start, endInclusive));
            if (!HttpResponses.TryGetValue(url, out var r))
                return Task.FromResult(new BrowserFetchResult(404, "Not Found", "text/plain", []));
            if (r.Status != 200 || start < 0 || endInclusive < start || start >= r.Bytes.Length)
                return Task.FromResult(new BrowserFetchResult(416, "Range Not Satisfiable", "text/plain", []));
            var clampedEnd = Math.Min(endInclusive, r.Bytes.LongLength - 1);
            var len = (int)(clampedEnd - start + 1);
            var slice = r.Bytes.AsSpan((int)start, len).ToArray();
            return Task.FromResult(new BrowserFetchResult(206, "Partial Content", r.ContentType, slice));
        }

        private int _nextFace;
        public Task<BrowserTextInitResult> TextInitAsync(string wasmUrl) =>
            Task.FromResult(new BrowserTextInitResult("freetype 2.15.0; harfbuzz 15.1.0", "deadbeef"));
        public Task<BrowserTextInitResult> TextInitBytesAsync(byte[] wasmBytes) =>
            Task.FromResult(new BrowserTextInitResult("freetype 2.15.0; harfbuzz 15.1.0", "deadbeef"));
        public int TextLoadFace(ReadOnlySpan<byte> bytes, int index, int hinting) => _nextFace++;
        public int TextGetInstance(int face, float wght, float opsz) => face;
        public int[] TextShape(int inst, ReadOnlySpan<char> text, string features, int script, string lang)
        {
            if (TrapOnceOnShape)
            {
                TrapOnceOnShape = false;
                throw new InvalidOperationException("ICICLE_WASM_TRAP:trapped once");
            }
            if (ThrowTextTrap) throw new InvalidOperationException("ICICLE_WASM_TRAP:unreachable");
            return [11, 0, 600, 1, -2, 12, 1, 620, 0, 0];
        }
        public int TextGlyphFor(int inst, int codePoint) => codePoint == 0 ? 0 : 11;
        public int TextScriptFor(int codePoint) => 0x4C61746E;
        public int[] TextMetrics(int inst) => [2048, 1984, -494, 0, 1118, 1490];
        public byte[] TextRasterize(int inst, int glyphId, int size26_6, int bin)
        {
            var buf = new byte[20];
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), 2);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 2);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), 12);
            buf[16] = 10;
            buf[17] = 20;
            buf[18] = 30;
            buf[19] = 40;
            return buf;
        }
        public int TextProbeFace(ReadOnlySpan<byte> bytes, int index, int hinting, int testCodePoint) => ProbeVerdictCode;
        public void TextRebuild(bool replay) => TextRebuildCalls.Add(replay);

        public int RelayConnect(string url, Action<string> onMessage, Action<string> onState)
        {
            _relayOnMessage = onMessage;
            _relayOnState = onState;
            return 1;
        }
        public bool RelaySend(int relayId, string json)
        {
            RelaySent.Add(json);
            return true;
        }
        public void RelayClose(int relayId) { }
    }
}
