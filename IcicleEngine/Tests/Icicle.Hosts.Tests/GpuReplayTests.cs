using Icicle.Gpu;
using Icicle.Host.Browser;

namespace Icicle.Hosts.Tests;

/// <summary>
/// What a caller records reaches WebGPU through the command stream and the shipped <c>icicle-browser.js</c>. The expected
/// lines are the calls as a page would write them, as <c>RecordingGpu.mjs</c> explains.
/// </summary>
public sealed class GpuReplayTests(GpuReplayTests.Node node) : IClassFixture<GpuReplayTests.Node>
{
    public sealed class Node : IDisposable
    {
        internal NodeBridge Bridge { get; } = new();
        public void Dispose() => Bridge.Dispose();
    }

    /// <summary>A device with one object for every role a command can give one, each labelled with its role.</summary>
    private sealed class Stage(NodeBridge bridge, IGpuDevice device) : IDisposable
    {
        public static async Task<Stage> OpenAsync(NodeBridge bridge)
        {
            bridge.Page("gpu.reset()");
            using var adapter = await new BrowserWebGpu(bridge).RequestAdapterAsync();
            var stage = new Stage(bridge, await adapter!.RequestDeviceAsync());
            stage.Encoder = stage.NewEncoder("encoder");
            return stage;
        }

        public IGpuCommandEncoder Encoder { get; private set; } = null!;
        public IGpuCommandEncoder NewEncoder(string label)
        {
            var encoder = device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = label });
            TakeCalls();
            return encoder;
        }

        public string[] TakeCalls() => [.. bridge.Page("return gpu.calls.splice(0)")!.AsArray().Select(static call => (string)call!)];

        private readonly IGpuShaderModule _shader = device.CreateShaderModule(new GpuShaderModuleDescriptor { Code = "fn main() {}" });
        private readonly IGpuBindGroupLayout _layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor { Entries = [] });

        public IGpuBuffer Vertices { get; } = Buffer(device, "vertices", GpuBufferUsage.Vertex);
        public IGpuBuffer Indices { get; } = Buffer(device, "indices", GpuBufferUsage.Index);
        public IGpuBuffer Arguments { get; } = Buffer(device, "arguments", GpuBufferUsage.Indirect);
        public IGpuBuffer DrawCount { get; } = Buffer(device, "drawCount", GpuBufferUsage.Indirect);
        public IGpuBuffer Source { get; } = Buffer(device, "source", GpuBufferUsage.CopySrc);
        public IGpuBuffer Target { get; } = Buffer(device, "target", GpuBufferUsage.CopyDst | GpuBufferUsage.QueryResolve);
        public IGpuTexture Image { get; } = Texture(device, "image");
        public IGpuTexture Atlas { get; } = Texture(device, "atlas");
        public IGpuTextureView Color { get; } = View(device, "color");
        public IGpuTextureView Resolved { get; } = View(device, "resolved");
        public IGpuTextureView Depth { get; } = View(device, "depth");
        public IGpuQuerySet Visible { get; } = device.CreateQuerySet(new GpuQuerySetDescriptor { Label = "visible", Type = GpuQueryType.Occlusion, Count = 4 });
        public IGpuQuerySet Times { get; } = device.CreateQuerySet(new GpuQuerySetDescriptor { Label = "times", Type = GpuQueryType.Timestamp, Count = 4 });

        public IGpuRenderPipeline Pipeline => field ??= device.CreateRenderPipeline(new GpuRenderPipelineDescriptor { Label = "pipeline", Vertex = new GpuVertexState { Module = _shader } });
        public IGpuComputePipeline Kernel => field ??= device.CreateComputePipeline(new GpuComputePipelineDescriptor { Label = "kernel", Compute = new GpuProgrammableStage { Module = _shader } });
        public IGpuBindGroup Group => field ??= NewGroup("group");
        public IGpuBindGroup NewGroup(string label) => device.CreateBindGroup(new GpuBindGroupDescriptor { Label = label, Layout = _layout, Entries = [] });
        public IGpuRenderBundleEncoder BundleEncoder(string label) => device.CreateRenderBundleEncoder(new GpuRenderBundleEncoderDescriptor { Label = label, ColorFormats = [GpuTextureFormat.Rgba8Unorm] });

        public GpuRenderPassDescriptor Pass => new()
        {
            Label = "pass",
            ColorAttachments = [new GpuRenderPassColorAttachment { View = Color, LoadOp = GpuLoadOp.Clear, StoreOp = GpuStoreOp.Store }],
        };

        private static IGpuBuffer Buffer(IGpuDevice device, string label, GpuBufferUsage usage) =>
            device.CreateBuffer(new GpuBufferDescriptor { Label = label, Size = 1024, Usage = usage });

        private static IGpuTexture Texture(IGpuDevice device, string label) => device.CreateTexture(new GpuTextureDescriptor
        {
            Label = label,
            Size = new GpuExtent3D(64, 64),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst,
        });

        private static IGpuTextureView View(IGpuDevice device, string label) =>
            Texture(device, $"{label}Texture").CreateView(new GpuTextureViewDescriptor { Label = label });

        public void Dispose()
        {
            Encoder.Dispose();
            device.Dispose();
        }
    }

    private sealed record Replay(Action<Stage> Record, params string[] Calls);

    private const string BeginPass = """encoder.beginRenderPass({label: "pass", colorAttachments: [{view: color, loadOp: "clear", storeOp: "store"}]})""";

    private static Replay RenderPass(Action<Stage, IGpuRenderPassEncoder> record, params string[] calls) => new(
        stage =>
        {
            var pass = stage.Encoder.BeginRenderPass(stage.Pass);
            record(stage, pass);
            pass.End();
        },
        [BeginPass, .. calls, "pass.end()"]);

    private static Replay ComputePass(Action<Stage, IGpuComputePassEncoder> record, params string[] calls) => new(
        stage =>
        {
            var pass = stage.Encoder.BeginComputePass(new GpuComputePassDescriptor { Label = "cull" });
            record(stage, pass);
            pass.End();
        },
        ["""encoder.beginComputePass({label: "cull"})""", .. calls, "cull.end()"]);

    private static readonly Replay OcclusionQuery = RenderPass(
        static (_, pass) =>
        {
            pass.BeginOcclusionQuery(2);
            pass.EndOcclusionQuery();
        },
        "pass.beginOcclusionQuery(2)",
        "pass.endOcclusionQuery()");

    private static readonly Replay DebugGroup = new(
        static stage =>
        {
            stage.Encoder.PushDebugGroup("第 1 帧");
            stage.Encoder.InsertDebugMarker("here");
            stage.Encoder.PopDebugGroup();
        },
        """encoder.pushDebugGroup("第 1 帧")""",
        """encoder.insertDebugMarker("here")""",
        "encoder.popDebugGroup()");

    private static readonly Dictionary<BrowserGpuOpcode, Replay> Replays = new()
    {
        [BrowserGpuOpcode.BeginRenderPass] = new(
            static stage =>
            {
                stage.Encoder.BeginRenderPass(new GpuRenderPassDescriptor
                {
                    Label = "main \"pass\"",
                    ColorAttachments =
                    [
                        new GpuRenderPassColorAttachment { ClearValue = new GpuColor(1, 1, 1, 1) },
                        new GpuRenderPassColorAttachment
                        {
                            View = stage.Color,
                            ResolveTarget = stage.Resolved,
                            DepthSlice = 2,
                            LoadOp = GpuLoadOp.Clear,
                            StoreOp = GpuStoreOp.Discard,
                            ClearValue = new GpuColor(0.25, 0.1, 0.75, 1),
                        },
                        new GpuRenderPassColorAttachment { View = stage.Resolved, LoadOp = GpuLoadOp.Load, StoreOp = GpuStoreOp.Store },
                    ],
                    DepthStencilAttachment = new GpuRenderPassDepthStencilAttachment
                    {
                        View = stage.Depth,
                        DepthClearValue = 0.1f,
                        DepthLoadOp = GpuLoadOp.Clear,
                        DepthStoreOp = GpuStoreOp.Store,
                        StencilClearValue = 3,
                        StencilReadOnly = true,
                    },
                    OcclusionQuerySet = stage.Visible,
                    TimestampWrites = new GpuPassTimestampWrites(stage.Times, BeginningOfPassWriteIndex: 0),
                });
                stage.Encoder.BeginRenderPass(new GpuRenderPassDescriptor
                {
                    ColorAttachments = [],
                    DepthStencilAttachment = new GpuRenderPassDepthStencilAttachment
                    {
                        View = stage.Depth,
                        DepthReadOnly = true,
                        StencilLoadOp = GpuLoadOp.Load,
                        StencilStoreOp = GpuStoreOp.Discard,
                    },
                    TimestampWrites = new GpuPassTimestampWrites(stage.Times, EndOfPassWriteIndex: 3),
                });
            },
            """encoder.beginRenderPass({label: "main \"pass\"", """ +
            """colorAttachments: [null, """ +
            """{view: color, depthSlice: 2, resolveTarget: resolved, clearValue: {r: 0.25, g: 0.1, b: 0.75, a: 1}, loadOp: "clear", storeOp: "discard"}, """ +
            """{view: resolved, loadOp: "load", storeOp: "store"}], """ +
            """depthStencilAttachment: {view: depth, depthClearValue: 0.10000000149011612, depthLoadOp: "clear", depthStoreOp: "store", stencilClearValue: 3, stencilReadOnly: true}, """ +
            """occlusionQuerySet: visible, timestampWrites: {querySet: times, beginningOfPassWriteIndex: 0}})""",
            """encoder.beginRenderPass({colorAttachments: [], """ +
            """depthStencilAttachment: {view: depth, depthReadOnly: true, stencilLoadOp: "load", stencilStoreOp: "discard"}, """ +
            """timestampWrites: {querySet: times, endOfPassWriteIndex: 3}})"""),
        [BrowserGpuOpcode.BeginComputePass] = new(
            static stage =>
            {
                stage.Encoder.BeginComputePass(new GpuComputePassDescriptor
                {
                    Label = "cull",
                    TimestampWrites = new GpuPassTimestampWrites(stage.Times, EndOfPassWriteIndex: 1),
                });
                stage.Encoder.BeginComputePass(new GpuComputePassDescriptor { TimestampWrites = new GpuPassTimestampWrites(stage.Times, 2, 3) });
                stage.Encoder.BeginComputePass();
            },
            """encoder.beginComputePass({label: "cull", timestampWrites: {querySet: times, endOfPassWriteIndex: 1}})""",
            "encoder.beginComputePass({timestampWrites: {querySet: times, beginningOfPassWriteIndex: 2, endOfPassWriteIndex: 3}})",
            "encoder.beginComputePass()"),
        [BrowserGpuOpcode.SetPipeline] = new(
            static stage =>
            {
                var render = stage.Encoder.BeginRenderPass(stage.Pass);
                render.SetPipeline(stage.Pipeline);
                render.End();
                var compute = stage.Encoder.BeginComputePass(new GpuComputePassDescriptor { Label = "cull" });
                compute.SetPipeline(stage.Kernel);
                compute.End();
            },
            BeginPass,
            "pass.setPipeline(pipeline)",
            "pass.end()",
            """encoder.beginComputePass({label: "cull"})""",
            "cull.setPipeline(kernel)",
            "cull.end()"),
        [BrowserGpuOpcode.SetBindGroup] = RenderPass(
            static (stage, pass) =>
            {
                pass.SetBindGroup(1, stage.Group, [64, 128]);
                pass.SetBindGroup(0, stage.Group);
                pass.SetBindGroup(2, stage.Group, [17, 16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1]);
                pass.SetBindGroup(3, stage.Group, [256]);
            },
            "pass.setBindGroup(1, group, [64, 128])",
            "pass.setBindGroup(0, group)",
            "pass.setBindGroup(2, group, [17, 16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1])",
            "pass.setBindGroup(3, group, [256])"),
        [BrowserGpuOpcode.SetVertexBuffer] = RenderPass(
            static (stage, pass) =>
            {
                pass.SetVertexBuffer(2, stage.Vertices, 16, 256);
                pass.SetVertexBuffer(1, stage.Vertices, 5_000_000_000);
                pass.SetVertexBuffer(3, stage.Vertices, 0, 0);
                pass.SetVertexBuffer(0, stage.Vertices);
            },
            "pass.setVertexBuffer(2, vertices, 16, 256)",
            "pass.setVertexBuffer(1, vertices, 5000000000)",
            "pass.setVertexBuffer(3, vertices, 0, 0)",
            "pass.setVertexBuffer(0, vertices)"),
        [BrowserGpuOpcode.SetIndexBuffer] = RenderPass(
            static (stage, pass) =>
            {
                pass.SetIndexBuffer(stage.Indices, GpuIndexFormat.Uint32, 8);
                pass.SetIndexBuffer(stage.Indices, GpuIndexFormat.Uint16, 4, 12);
            },
            """pass.setIndexBuffer(indices, "uint32", 8)""",
            """pass.setIndexBuffer(indices, "uint16", 4, 12)"""),
        [BrowserGpuOpcode.SetViewport] = RenderPass(
            static (_, pass) => pass.SetViewport(1.5f, 2, 800, 600, 0.25f, 0.75f),
            "pass.setViewport(1.5, 2, 800, 600, 0.25, 0.75)"),
        [BrowserGpuOpcode.SetScissorRect] = RenderPass(
            static (_, pass) => pass.SetScissorRect(4, 8, 400, 300),
            "pass.setScissorRect(4, 8, 400, 300)"),
        [BrowserGpuOpcode.SetBlendConstant] = RenderPass(
            static (_, pass) => pass.SetBlendConstant(new GpuColor(0.1, 0.5, 0.75, 1)),
            "pass.setBlendConstant({r: 0.1, g: 0.5, b: 0.75, a: 1})"),
        [BrowserGpuOpcode.SetStencilReference] = RenderPass(
            static (_, pass) => pass.SetStencilReference(0xFFFFFFFF),
            "pass.setStencilReference(4294967295)"),
        [BrowserGpuOpcode.Draw] = RenderPass(
            static (_, pass) =>
            {
                pass.Draw(36, 2, 3, 1);
                pass.Draw(3);
            },
            "pass.draw(36, 2, 3, 1)",
            "pass.draw(3)"),
        [BrowserGpuOpcode.DrawIndexed] = RenderPass(
            static (_, pass) =>
            {
                pass.DrawIndexed(12, 4, 2, -5, 3);
                pass.DrawIndexed(6);
            },
            "pass.drawIndexed(12, 4, 2, -5, 3)",
            "pass.drawIndexed(6)"),
        [BrowserGpuOpcode.DrawIndirect] = RenderPass(
            static (stage, pass) => pass.DrawIndirect(stage.Arguments, 32),
            "pass.drawIndirect(arguments, 32)"),
        [BrowserGpuOpcode.DrawIndexedIndirect] = RenderPass(
            static (stage, pass) => pass.DrawIndexedIndirect(stage.Arguments, 64),
            "pass.drawIndexedIndirect(arguments, 64)"),
        [BrowserGpuOpcode.MultiDrawIndirect] = RenderPass(
            static (stage, pass) =>
            {
                pass.MultiDrawIndirect(stage.Arguments, 16, 8, stage.DrawCount, 4);
                pass.MultiDrawIndirect(stage.Arguments, 48, 2);
            },
            "pass.multiDrawIndirect(arguments, 16, 8, drawCount, 4)",
            "pass.multiDrawIndirect(arguments, 48, 2)"),
        [BrowserGpuOpcode.MultiDrawIndexedIndirect] = RenderPass(
            static (stage, pass) =>
            {
                pass.MultiDrawIndexedIndirect(stage.Arguments, 32, 16);
                pass.MultiDrawIndexedIndirect(stage.Arguments, 20, 3, stage.DrawCount, 8);
            },
            "pass.multiDrawIndexedIndirect(arguments, 32, 16)",
            "pass.multiDrawIndexedIndirect(arguments, 20, 3, drawCount, 8)"),
        [BrowserGpuOpcode.ExecuteBundles] = new(
            static stage =>
            {
                using var recorder = stage.BundleEncoder("recorder");
                using var empty = stage.BundleEncoder("empty");
                var (pipeline, group) = (stage.Pipeline, stage.Group);
                stage.TakeCalls();
                recorder.SetPipeline(pipeline);
                recorder.SetBindGroup(1, group, [256]);
                recorder.SetVertexBuffer(0, stage.Vertices, 16);
                recorder.SetIndexBuffer(stage.Indices, GpuIndexFormat.Uint16);
                recorder.Draw(3, 2);
                recorder.DrawIndexed(6);
                var first = recorder.Finish(new GpuRenderBundleDescriptor { Label = "first" });
                var second = empty.Finish(new GpuRenderBundleDescriptor { Label = "second" });
                var pass = stage.Encoder.BeginRenderPass(stage.Pass);
                pass.ExecuteBundles([second, first]);
                pass.End();
            },
            "recorder.setPipeline(pipeline)",
            "recorder.setBindGroup(1, group, [256])",
            "recorder.setVertexBuffer(0, vertices, 16)",
            """recorder.setIndexBuffer(indices, "uint16")""",
            "recorder.draw(3, 2)",
            "recorder.drawIndexed(6)",
            """recorder.finish({label: "first"})""",
            """empty.finish({label: "second"})""",
            BeginPass,
            "pass.executeBundles([second, first])",
            "pass.end()"),
        [BrowserGpuOpcode.BeginOcclusionQuery] = OcclusionQuery,
        [BrowserGpuOpcode.EndOcclusionQuery] = OcclusionQuery,
        [BrowserGpuOpcode.DispatchWorkgroups] = ComputePass(
            static (stage, pass) =>
            {
                pass.SetBindGroup(0, stage.Group);
                pass.DispatchWorkgroups(8, 4, 2);
                pass.DispatchWorkgroups(5);
            },
            "cull.setBindGroup(0, group)",
            "cull.dispatchWorkgroups(8, 4, 2)",
            "cull.dispatchWorkgroups(5)"),
        [BrowserGpuOpcode.DispatchWorkgroupsIndirect] = ComputePass(
            static (stage, pass) => pass.DispatchWorkgroupsIndirect(stage.Arguments, 128),
            "cull.dispatchWorkgroupsIndirect(arguments, 128)"),
        [BrowserGpuOpcode.EndPass] = RenderPass(static (_, _) => { }),
        [BrowserGpuOpcode.CopyBufferToBuffer] = new(
            static stage => stage.Encoder.CopyBufferToBuffer(stage.Source, 12, stage.Target, 24, 96),
            "encoder.copyBufferToBuffer(source, 12, target, 24, 96)"),
        [BrowserGpuOpcode.CopyBufferToTexture] = new(
            static stage =>
            {
                stage.Encoder.CopyBufferToTexture(
                    new GpuTexelCopyBufferInfo { Buffer = stage.Source, Offset = 256, BytesPerRow = 512, RowsPerImage = 64 },
                    new GpuTexelCopyTextureInfo { Texture = stage.Image, MipLevel = 1, Origin = new GpuOrigin3D(2, 3, 4), Aspect = GpuTextureAspect.DepthOnly },
                    new GpuExtent3D(5, 6, 7));
                stage.Encoder.CopyBufferToTexture(new GpuTexelCopyBufferInfo { Buffer = stage.Source }, new GpuTexelCopyTextureInfo { Texture = stage.Image }, new GpuExtent3D(8));
            },
            """encoder.copyBufferToTexture({offset: 256, bytesPerRow: 512, rowsPerImage: 64, buffer: source}, """ +
            """{texture: image, mipLevel: 1, origin: {x: 2, y: 3, z: 4}, aspect: "depth-only"}, {width: 5, height: 6, depthOrArrayLayers: 7})""",
            "encoder.copyBufferToTexture({buffer: source}, {texture: image}, {width: 8})"),
        [BrowserGpuOpcode.CopyTextureToBuffer] = new(
            static stage => stage.Encoder.CopyTextureToBuffer(
                new GpuTexelCopyTextureInfo { Texture = stage.Image, MipLevel = 2, Origin = new GpuOrigin3D(1, 0, 3), Aspect = GpuTextureAspect.StencilOnly },
                new GpuTexelCopyBufferInfo { Buffer = stage.Target, Offset = 1024, BytesPerRow = 256, RowsPerImage = 9 },
                new GpuExtent3D(4, 9, 2)),
            """encoder.copyTextureToBuffer({texture: image, mipLevel: 2, origin: {x: 1, z: 3}, aspect: "stencil-only"}, """ +
            """{offset: 1024, bytesPerRow: 256, rowsPerImage: 9, buffer: target}, {width: 4, height: 9, depthOrArrayLayers: 2})"""),
        [BrowserGpuOpcode.CopyTextureToTexture] = new(
            static stage => stage.Encoder.CopyTextureToTexture(
                new GpuTexelCopyTextureInfo { Texture = stage.Image, MipLevel = 1, Origin = new GpuOrigin3D(1, 2, 3) },
                new GpuTexelCopyTextureInfo { Texture = stage.Atlas, MipLevel = 4, Origin = new GpuOrigin3D(5, 6, 7) },
                new GpuExtent3D(8, 9, 10)),
            """encoder.copyTextureToTexture({texture: image, mipLevel: 1, origin: {x: 1, y: 2, z: 3}}, """ +
            """{texture: atlas, mipLevel: 4, origin: {x: 5, y: 6, z: 7}}, {width: 8, height: 9, depthOrArrayLayers: 10})"""),
        [BrowserGpuOpcode.ClearBuffer] = new(
            static stage =>
            {
                stage.Encoder.ClearBuffer(stage.Target, 4, 64);
                stage.Encoder.ClearBuffer(stage.Target, 8);
                stage.Encoder.ClearBuffer(stage.Target);
            },
            "encoder.clearBuffer(target, 4, 64)",
            "encoder.clearBuffer(target, 8)",
            "encoder.clearBuffer(target)"),
        [BrowserGpuOpcode.ResolveQuerySet] = new(
            static stage => stage.Encoder.ResolveQuerySet(stage.Times, 1, 2, stage.Target, 256),
            "encoder.resolveQuerySet(times, 1, 2, target, 256)"),
        [BrowserGpuOpcode.PushDebugGroup] = DebugGroup,
        [BrowserGpuOpcode.PopDebugGroup] = DebugGroup,
        [BrowserGpuOpcode.InsertDebugMarker] = DebugGroup,
        [BrowserGpuOpcode.SetLabel] = RenderPass(
            static (_, pass) => pass.Label = "renamed",
            "pass.label = \"renamed\""),
    };

    public static TheoryData<BrowserGpuOpcode> Opcodes => [.. Enum.GetValues<BrowserGpuOpcode>()];

    [Theory]
    [MemberData(nameof(Opcodes))]
    public async Task EveryOpcodeBecomesTheCallThatWasAskedFor(BrowserGpuOpcode opcode)
    {
        Assert.True(Replays.TryGetValue(opcode, out var replay), $"No replay case covers {opcode}.");
        using var stage = await Stage.OpenAsync(node.Bridge);
        replay.Record(stage);
        stage.Encoder.Finish();
        Assert.Equal([.. replay.Calls, "encoder.finish()"], stage.TakeCalls().Where(static call => !call.StartsWith("device.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ALongRecordingKeepsItsOrderAndTheNextOneStartsAfresh()
    {
        using var stage = await Stage.OpenAsync(node.Bridge);
        const int draws = 1000;
        var pass = stage.Encoder.BeginRenderPass(stage.Pass);
        for (var i = 1u; i <= draws; i++) pass.Draw(i);
        pass.End();
        var second = stage.Encoder.BeginComputePass(new GpuComputePassDescriptor { Label = "second" });
        second.DispatchWorkgroups(7);
        second.End();
        stage.Encoder.Finish();
        Assert.Equal(
            [
                BeginPass, .. Enumerable.Range(1, draws).Select(static i => $"pass.draw({i})"), "pass.end()",
                """encoder.beginComputePass({label: "second"})""", "second.dispatchWorkgroups(7)", "second.end()",
                "encoder.finish()",
            ],
            stage.TakeCalls());

        using var next = stage.NewEncoder("next");
        var third = next.BeginComputePass(new GpuComputePassDescriptor { Label = "third" });
        third.DispatchWorkgroups(9);
        third.End();
        next.Finish();
        Assert.Equal(["""next.beginComputePass({label: "third"})""", "third.dispatchWorkgroups(9)", "third.end()", "next.finish()"], stage.TakeCalls());
    }

    [Fact]
    public async Task APassOfAFinishedEncoderCannotRecordIntoTheNextOne()
    {
        using var stage = await Stage.OpenAsync(node.Bridge);
        var stale = stage.Encoder.BeginRenderPass(stage.Pass);
        stale.End();
        stage.Encoder.Finish();
        using var next = stage.NewEncoder("next");
        var pass = next.BeginRenderPass(stage.Pass with { Label = "other" });
        Assert.Throws<ObjectDisposedException>(() => stale.Draw(3));
        pass.Draw(6);
        pass.End();
        next.Finish();
        Assert.Equal(["other.draw(6)", "other.end()", "next.finish()"], stage.TakeCalls()[1..]);
    }

    [Fact]
    public async Task AnObjectDisposedWhileRecordingIsReleasedOnceItsCommandsHaveReplayed()
    {
        using var stage = await Stage.OpenAsync(node.Bridge);
        var disposed = stage.NewGroup("disposed");
        stage.TakeCalls();
        var before = node.Bridge.ReleasedHandles.Count;
        var pass = stage.Encoder.BeginComputePass(new GpuComputePassDescriptor { Label = "cull" });
        pass.SetBindGroup(0, disposed);
        disposed.Dispose();
        // Would get the handle of the disposed one, were that free already.
        pass.SetBindGroup(1, stage.Group);
        pass.End();
        Assert.Equal(before, node.Bridge.ReleasedHandles.Count);
        stage.Encoder.Finish();
        Assert.Equal(before + 1, node.Bridge.ReleasedHandles.Count);
        Assert.Contains("cull.setBindGroup(0, disposed)", stage.TakeCalls());
    }

    [Fact]
    public async Task WithoutMultiDrawTheBrowserIsAskedForEveryDraw()
    {
        using var bridge = new NodeBridge();
        bridge.Page("delete gpu.types.GPURenderPassEncoder.prototype.multiDrawIndirect; delete gpu.types.GPURenderPassEncoder.prototype.multiDrawIndexedIndirect;");
        using var stage = await Stage.OpenAsync(bridge);
        var pass = stage.Encoder.BeginRenderPass(stage.Pass);
        pass.MultiDrawIndirect(stage.Arguments, 16, 3);
        pass.MultiDrawIndexedIndirect(stage.Arguments, 32, 2);
        pass.End();
        stage.Encoder.Finish();
        Assert.Equal(
            [
                BeginPass,
                "pass.drawIndirect(arguments, 16)", "pass.drawIndirect(arguments, 32)", "pass.drawIndirect(arguments, 48)",
                "pass.drawIndexedIndirect(arguments, 32)", "pass.drawIndexedIndirect(arguments, 52)",
                "pass.end()", "encoder.finish()",
            ],
            stage.TakeCalls());

        // How many draws there are is known to the GPU only.
        using var counted = stage.NewEncoder("counted");
        counted.BeginRenderPass(stage.Pass).MultiDrawIndirect(stage.Arguments, 0, 4, stage.DrawCount);
        Assert.Contains("drawCountBuffer is not supported", Assert.Throws<InvalidOperationException>(() => counted.Finish()).Message);
    }

    /// <summary>The recorder is only worth its answers if it refuses what a browser refuses.</summary>
    [Theory]
    [InlineData("device.createBuffer({size: 4})", "GPUBufferDescriptor needs \"usage\"")]
    [InlineData("device.createBuffer({size: 4, usage: 8, mapedAtCreation: true})", "GPUBufferDescriptor has no \"mapedAtCreation\"")]
    [InlineData("device.createBuffer({size: -1, usage: 8})", "-1 is not a unsigned long long")]
    [InlineData("device.createQuerySet({type: \"time\", count: 1})", "time is not a GPUQueryType")]
    [InlineData("encoder.beginRenderPass({colorAttachments: [{view: buffer, loadOp: \"load\", storeOp: \"store\"}]})", "is not a (GPUTexture or GPUTextureView)")]
    [InlineData("encoder.clearBuffer()", "clearBuffer does not take 0 arguments")]
    [InlineData("encoder.clearBuffer(null)", "null is not a GPUBuffer")]
    public void TheRecorderRefusesWhatWebGpuDoesNotTake(string call, string message)
    {
        var error = Assert.Throws<InvalidOperationException>(() => node.Bridge.Page($$"""
            const device = await (await navigator.gpu.requestAdapter()).requestDevice();
            const encoder = device.createCommandEncoder(), buffer = device.createBuffer({size: 4, usage: 8});
            {{call}};
            """));
        Assert.Contains(message, error.Message);
    }
}
