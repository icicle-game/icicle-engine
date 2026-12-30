using System.Text.Json.Nodes;
using Icicle.Gpu;
using Icicle.Host.Browser;
using Icicle.WebGpu.Native;

namespace Icicle.Hosts.Tests;

/// <summary>What every adapter of the WebGPU seam promises, checked against the desktop one and the browser one, which runs its script in Node.</summary>
public sealed class GpuContractTests : IDisposable
{
    public enum Adapter { Native, Browser }

    private NodeBridge? _node;

    public void Dispose() => _node?.Dispose();

    private const string GoodShader = "@group(0) @binding(0) var<storage, read> a: array<u32>; @compute @workgroup_size(1) fn cs() { _ = a[0]; } @vertex fn vs() -> @builtin(position) vec4f { return vec4f(0); } @fragment fn fs() -> @location(0) vec4f { return vec4f(1); }";
    private const string BadShader = "this is no shader";

    private async Task<IGpuDevice> DeviceAsync(Adapter kind)
    {
        // A device outlives the entry and the adapter it came from.
        using IGpu gpu = kind == Adapter.Native
            ? NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software)
            : new BrowserWebGpu(_node = new NodeBridge());
        using var adapter = await gpu.RequestAdapterAsync();
        return await adapter!.RequestDeviceAsync();
    }

    /// <summary>Makes what a call needs; everything goes with the device at the end of a test.</summary>
    private sealed class Kit(IGpuDevice device)
    {
        public IGpuDevice Device => device;
        public IGpuQueue Queue => device.Queue;

        public IGpuBuffer Buffer() => device.CreateBuffer(new GpuBufferDescriptor
        {
            Size = 256,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopySrc | GpuBufferUsage.CopyDst | GpuBufferUsage.Vertex | GpuBufferUsage.Index | GpuBufferUsage.Indirect | GpuBufferUsage.QueryResolve,
        });

        public IGpuBuffer MappableBuffer(bool mapped = false) => device.CreateBuffer(new GpuBufferDescriptor
        {
            Size = 16,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.CopyDst,
            MappedAtCreation = mapped,
        });

        public IGpuTexture Texture() => device.CreateTexture(new GpuTextureDescriptor
        {
            Size = new GpuExtent3D(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst,
        });

        public IGpuTextureView View() => Texture().CreateView(new GpuTextureViewDescriptor { Label = "own" });
        public IGpuBindGroupLayout Layout(GpuBindGroupLayoutEntry entry) => device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor { Entries = [entry] });
        public IGpuBindGroupLayout BufferLayout() => Layout(new GpuBindGroupLayoutEntry { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new() { Type = GpuBufferBindingType.ReadOnlyStorage } });
        public IGpuPipelineLayout PipelineLayout(IGpuBindGroupLayout? layout = null) => device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [layout ?? BufferLayout()] });
        public IGpuBindGroup BindGroup(IGpuBindGroupLayout layout, GpuBindGroupEntry entry) => device.CreateBindGroup(new GpuBindGroupDescriptor { Layout = layout, Entries = [entry] });
        public IGpuBindGroup BindGroup() => BindGroup(BufferLayout(), GpuBindGroupEntry.FromBuffer(0, Buffer()));
        public IGpuShaderModule Shader(string code = GoodShader) => device.CreateShaderModule(new GpuShaderModuleDescriptor { Code = code });

        public GpuComputePipelineDescriptor Compute(IGpuShaderModule? module = null, IGpuPipelineLayout? layout = null) =>
            new() { Layout = layout, Compute = new GpuProgrammableStage { Module = module ?? Shader(), EntryPoint = "cs" } };

        public GpuRenderPipelineDescriptor Render(IGpuShaderModule? vertex = null, IGpuShaderModule? fragment = null) => new()
        {
            Vertex = new GpuVertexState { Module = vertex ?? Shader(), EntryPoint = "vs" },
            Fragment = new GpuFragmentState { Module = fragment ?? Shader(), EntryPoint = "fs", Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }] },
        };

        public IGpuQuerySet Queries() => device.CreateQuerySet(new GpuQuerySetDescriptor { Type = GpuQueryType.Occlusion, Count = 2 });
        public IGpuCommandEncoder Encoder() => device.CreateCommandEncoder();
        public IGpuComputePassEncoder ComputePass() => Encoder().BeginComputePass();
        public IGpuRenderPassEncoder RenderPass() => Encoder().BeginRenderPass(Pass());
        public IGpuRenderBundleEncoder BundleEncoder() => device.CreateRenderBundleEncoder(new GpuRenderBundleEncoderDescriptor { ColorFormats = [GpuTextureFormat.Rgba8Unorm] });

        public GpuRenderPassDescriptor Pass(IGpuTextureView? color = null) =>
            new() { ColorAttachments = [new GpuRenderPassColorAttachment { View = color ?? View(), LoadOp = GpuLoadOp.Clear, StoreOp = GpuStoreOp.Store }] };
    }

    private sealed record Use(string Name, Func<Kit, (IDisposable Used, Action Call)> Of);

    private static Use Using<T>(string name, Func<Kit, T> make, Action<Kit, T> call) where T : IDisposable => new(name, kit =>
    {
        var used = make(kit);
        return (used, () => call(kit, used));
    });

    private static Use Pass<T>(string name, Func<Kit, T> make, Action<IGpuRenderPassEncoder, T> call) where T : IDisposable => new(name, kit =>
    {
        var (used, pass) = (make(kit), kit.RenderPass());
        return (used, () => call(pass, used));
    });

    private static readonly GpuBindGroupLayoutEntry SamplerEntry = new() { Binding = 0, Visibility = GpuShaderStage.Compute, Sampler = new() };
    private static readonly GpuBindGroupLayoutEntry TextureEntry = new() { Binding = 0, Visibility = GpuShaderStage.Compute, Texture = new() };
    private static readonly GpuExtent3D Texel = new(1, 1);

    private static readonly Use[] Uses =
    [
        // What a device is given.
        Using("bind group: its buffer", k => k.Buffer(), (k, b) => k.BindGroup(k.BufferLayout(), GpuBindGroupEntry.FromBuffer(0, b))),
        Using("bind group: its sampler", k => k.Device.CreateSampler(), (k, s) => k.BindGroup(k.Layout(SamplerEntry), GpuBindGroupEntry.FromSampler(0, s))),
        Using("bind group: its view", k => k.View(), (k, v) => k.BindGroup(k.Layout(TextureEntry), GpuBindGroupEntry.FromTextureView(0, v))),
        Using("bind group: its layout", k => k.BufferLayout(), (k, l) => k.BindGroup(l, GpuBindGroupEntry.FromBuffer(0, k.Buffer()))),
        Using("pipeline layout: its layout", k => k.BufferLayout(), (k, l) => k.PipelineLayout(l)),
        Using("compute pipeline: its module", k => k.Shader(), (k, m) => k.Device.CreateComputePipeline(k.Compute(m))),
        Using("compute pipeline: its layout", k => k.PipelineLayout(), (k, l) => k.Device.CreateComputePipeline(k.Compute(layout: l))),
        Using("compute pipeline, later: its module", k => k.Shader(), (k, m) => k.Device.CreateComputePipelineAsync(k.Compute(m)).GetAwaiter().GetResult()),
        Using("render pipeline: its vertex module", k => k.Shader(), (k, m) => k.Device.CreateRenderPipeline(k.Render(vertex: m))),
        Using("render pipeline: its fragment module", k => k.Shader(), (k, m) => k.Device.CreateRenderPipeline(k.Render(fragment: m))),
        Using("render pipeline, later: its vertex module", k => k.Shader(), (k, m) => k.Device.CreateRenderPipelineAsync(k.Render(vertex: m)).GetAwaiter().GetResult()),

        // The queue and what it is given.
        Using("queue: submit", k => k.Queue, (_, q) => q.Submit([])),
        Using("queue: write a buffer", k => k.Queue, (k, q) => q.WriteBuffer(k.Buffer(), 0, new byte[4])),
        Using("submit: the commands", k => k.Encoder().Finish(), (k, c) => k.Queue.Submit([c])),
        Using("write: the buffer", k => k.Buffer(), (k, b) => k.Queue.WriteBuffer(b, 0, new byte[4])),
        Using("write: the texture", k => k.Texture(), (k, t) => k.Queue.WriteTexture(new GpuTexelCopyTextureInfo { Texture = t }, new byte[4], default, Texel)),

        // Objects with calls of their own.
        Using("buffer: unmap", k => k.MappableBuffer(mapped: true), (_, b) => b.Unmap()),
        Using("texture: view", k => k.Texture(), (_, t) => t.CreateView()),
        Using("texture: own view", k => k.Texture(), (_, t) => t.CreateView(new GpuTextureViewDescriptor { Label = "own" })),
        Using("shader module: messages", k => k.Shader(), (_, m) => m.GetCompilationInfoAsync().GetAwaiter().GetResult()),
        Using("compute pipeline: layout", k => k.Device.CreateComputePipeline(k.Compute()), (_, p) => p.GetBindGroupLayout(0)),
        Using("render pipeline: layout", k => k.Device.CreateRenderPipeline(k.Render()), (_, p) => p.GetBindGroupLayout(0)),

        // The command encoder and what it is given.
        Using("encoder: render pass", k => k.Encoder(), (k, e) => e.BeginRenderPass(k.Pass())),
        Using("encoder: compute pass", k => k.Encoder(), (_, e) => e.BeginComputePass()),
        Using("encoder: copy", k => k.Encoder(), (k, e) => e.CopyBufferToBuffer(k.Buffer(), 0, k.Buffer(), 0, 4)),
        Using("encoder: clear", k => k.Encoder(), (k, e) => e.ClearBuffer(k.Buffer())),
        Using("encoder: debug group", k => k.Encoder(), (_, e) => e.PushDebugGroup("g")),
        Using("encoder: end debug group", k => k.Encoder(), (_, e) => e.PopDebugGroup()),
        Using("encoder: debug marker", k => k.Encoder(), (_, e) => e.InsertDebugMarker("m")),
        Using("encoder: finish", k => k.Encoder(), (_, e) => e.Finish()),
        Using("render pass: its color", k => k.View(), (k, v) => k.Encoder().BeginRenderPass(k.Pass(v))),
        Using("render pass: its queries", k => k.Queries(), (k, q) => k.Encoder().BeginRenderPass(k.Pass() with { OcclusionQuerySet = q })),
        Using("copy: the source buffer", k => k.Buffer(), (k, b) => k.Encoder().CopyBufferToBuffer(b, 0, k.Buffer(), 0, 4)),
        Using("copy: the destination buffer", k => k.Buffer(), (k, b) => k.Encoder().CopyBufferToBuffer(k.Buffer(), 0, b, 0, 4)),
        Using("copy: buffer to texture", k => k.Buffer(), (k, b) => k.Encoder().CopyBufferToTexture(new GpuTexelCopyBufferInfo { Buffer = b }, new GpuTexelCopyTextureInfo { Texture = k.Texture() }, Texel)),
        Using("copy: texture to buffer", k => k.Texture(), (k, t) => k.Encoder().CopyTextureToBuffer(new GpuTexelCopyTextureInfo { Texture = t }, new GpuTexelCopyBufferInfo { Buffer = k.Buffer() }, Texel)),
        Using("copy: texture to texture", k => k.Texture(), (k, t) => k.Encoder().CopyTextureToTexture(new GpuTexelCopyTextureInfo { Texture = k.Texture() }, new GpuTexelCopyTextureInfo { Texture = t }, Texel)),
        Using("clear: the buffer", k => k.Buffer(), (k, b) => k.Encoder().ClearBuffer(b)),
        Using("resolve: the queries", k => k.Queries(), (k, q) => k.Encoder().ResolveQuerySet(q, 0, 1, k.Buffer(), 0)),

        // The compute pass and what it is given.
        Using("compute pass: dispatch", k => k.ComputePass(), (_, p) => p.DispatchWorkgroups(1)),
        Using("compute pass: end", k => k.ComputePass(), (_, p) => p.End()),
        Using("compute pass: the pipeline", k => k.Device.CreateComputePipeline(k.Compute()), (k, p) => k.ComputePass().SetPipeline(p)),
        Using("compute pass: the bind group", k => k.BindGroup(), (k, g) => k.ComputePass().SetBindGroup(0, g)),
        Using("compute pass: the indirect buffer", k => k.Buffer(), (k, b) => k.ComputePass().DispatchWorkgroupsIndirect(b, 0)),

        // The render pass and what it is given.
        Using("render pass: viewport", k => k.RenderPass(), (_, p) => p.SetViewport(0, 0, 4, 4, 0, 1)),
        Using("render pass: scissor", k => k.RenderPass(), (_, p) => p.SetScissorRect(0, 0, 4, 4)),
        Using("render pass: blend constant", k => k.RenderPass(), (_, p) => p.SetBlendConstant(default)),
        Using("render pass: stencil reference", k => k.RenderPass(), (_, p) => p.SetStencilReference(1)),
        Using("render pass: draw", k => k.RenderPass(), (_, p) => p.Draw(3)),
        Using("render pass: draw indexed", k => k.RenderPass(), (_, p) => p.DrawIndexed(3)),
        Using("render pass: begin query", k => k.RenderPass(), (_, p) => p.BeginOcclusionQuery(0)),
        Using("render pass: end query", k => k.RenderPass(), (_, p) => p.EndOcclusionQuery()),
        Using("render pass: end", k => k.RenderPass(), (_, p) => p.End()),
        Pass("render pass: the pipeline", k => k.Device.CreateRenderPipeline(k.Render()), (p, used) => p.SetPipeline(used)),
        Pass("render pass: the bind group", k => k.BindGroup(), (p, used) => p.SetBindGroup(0, used)),
        Pass("render pass: the vertex buffer", k => k.Buffer(), (p, used) => p.SetVertexBuffer(0, used)),
        Pass("render pass: the index buffer", k => k.Buffer(), (p, used) => p.SetIndexBuffer(used, GpuIndexFormat.Uint16)),
        Pass("render pass: the indirect buffer", k => k.Buffer(), (p, used) => p.DrawIndirect(used, 0)),
        Pass("render pass: the indexed indirect buffer", k => k.Buffer(), (p, used) => p.DrawIndexedIndirect(used, 0)),
        Pass("render pass: the multi draw buffer", k => k.Buffer(), (p, used) => p.MultiDrawIndirect(used, 0, 1)),
        Using("render pass: the draw count buffer", k => k.Buffer(), (k, b) => k.RenderPass().MultiDrawIndirect(k.Buffer(), 0, 1, b)),
        Pass("render pass: the indexed multi draw buffer", k => k.Buffer(), (p, used) => p.MultiDrawIndexedIndirect(used, 0, 1)),
        Using("render pass: the indexed draw count buffer", k => k.Buffer(), (k, b) => k.RenderPass().MultiDrawIndexedIndirect(k.Buffer(), 0, 1, b)),
        Pass("render pass: the bundle", k => k.BundleEncoder().Finish(), (p, used) => p.ExecuteBundles([used])),

        // The bundle encoder and what it is given.
        Using("bundle: draw", k => k.BundleEncoder(), (_, b) => b.Draw(3)),
        Using("bundle: draw indexed", k => k.BundleEncoder(), (_, b) => b.DrawIndexed(3)),
        Using("bundle: finish", k => k.BundleEncoder(), (_, b) => b.Finish()),
        Using("bundle: the pipeline", k => k.Device.CreateRenderPipeline(k.Render()), (k, p) => k.BundleEncoder().SetPipeline(p)),
        Using("bundle: the bind group", k => k.BindGroup(), (k, g) => k.BundleEncoder().SetBindGroup(0, g)),
        Using("bundle: the vertex buffer", k => k.Buffer(), (k, b) => k.BundleEncoder().SetVertexBuffer(0, b)),
        Using("bundle: the index buffer", k => k.Buffer(), (k, b) => k.BundleEncoder().SetIndexBuffer(b, GpuIndexFormat.Uint16)),
    ];

    [Theory]
    [InlineData(Adapter.Native)]
    [InlineData(Adapter.Browser)]
    public async Task UsingADisposedObjectThrows(Adapter kind)
    {
        using var device = await DeviceAsync(kind);
        var kit = new Kit(device);
        var silent = new List<string>();
        // The queue goes last: the other calls need it.
        foreach (var use in Uses.OrderBy(static u => u.Name.StartsWith("queue", StringComparison.Ordinal)))
        {
            var (used, call) = use.Of(kit);
            used.Dispose();
            used.Dispose();
            if (Record.Exception(call) is not ObjectDisposedException) silent.Add(use.Name);
        }
        Assert.Empty(silent);

        using var buffer = kit.MappableBuffer();
        buffer.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => buffer.MapAsync(GpuMapMode.Read));
        Assert.Throws<ObjectDisposedException>(() => buffer.GetMappedMemory());
    }

    [Fact]
    public async Task ATextureTransitionOnTheDesktopKeepsTheSameRule()
    {
        using var device = await DeviceAsync(Adapter.Native);
        var kit = new Kit(device);
        var (texture, disposed) = (kit.Texture(), kit.Texture());
        disposed.Dispose();
        var encoder = (INativeGpuCommandEncoder)kit.Encoder();
        encoder.TransitionTextures([texture], []);
        Assert.Throws<ObjectDisposedException>(() => encoder.TransitionTextures([disposed], []));
        Assert.Throws<ObjectDisposedException>(() => encoder.TransitionTextures([], [disposed]));
        encoder.Dispose();
        Assert.Throws<ObjectDisposedException>(() => encoder.TransitionTextures([texture], []));
    }

    [Theory]
    [InlineData(Adapter.Native, false)]
    [InlineData(Adapter.Native, true)]
    [InlineData(Adapter.Browser, false)]
    [InlineData(Adapter.Browser, true)]
    public async Task ADeviceThatIsGoneDoesNothing(Adapter kind, bool disposed)
    {
        using var device = await DeviceAsync(kind);
        var kit = new Kit(device);
        var uses = Uses.Select(use => (use.Name, Made: use.Of(kit))).ToArray();
        using var buffer = kit.MappableBuffer();
        if (disposed) device.Dispose();
        else device.Destroy();
        Assert.Equal(GpuDeviceLostReason.Destroyed, (await device.Lost).Reason);

        // Teardown disposes objects in any order while others still name them.
        foreach (var (_, made) in uses) made.Used.Dispose();
        var failed = uses.Where(static use => Record.Exception(use.Made.Call) is not null).Select(static use => use.Name);
        Assert.Empty(failed);
        // Nothing made from now on is usable either.
        failed = Uses.Where(use => Record.Exception(use.Of(kit).Call) is not null).Select(static use => use.Name);
        Assert.Empty(failed);

        device.PushErrorScope(GpuErrorFilter.Validation);
        Assert.Null(await device.PopErrorScopeAsync());
        await device.Queue.OnSubmittedWorkDoneAsync();
        await Assert.ThrowsAsync<GpuAbortException>(() => buffer.MapAsync(GpuMapMode.Read));
    }

    [Theory]
    [InlineData(Adapter.Native)]
    [InlineData(Adapter.Browser)]
    public async Task EveryCallerSharesTheDefaultViewAndTheLayoutsUntilTheirParentGoes(Adapter kind)
    {
        using var device = await DeviceAsync(kind);
        var kit = new Kit(device);

        var texture = kit.Texture();
        var view = texture.CreateView();
        view.Dispose();
        Assert.Same(view, texture.CreateView());
        Assert.Same(view, texture.CreateView(new GpuTextureViewDescriptor()));
        foreach (var own in new GpuTextureViewDescriptor[] { new() { Label = "own" }, new() { BaseMipLevel = 0, MipLevelCount = 1 }, new() { Format = GpuTextureFormat.Rgba8Unorm } })
        {
            using var made = texture.CreateView(own);
            Assert.NotSame(view, made);
        }
        _ = kit.Encoder().BeginRenderPass(kit.Pass(view));
        texture.Dispose();
        Assert.Throws<ObjectDisposedException>(() => kit.Encoder().BeginRenderPass(kit.Pass(view)));

        var pipeline = device.CreateComputePipeline(kit.Compute());
        var layout = pipeline.GetBindGroupLayout(0);
        layout.Dispose();
        Assert.Same(layout, pipeline.GetBindGroupLayout(0));
        _ = kit.BindGroup(layout, GpuBindGroupEntry.FromBuffer(0, kit.Buffer()));
        pipeline.Dispose();
        Assert.Throws<ObjectDisposedException>(() => kit.BindGroup(layout, GpuBindGroupEntry.FromBuffer(0, kit.Buffer())));
    }

    [Theory]
    [InlineData(Adapter.Native)]
    [InlineData(Adapter.Browser)]
    public async Task MistakesInAShaderReachItsMessagesOnly(Adapter kind)
    {
        using var device = await DeviceAsync(kind);
        var uncaptured = new List<GpuError>();
        device.UncapturedError += uncaptured.Add;
        var kit = new Kit(device);

        device.PushErrorScope(GpuErrorFilter.Validation);
        using var module = kit.Shader(BadShader);
        Assert.Null(await device.PopErrorScopeAsync());
        Assert.Contains((await module.GetCompilationInfoAsync()).Messages, static m => m.Type == GpuCompilationMessageType.Error);

        using var outsideAnyScope = kit.Shader(BadShader);
        await outsideAnyScope.GetCompilationInfoAsync();
        device.Queue.Submit([]);
        Assert.Empty(uncaptured);
    }

    // A driver may take gigabytes for one large shader, and a browser ends the process its GPU work is in when that needs too much.
    [Fact]
    public void ABrowserCompilesAFewPipelinesAtATimeAndAFailedOneMakesRoom()
    {
        _node = new NodeBridge();
        var outcome = _node.Page("""
            const adapter = JSON.parse(await js.gpuRequestAdapter(false, ""));
            const device = JSON.parse(await js.gpuAdapterRequestDevice(adapter.handle, "")).handle;
            const module = js.gpuDeviceCreateShaderModule(device, "fn cs() {}", "");
            let running = 0, most = 0, made = 0;
            const compile = async () => {
              most = Math.max(most, ++running);
              await new Promise(setImmediate);
              running--;
              if (++made % 3 === 0) throw new Error("no good");
              return {};
            };
            gpu.types.GPUDevice.prototype.createComputePipelineAsync = gpu.types.GPUDevice.prototype.createRenderPipelineAsync = compile;
            const stage = { module, entryPoint: "cs" };
            const all = await Promise.allSettled(Array.from({ length: 12 }, (_, i) => i % 2
              ? js.gpuDeviceCreateComputePipelineAsync(device, JSON.stringify({ compute: stage }))
              : js.gpuDeviceCreateRenderPipelineAsync(device, JSON.stringify({ vertex: stage }))));
            return `${most} at a time, ${all.filter((one) => one.status === "rejected").length} of ${all.length} failed`;
            """);
        Assert.Equal("3 at a time, 4 of 12 failed", (string?)outcome);
    }

    [Fact]
    public async Task PipelinesMadeSideBySideEachGetTheirOwnError()
    {
        using var device = await DeviceAsync(Adapter.Native);
        var kit = new Kit(device);
        using var module = kit.Shader();
        var good = kit.Compute(module);
        var bad = good with { Compute = good.Compute with { EntryPoint = "missing" } };

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 40; i++)
            {
                if ((worker + i) % 2 == 0) (await device.CreateComputePipelineAsync(good)).Dispose();
                else await Assert.ThrowsAsync<GpuPipelineException>(() => device.CreateComputePipelineAsync(bad));
            }
        })));
    }
}
