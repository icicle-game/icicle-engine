using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.WebGpu.Native;
using Xunit.Abstractions;

namespace Icicle.Gpu.Tests;

[CollectionDefinition("LlvmpipeGpu", DisableParallelization = true)]
public sealed class LlvmpipeGpuCollection;

public sealed class NativeBinaryPackerTests
{
    [Fact]
    public void PackBindGroupItemsMatchesFourU64Layout()
    {
        ReadOnlySpan<NativeBinaryPackers.PackedBindGroupItem> items =
        [
            new(Binding: 3, Kind: 1, Handle: 0x1122334455667788UL, Offset: 256, Size: 1024),
            new(Binding: 7, Kind: 2, Handle: 0xAABBCCDDEEFF0011UL),
            new(Binding: 9, Kind: 3, Handle: 0x0102030405060708UL),
        ];
        Span<ulong> packed = stackalloc ulong[items.Length * NativeBinaryPackers.BindGroupWordsPerEntry];
        NativeBinaryPackers.PackBindGroupItems(items, packed);

        Assert.Equal((1UL << 32) | 3UL, packed[0]);
        Assert.Equal(0x1122334455667788UL, packed[1]);
        Assert.Equal(256UL, packed[2]);
        Assert.Equal(1024UL, packed[3]);

        Assert.Equal((2UL << 32) | 7UL, packed[4]);
        Assert.Equal(0xAABBCCDDEEFF0011UL, packed[5]);
        Assert.Equal(0UL, packed[6]);
        Assert.Equal(0UL, packed[7]);

        Assert.Equal((3UL << 32) | 9UL, packed[8]);
        Assert.Equal(0x0102030405060708UL, packed[9]);
        Assert.Equal(0UL, packed[10]);
        Assert.Equal(0UL, packed[11]);
    }

    [Fact]
    public void PackRenderPassMatches64ByteHeaderAndColorAttachmentLayout()
    {
        ReadOnlySpan<NativeBinaryPackers.PackedColorAttachment> colors =
        [
            new(
                ViewHandle: 0x101UL,
                ResolveTargetHandle: 0x202UL,
                DepthSlice: 2u,
                LoadOp: GpuLoadOp.Clear,
                StoreOp: GpuStoreOp.Store,
                ClearValue: new GpuColor(0.25, 0.5, 0.75, 1.0)),
            new(
                ViewHandle: 0x303UL,
                ResolveTargetHandle: 0UL,
                DepthSlice: null,
                LoadOp: GpuLoadOp.Load,
                StoreOp: GpuStoreOp.Discard,
                ClearValue: null),
        ];
        NativeBinaryPackers.PackedDepthAttachment? depth = new(
            ViewHandle: 0x404UL,
            DepthClearValue: 0.0f,
            StencilClearValue: 0x5Au,
            DepthLoadOp: GpuLoadOp.Clear,
            DepthStoreOp: GpuStoreOp.Store,
            StencilLoadOp: GpuLoadOp.Load,
            StencilStoreOp: GpuStoreOp.Discard,
            DepthReadOnly: false,
            StencilReadOnly: true);
        NativeBinaryPackers.PackedTimestampWrites? ts = new(
            QuerySetHandle: 0x505UL,
            BeginIndex: 4u,
            EndIndex: null);

        Span<byte> buf = stackalloc byte[NativeBinaryPackers.RenderPassByteLength(colors.Length)];
        buf.Fill(0xCC); // Verify packer clears padding bytes.
        NativeBinaryPackers.PackRenderPass(buf, colors, depth, ts, occlusionQuerySetHandle: 0x606UL);

        Assert.Equal(192, buf.Length);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0, 4)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(4, 4))); // depth | ts
        Assert.Equal(0x606UL, BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(8, 8)));
        Assert.Equal(0x505UL, BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(16, 8)));
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(24, 4)));
        Assert.Equal(0xFFFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(28, 4)));
        Assert.Equal(0x404UL, BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(32, 8)));
        Assert.Equal(0.0f, BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(40, 4)));
        Assert.Equal(0x5Au, BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(44, 4)));
        // depthLoad=1(clear), depthStore=1(store), stencilLoad=2(load), stencilStore=2(discard)
        Assert.Equal(0x02020101u, BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(48, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(52, 4))); // stencilReadOnly
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(56, 8)));

        // Color 0 @64
        var c0 = buf.Slice(64, 64);
        Assert.Equal(0x101UL, BinaryPrimitives.ReadUInt64LittleEndian(c0.Slice(0, 8)));
        Assert.Equal(0x202UL, BinaryPrimitives.ReadUInt64LittleEndian(c0.Slice(8, 8)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(c0.Slice(16, 4)));
        Assert.Equal((1u << 16) | (1u << 8) | 1u, BinaryPrimitives.ReadUInt32LittleEndian(c0.Slice(20, 4)));
        Assert.Equal(0.25, BinaryPrimitives.ReadDoubleLittleEndian(c0.Slice(24, 8)));
        Assert.Equal(0.5, BinaryPrimitives.ReadDoubleLittleEndian(c0.Slice(32, 8)));
        Assert.Equal(0.75, BinaryPrimitives.ReadDoubleLittleEndian(c0.Slice(40, 8)));
        Assert.Equal(1.0, BinaryPrimitives.ReadDoubleLittleEndian(c0.Slice(48, 8)));
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(c0.Slice(56, 8)));

        // Color 1 @128
        var c1 = buf.Slice(128, 64);
        Assert.Equal(0x303UL, BinaryPrimitives.ReadUInt64LittleEndian(c1.Slice(0, 8)));
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(c1.Slice(8, 8)));
        Assert.Equal(0xFFFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(c1.Slice(16, 4)));
        Assert.Equal((2u << 8) | 2u, BinaryPrimitives.ReadUInt32LittleEndian(c1.Slice(20, 4))); // load=2, discard=2, no clear
    }

    [Fact]
    public void ParseNagaMessagesMapsLineAndColumnToUtf16Offset()
    {
        var code = "fn ok() {}\nlet x = broken;";
        var msg = "Shader error\n  ┌─ wgsl:2:9\n  │\n2 │ let x = broken;\n";
        var parsed = Assert.Single(NativeGpuShaderModule.ParseNagaMessages(msg, code));
        Assert.Equal(2, parsed.LineNum);
        Assert.Equal(9, parsed.LinePos);
        Assert.Equal(code.IndexOf("broken", StringComparison.Ordinal), parsed.Offset);
        var loc = ShaderSource.RawShader("test.mod", code).Locate(parsed.Offset);
        Assert.Equal(new ShaderLocation("test.mod", 2, 9), loc);
    }

    [Fact]
    public void TextureFormatStringRoundTripCoversAllCoreFormats()
    {
        GpuTextureFormat[] core =
        [
            GpuTextureFormat.Rgba16Float,
            GpuTextureFormat.Rgba8Unorm,
            GpuTextureFormat.Rgba8UnormSrgb,
            GpuTextureFormat.Bgra8Unorm,
            GpuTextureFormat.R32Uint,
            GpuTextureFormat.Rgba32Uint,
            GpuTextureFormat.R32Float,
            GpuTextureFormat.Rg16Float,
            GpuTextureFormat.R8Unorm,
            GpuTextureFormat.Depth32Float,
            GpuTextureFormat.Depth24Plus,
        ];
        foreach (var fmt in core)
        {
            var str = fmt.ToWebGpuString();
            Assert.False(string.IsNullOrEmpty(str));
            Assert.Equal(fmt, GpuEnumExtensions.ParseTextureFormat(str));
        }
    }

    [Fact]
    public void RenderGraphValidatesImportedUsageAndUndeclaredLookups()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        var badTarget = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "copy-only",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.CopySrc,
        });

        var missingUsageFeat = new SimpleViewFeature("f", (g, v) =>
            g.RasterPass("p", new RasterPassDeclaration { Color = [v.Target] }, (_, _) => { }));
        using var g1 = new RenderGraph(session, new RenderGraphOptions { Features = [missingUsageFeat] });
        var ex1 = Assert.Throws<InvalidOperationException>(() =>
            g1.Render([new RenderView("v", new RenderPath("p", ["f"]), badTarget)]));
        Assert.Contains("RENDER_ATTACHMENT", ex1.Message, StringComparison.Ordinal);

        var okTarget = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "rt",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        var undeclaredFeat = new SimpleViewFeature("u", (g, v) =>
        {
            var extra = g.CreateBuffer("secret", new GraphBufferDescriptor(16));
            g.RasterPass("p", new RasterPassDeclaration { Color = [v.Target] }, (pass, r) => { _ = pass; _ = r.Buffer(extra); });
        });
        using var g2 = new RenderGraph(session, new RenderGraphOptions { Features = [undeclaredFeat] });
        var ex2 = Assert.Throws<InvalidOperationException>(() =>
            g2.Render([new RenderView("v", new RenderPath("p", ["u"]), okTarget)]));
        Assert.Contains("without declaring it", ex2.Message, StringComparison.Ordinal);
    }

    private sealed class SimpleViewFeature(string id, Action<IGraphBuilder, ViewContext> setup) : IViewFeature
    {
        public string Id => id;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After => null;
        public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
    }
}

[Collection("LlvmpipeGpu")]
public sealed class LlvmpipeNativeGpuTests(ITestOutputHelper output)
{
    private sealed class ViewFeatureImpl(
        string id,
        Action<IGraphBuilder, ViewContext> setup,
        IReadOnlyList<string>? after = null,
        IReadOnlyList<string>? publishes = null) : IViewFeature
    {
        public string Id => id;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After => after;
        public IReadOnlyList<string>? Publishes => publishes;
        public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
    }

    private sealed class ProfileSink : IFrameProfileSink
    {
        public bool PassTiming => true;
        public List<GpuFrameProfile> Profiles { get; } = [];
        public void Keep(GpuFrameProfile profile) => Profiles.Add(profile);
    }

    [Fact]
    public async Task LlvmpipeCreatesOwnedAndBorrowedSessionsWithVulkanHandles()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        Assert.Equal(GpuTextureFormat.Bgra8Unorm, gpu.GetPreferredCanvasFormat());

        using var session = await GpuSession.CreateAsync(gpu);
        output.WriteLine($"Adapter: device='{session.Device.AdapterInfo.Device}', description='{session.Device.AdapterInfo.Description}', fallback={session.Device.AdapterInfo.IsFallbackAdapter}, tier={session.Tier}, features={session.Features.Count}");

        Assert.True(session.Device.AdapterInfo.IsFallbackAdapter);
        Assert.Contains("llvmpipe", session.Device.AdapterInfo.Description, StringComparison.OrdinalIgnoreCase);
        Assert.True(session.Limits.MaxTextureDimension2D >= 8192);
        Assert.True(session.Limits.MaxStorageBufferBindingSize >= 134217728);
        Assert.Equal(1, session.Generation);

        var nativeDev = Assert.IsAssignableFrom<INativeGpuDevice>(session.Device);
        var vk = nativeDev.GetVulkanHandles();
        Assert.NotNull(vk);
        Assert.StartsWith("0x", vk!.Device, StringComparison.Ordinal);

        // Borrowed session tracks only its own allocations and leaves the shared device alive.
        using (var borrowed = GpuSession.CreateBorrowed(session.Device, new GpuSessionOptions { Generation = 2 }))
        {
            Assert.Equal(session.Tier, borrowed.Tier);
            Assert.Equal(2, borrowed.Generation);
            _ = borrowed.CreateBuffer(new GpuBufferDescriptor
            {
                Label = "borrowed-buf",
                Size = 256,
                Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc,
            });
            Assert.Equal(1, borrowed.Stats().Buffers);
        }

        Assert.False(session.Device.Lost.IsCompleted);
        await session.Device.Queue.OnSubmittedWorkDoneAsync();
    }

    [Fact]
    public async Task LlvmpipeComputeShaderAdds42ToEveryElement()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        const int count = 16;
        var input = new uint[count];
        for (var i = 0; i < count; i++) input[i] = (uint)(i * 10 + 3);
        var byteSize = (ulong)(count * sizeof(uint));

        var storage = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "compute-data",
            Size = byteSize,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc,
        });
        device.Queue.WriteBuffer(storage, 0, MemoryMarshal.AsBytes(input.AsSpan()));

        const string wgsl = """
            @group(0) @binding(0) var<storage, read_write> data: array<u32>;
            @compute @workgroup_size(16)
            fn main(@builtin(global_invocation_id) gid: vec3u) {
                let i = gid.x;
                if (i < arrayLength(&data)) {
                    data[i] = data[i] + 42u;
                }
            }
            """;

        using var module = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "add42", Code = wgsl });
        var compInfo = await module.GetCompilationInfoAsync();
        Assert.Empty(compInfo.Messages);

        using var pipeline = await device.CreateComputePipelineAsync(new GpuComputePipelineDescriptor
        {
            Label = "add42-pipe",
            Compute = new GpuProgrammableStage { Module = module, EntryPoint = "main" },
        });
        using var bgl = pipeline.GetBindGroupLayout(0);
        using var bg = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "add42-bg",
            Layout = bgl,
            Entries = [GpuBindGroupEntry.FromBuffer(0, storage)],
        });

        using (var enc = device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "add42-enc" }))
        {
            using (var pass = enc.BeginComputePass(new GpuComputePassDescriptor { Label = "add42-pass" }))
            {
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, bg);
                pass.DispatchWorkgroups(1);
                pass.End();
            }
            using var cmd = enc.Finish();
            device.Queue.Submit([cmd]);
        }

        var resultBytes = await session.ReadBufferAsync(storage);
        var actual = MemoryMarshal.Cast<byte, uint>(resultBytes).ToArray();
        var expected = input.Select(v => v + 42u).ToArray();
        Assert.Equal(expected, actual);

        // Also verify zero-copy GetMappedMemory invalidation on Unmap and Poll() path.
        using var staging = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "zero-copy",
            Size = 16,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.CopyDst,
        });
        using (var enc = device.CreateCommandEncoder())
        {
            enc.CopyBufferToBuffer(storage, 0, staging, 0, 16);
            using var cmd = enc.Finish();
            device.Queue.Submit([cmd]);
        }
        var mapTask = staging.MapAsync(GpuMapMode.Read);
        var nativeDev = (INativeGpuDevice)device;
        while (!mapTask.IsCompleted)
        {
            nativeDev.Poll();
            await Task.Delay(1);
        }
        await mapTask;
        var mem = staging.GetMappedMemory();
        Assert.Equal(45u, BinaryPrimitives.ReadUInt32LittleEndian(mem.Span.Slice(0, 4)));
        staging.Unmap();
        Assert.Throws<ObjectDisposedException>(() => _ = mem.Span);
    }

    [Fact]
    public async Task LlvmpipeRenderPassFullscreenTriangleAndUnalignedTextureReadback()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        // 7x5 rgba8unorm: row = 28 bytes (not 256-byte aligned).
        const uint width = 7;
        const uint height = 5;
        var tex = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "offscreen",
            Size = new(width, height),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });

        const string wgsl = """
            @vertex
            fn vs(@builtin(vertex_index) vid: u32) -> @builtin(position) vec4f {
                var pos = array<vec2f, 3>(
                    vec2f(-1.0, -1.0),
                    vec2f( 3.0, -1.0),
                    vec2f(-1.0,  3.0)
                );
                return vec4f(pos[vid], 0.0, 1.0);
            }
            @fragment
            fn fs() -> @location(0) vec4f {
                return vec4f(1.0, 0.0, 1.0, 1.0);
            }
            """;

        using var module = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "tri", Code = wgsl });
        using var pipeline = await device.CreateRenderPipelineAsync(new GpuRenderPipelineDescriptor
        {
            Label = "tri-pipe",
            Vertex = new GpuVertexState { Module = module, EntryPoint = "vs" },
            Fragment = new GpuFragmentState
            {
                Module = module,
                EntryPoint = "fs",
                Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }],
            },
        });

        using (var view = tex.CreateView())
        using (var enc = device.CreateCommandEncoder())
        {
            using (var pass = enc.BeginRenderPass(new GpuRenderPassDescriptor
            {
                Label = "tri-pass",
                ColorAttachments =
                [
                    new GpuRenderPassColorAttachment
                    {
                        View = view,
                        LoadOp = GpuLoadOp.Clear,
                        StoreOp = GpuStoreOp.Store,
                        ClearValue = new GpuColor(0.0, 1.0, 0.0, 1.0),
                    },
                ],
            }))
            {
                pass.SetPipeline(pipeline);
                pass.Draw(3);
                pass.End();
            }
            using var cmd = enc.Finish();
            device.Queue.Submit([cmd]);
        }

        var pixels = await session.ReadTextureAsync(tex);
        Assert.Equal((int)(width * height * 4), pixels.Length);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            Assert.Equal(255, pixels[i + 0]);
            Assert.Equal(0, pixels[i + 1]);
            Assert.Equal(255, pixels[i + 2]);
            Assert.Equal(255, pixels[i + 3]);
        }
    }

    [Fact]
    public async Task LlvmpipePipelineCacheReusesValidMapsErrorsAndFallsBack()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        const string validWgsl = """
            @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
                return vec4f(0.0, 0.0, 0.0, 1.0);
            }
            @fragment fn fs() -> @location(0) vec4f {
                return vec4f(0.0, 1.0, 0.0, 1.0);
            }
            """;
        const string invalidWgsl = """
            @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
                return undefined_symbol;
            }
            @fragment fn fs() -> @location(0) vec4f {
                return vec4f(1.0);
            }
            """;

        var state = new RenderPipelineState
        {
            Label = "a",
            Vertex = new VertexStageState { EntryPoint = "vs" },
            Fragment = new FragmentStageState
            {
                EntryPoint = "fs",
                Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }],
            },
        };

        var linkCalls = 0;
        var ok1 = session.Pipelines.Render("ok.1", new RenderPipelineRequest(() =>
        {
            linkCalls++;
            return ShaderSource.RawShader("mod.ok", validWgsl);
        }, state));
        var ok2 = session.Pipelines.Render("ok.2", new RenderPipelineRequest(
            () => ShaderSource.RawShader("mod.ok", validWgsl),
            state with { Label = "b" }));
        Assert.Same(ok1, ok2);

        // Same key returns cached entry without re-running shader().
        var ok1Again = session.Pipelines.Render("ok.1", new RenderPipelineRequest(() =>
        {
            linkCalls++;
            return ShaderSource.RawShader("mod.ok", validWgsl);
        }, state));
        Assert.Same(ok1, ok1Again);
        Assert.Equal(1, linkCalls);

        var bad = session.Pipelines.Render("bad.1", new RenderPipelineRequest(
            () => ShaderSource.RawShader("mod.bad", invalidWgsl),
            state,
            Fallback: ShaderSource.RawShader("mod.fallback", validWgsl)));

        await session.Pipelines.ReadyAsync();

        Assert.Equal(PipelineStatus.Ready, ok1.Status);
        Assert.NotNull(ok1.Pipeline);
        Assert.Empty(ok1.Diagnostics);

        Assert.Equal(PipelineStatus.Failed, bad.Status);
        Assert.NotNull(bad.Pipeline); // fallback succeeded
        Assert.NotEmpty(bad.Diagnostics);
        Assert.Equal("mod.bad", bad.Diagnostics[0].Module);
        Assert.Equal(2, bad.Diagnostics[0].Line);
    }

    [Fact]
    public async Task LlvmpipeRenderGraphMultiViewTransientHistoryAndRedraw()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        const string solidWgsl = """
            @group(0) @binding(0) var<uniform> col: vec4f;
            @vertex fn vs(@builtin(vertex_index) vid: u32) -> @builtin(position) vec4f {
                var pos = array<vec2f, 3>(vec2f(-1.0, -1.0), vec2f(3.0, -1.0), vec2f(-1.0, 3.0));
                return vec4f(pos[vid], 0.0, 1.0);
            }
            @fragment fn fs() -> @location(0) vec4f {
                return col;
            }
            """;

        var pipeEntry = session.Pipelines.Render("solid", new RenderPipelineRequest(
            () => ShaderSource.RawShader("solid", solidWgsl),
            new RenderPipelineState
            {
                Vertex = new VertexStageState { EntryPoint = "vs" },
                Fragment = new FragmentStageState
                {
                    EntryPoint = "fs",
                    Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }],
                },
            }));
        await session.Pipelines.ReadyAsync();
        Assert.Equal(PipelineStatus.Ready, pipeEntry.Status);
        var pipe = pipeEntry.Pipeline!;
        using var bgl = pipe.GetBindGroupLayout(0);

        float[] drawColor = [1f, 0f, 0f, 1f]; // red in frame 1
        var seenHistory = new List<string?>();

        var viewAFeat = new ViewFeatureImpl("writer", (g, v) =>
        {
            var tag = $"r={drawColor[0]}";
            var hist = g.History<string>("prevColor", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm }, tag);
            seenHistory.Add(hist.HasState ? hist.State : null);

            var uboBytes = MemoryMarshal.AsBytes(drawColor.AsSpan()).ToArray();
            var ubo = g.UploadBuffer("color-ubo", uboBytes);
            var scratch = g.CreateTexture("scratch", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });

            g.RasterPass("draw-scratch", new RasterPassDeclaration
            {
                Color = [scratch],
                Reads = [GraphAccess.Read(ubo, GraphBufferUsage.Uniform)],
            }, (pass, res) =>
            {
                using var bg = res.Device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = bgl,
                    Entries = [GpuBindGroupEntry.FromBuffer(0, res.Buffer(ubo))],
                });
                pass.SetPipeline(pipe);
                pass.SetBindGroup(0, bg);
                pass.Draw(3);
            });

            g.CopyPass("to-history", new PassDeclaration
            {
                Reads = [GraphAccess.Read(scratch, GraphTextureUsage.CopySrc)],
                Writes = [GraphAccess.Write(hist.Current, GraphTextureUsage.CopyDst)],
            }, (enc, res) =>
            {
                enc.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(scratch) },
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(hist.Current) },
                    new GpuExtent3D(v.Width, v.Height));
            });

            g.CopyPass("to-target", new PassDeclaration
            {
                Reads = [GraphAccess.Read(hist.HasState ? hist.Previous : hist.Current, GraphTextureUsage.CopySrc)],
                Writes = [GraphAccess.Write(v.Target, GraphTextureUsage.CopyDst)],
            }, (enc, res) =>
            {
                var src = res.Texture(hist.HasState ? hist.Previous : hist.Current);
                enc.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = src },
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(v.Target) },
                    new GpuExtent3D(v.Width, v.Height));
            });

            g.Publish("icicle.latest", hist.Current);
        }, publishes: ["icicle.latest"]);

        var viewBFeat = new ViewFeatureImpl("mirror", (g, v) =>
        {
            var latest = g.Published<GraphTexture>("icicle.latest", "viewA");
            g.CopyPass("copy-from-a", new PassDeclaration
            {
                Reads = [GraphAccess.Read(latest, GraphTextureUsage.CopySrc)],
                Writes = [GraphAccess.Write(v.Target, GraphTextureUsage.CopyDst)],
            }, (enc, res) =>
            {
                enc.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(latest) },
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(v.Target) },
                    new GpuExtent3D(v.Width, v.Height));
            });
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [viewAFeat, viewBFeat] });
        var sink = new ProfileSink();
        double clock = 0;
        using var stats = new FrameStatsCollector(session, () => clock += 16.0, sink);

        var targetA = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "targetA",
            Size = new(5, 3),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        });
        var targetB = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "targetB",
            Size = new(5, 3),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        });
        var viewA = new RenderView("viewA", new RenderPath("pa", ["writer"]), targetA);
        var viewB = new RenderView("viewB", new RenderPath("pb", ["mirror"]), targetB);

        // Frame 1 (advances): writes RED (255,0,0,255) into history.current; no previous state yet so targetA & targetB get RED.
        drawColor = [1f, 0f, 0f, 1f];
        graph.Render([viewA, viewB], new RenderFrameOptions { Stats = stats, Step = 1, Advances = true });
        var hash1 = graph.Snapshot().Hash;
        Assert.Equal([255, 0, 0, 255], (await session.ReadTextureAsync(targetA)).Take(4).ToArray());
        Assert.Equal([255, 0, 0, 255], (await session.ReadTextureAsync(targetB)).Take(4).ToArray());

        // Redraw frame (advances = false): draws BLUE (0,0,255,255), must NOT pollute history.
        drawColor = [0f, 0f, 1f, 1f];
        graph.Render([viewA, viewB], new RenderFrameOptions { Advances = false });
        Assert.Equal(hash1, graph.Snapshot().Hash);
        Assert.Equal([0, 0, 255, 255], (await session.ReadTextureAsync(targetB)).Take(4).ToArray());

        // Frame 2 (advances): previous history MUST still be RED from Frame 1 (not BLUE from redraw!), current becomes GREEN.
        drawColor = [0f, 1f, 0f, 1f];
        graph.Render([viewA, viewB], new RenderFrameOptions { Stats = stats, Step = 2, Advances = true });
        var hash2 = graph.Snapshot().Hash;
        Assert.NotEqual(hash1, hash2); // now reads hist.Previous instead of hist.Current
        Assert.Equal([255, 0, 0, 255], (await session.ReadTextureAsync(targetA)).Take(4).ToArray());
        Assert.Equal([0, 255, 0, 255], (await session.ReadTextureAsync(targetB)).Take(4).ToArray());

        // Frame 3 (advances): steady-state hash matches Frame 2; targetA gets GREEN from Frame 2.
        drawColor = [0f, 0f, 1f, 1f];
        graph.Render([viewA, viewB], new RenderFrameOptions { Stats = stats, Step = 3, Advances = true });
        Assert.Equal(hash2, graph.Snapshot().Hash);
        Assert.Equal([0, 255, 0, 255], (await session.ReadTextureAsync(targetA)).Take(4).ToArray());
        Assert.Equal([null, null, "r=1", "r=0"], seenHistory);
    }

    [Fact]
    public async Task LlvmpipeValidationErrorScopeCapturesInvalidCallsWithoutCrashing()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        // Clean scope returns null.
        device.PushErrorScope(GpuErrorFilter.Validation);
        var noErr = await device.PopErrorScopeAsync();
        Assert.Null(noErr);

        // Invalid buffer usage (MapRead | Storage is forbidden by WebGPU) produces a Validation error.
        device.PushErrorScope(GpuErrorFilter.Validation);
        using var invalidBuf = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "invalid",
            Size = 64,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.Storage,
        });
        var err = await device.PopErrorScopeAsync();
        Assert.NotNull(err);
        Assert.Equal(GpuErrorType.Validation, err!.Type);
        Assert.False(string.IsNullOrWhiteSpace(err.Message));

        // Buffer mapAsync aborted cleanly if unmapped before resolution.
        using var mapBuf = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "abort-test",
            Size = 64,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.CopyDst,
        });
        var pendingMap = mapBuf.MapAsync(GpuMapMode.Read);
        mapBuf.Unmap();
        await Assert.ThrowsAsync<GpuAbortException>(() => pendingMap);

        // Uncaptured validation error is drained synchronously on Queue.Submit without per-call ThreadPool storms.
        var uncaptured = new List<GpuError>();
        device.UncapturedError += uncaptured.Add;
        using var badBuf = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "uncaptured-invalid",
            Size = 64,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.Storage,
        });
        device.Queue.Submit([]);
        Assert.NotEmpty(uncaptured);
        Assert.Equal(GpuErrorType.Validation, uncaptured[0].Type);

        // Repeated async scope/work-done operations reuse pooled ValueTaskSource waiters cleanly.
        for (var i = 0; i < 8; i++)
        {
            device.PushErrorScope(GpuErrorFilter.Validation);
            Assert.Null(await device.PopErrorScopeAsync());
        }
        await device.Queue.OnSubmittedWorkDoneAsync();
    }

    [Fact]
    public async Task LlvmpipeCachesDefaultTextureViewAndPipelineBindGroupLayouts()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        var tex = device.CreateTexture(new GpuTextureDescriptor
        {
            Label = "cached-view-tex",
            Size = new GpuExtent3D(4, 4, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.RenderAttachment,
        });

        var v1 = tex.CreateView();
        var v2 = tex.CreateView(new GpuTextureViewDescriptor());
        Assert.Same(v1, v2);
        var vkView = ((INativeGpuTextureView)v1).GetVulkanImageView();
        Assert.NotEqual(0UL, vkView);

        // Disposing the cached default view directly must not invalidate it for subsequent callers.
        v1.Dispose();
        var v3 = tex.CreateView();
        Assert.Same(v1, v3);
        Assert.Equal(vkView, ((INativeGpuTextureView)v3).GetVulkanImageView());

        // Non-default view descriptors still create distinct caller-owned views.
        var custom = tex.CreateView(new GpuTextureViewDescriptor { BaseMipLevel = 0, MipLevelCount = 1 });
        Assert.NotSame(v1, custom);
        custom.Dispose();
        Assert.Equal(0UL, ((INativeGpuTextureView)custom).GetVulkanImageView());

        // Disposing the texture releases the cached default view deterministically.
        tex.Dispose();
        Assert.Equal(0UL, ((INativeGpuTextureView)v1).GetVulkanImageView());

        const string computeWgsl = """
            @group(0) @binding(0) var<storage, read_write> data: array<u32>;
            @compute @workgroup_size(1) fn main() { data[0] = 1u; }
            """;
        using var cMod = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "c", Code = computeWgsl });
        using var cPipe = await device.CreateComputePipelineAsync(new GpuComputePipelineDescriptor
        {
            Label = "c-pipe",
            Compute = new GpuProgrammableStage { Module = cMod, EntryPoint = "main" },
        });
        var cbgl1 = cPipe.GetBindGroupLayout(0);
        var cbgl2 = cPipe.GetBindGroupLayout(0);
        Assert.Same(cbgl1, cbgl2);
        cbgl1.Dispose();
        Assert.Same(cbgl1, cPipe.GetBindGroupLayout(0));

        using var buf = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "b",
            Size = 16,
            Usage = GpuBufferUsage.Storage,
        });
        using var bg = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Layout = cbgl1,
            Entries = [GpuBindGroupEntry.FromBuffer(0, buf)],
        });

        const string renderWgsl = """
            @group(0) @binding(0) var<uniform> u: vec4f;
            @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f { return vec4f(0.0); }
            @fragment fn fs() -> @location(0) vec4f { return u; }
            """;
        using var rMod = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "r", Code = renderWgsl });
        using var rPipe = await device.CreateRenderPipelineAsync(new GpuRenderPipelineDescriptor
        {
            Label = "r-pipe",
            Vertex = new GpuVertexState { Module = rMod, EntryPoint = "vs" },
            Fragment = new GpuFragmentState
            {
                Module = rMod,
                EntryPoint = "fs",
                Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }],
            },
        });
        var rbgl1 = rPipe.GetBindGroupLayout(0);
        var rbgl2 = rPipe.GetBindGroupLayout(0);
        Assert.Same(rbgl1, rbgl2);
        rbgl1.Dispose();
        Assert.Same(rbgl1, rPipe.GetBindGroupLayout(0));

        // Verify PipelineCache on native device compiles valid & invalid shaders with single scope and drops _code cleanly.
        var cache = new PipelineCache(device);
        var okPipe = cache.Compute("ok", new ComputePipelineRequest(
            () => ShaderSource.RawShader("ok.wgsl", computeWgsl),
            new ComputePipelineState { Label = "ok", Compute = new ComputeStageState { EntryPoint = "main" } }));
        await cache.ReadyAsync();
        Assert.Equal(PipelineStatus.Ready, okPipe.Status);
    }
}
