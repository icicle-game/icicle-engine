using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Icicle.Gpu;

public enum PipelineStatus
{
    Pending,
    Ready,
    Failed,
}

public interface ICachedPipelineInfo
{
    PipelineStatus Status { get; }
    IReadOnlyList<ShaderDiagnostic> Diagnostics { get; }
}

/// <summary>One cached pipeline entry whose properties update in place as asynchronous creation settles.</summary>
public sealed class CachedPipeline<TPipeline> : ICachedPipelineInfo where TPipeline : class
{
    public PipelineStatus Status { get; internal set; } = PipelineStatus.Pending;
    public TPipeline? Pipeline { get; internal set; }
    public IReadOnlyList<ShaderDiagnostic> Diagnostics { get; internal set; } = [];
}

public sealed record VertexStageState
{
    public string? EntryPoint { get; init; }
    public IReadOnlyDictionary<string, double>? Constants { get; init; }
    public IReadOnlyList<GpuVertexBufferLayout?>? Buffers { get; init; }
}

public sealed record FragmentStageState
{
    public string? EntryPoint { get; init; }
    public IReadOnlyDictionary<string, double>? Constants { get; init; }
    public required IReadOnlyList<GpuColorTargetState?> Targets { get; init; }
}

public sealed record ComputeStageState
{
    public string? EntryPoint { get; init; }
    public IReadOnlyDictionary<string, double>? Constants { get; init; }
}

public sealed record RenderPipelineState
{
    public string Label { get; init; } = string.Empty;
    public IGpuPipelineLayout? Layout { get; init; }
    public required VertexStageState Vertex { get; init; }
    public GpuPrimitiveState? Primitive { get; init; }
    public GpuDepthStencilState? DepthStencil { get; init; }
    public GpuMultisampleState? Multisample { get; init; }
    public FragmentStageState? Fragment { get; init; }
}

public sealed record ComputePipelineState
{
    public string Label { get; init; } = string.Empty;
    public IGpuPipelineLayout? Layout { get; init; }
    public ComputeStageState? Compute { get; init; }
}

public sealed record RenderPipelineRequest(
    Func<ShaderSource> Shader,
    RenderPipelineState Descriptor,
    ShaderSource? Fallback = null);

public sealed record ComputePipelineRequest(
    Func<ShaderSource> Shader,
    ComputePipelineState Descriptor,
    ShaderSource? Fallback = null);

/// <summary>
/// Creates render and compute pipelines asynchronously once per key without blocking frames.
/// Keys sharing linked shader code, fallback code and descriptor state (ignoring labels) share one entry.
/// </summary>
public sealed class PipelineCache
{
    private sealed class IdentityBox(long id)
    {
        public long Id { get; } = id;
    }

    private sealed class ShaderCompileException(IReadOnlyList<ShaderDiagnostic> diagnostics)
        : Exception(string.Join("\n", diagnostics.Select(d => d.Message)))
    {
        public IReadOnlyList<ShaderDiagnostic> Diagnostics { get; } = diagnostics;
    }

    private sealed class Bucket<TState, TPipeline>(
        Func<TState, IGpuShaderModule, Task<TPipeline>> create,
        Func<TState, string> fingerprint)
        where TPipeline : class
    {
        public Dictionary<string, CachedPipeline<TPipeline>> Entries { get; } = new(StringComparer.Ordinal);
        public List<KeyValuePair<string, CachedPipeline<TPipeline>>> Order { get; } = [];
        public Dictionary<string, CachedPipeline<TPipeline>> Shared { get; } = new(StringComparer.Ordinal);
        public Func<TState, IGpuShaderModule, Task<TPipeline>> Create { get; } = create;
        public Func<TState, string> Fingerprint { get; } = fingerprint;
    }

    private readonly IGpuDevice _device;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, IGpuShaderModule> _modules = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<object, IdentityBox> _ids = new();
    private readonly HashSet<Task> _pending = [];
    private long _nextId;

    private readonly Bucket<RenderPipelineState, IGpuRenderPipeline> _renders;
    private readonly Bucket<ComputePipelineState, IGpuComputePipeline> _computes;

    public PipelineCache(IGpuDevice device)
    {
        _device = device;
        _renders = new Bucket<RenderPipelineState, IGpuRenderPipeline>(
            (state, module) => _device.CreateRenderPipelineAsync(new GpuRenderPipelineDescriptor
            {
                Label = state.Label,
                Layout = state.Layout,
                Vertex = new GpuVertexState
                {
                    Module = module,
                    EntryPoint = state.Vertex.EntryPoint,
                    Constants = state.Vertex.Constants,
                    Buffers = state.Vertex.Buffers,
                },
                Primitive = state.Primitive,
                DepthStencil = state.DepthStencil,
                Multisample = state.Multisample,
                Fragment = state.Fragment is null
                    ? null
                    : new GpuFragmentState
                    {
                        Module = module,
                        EntryPoint = state.Fragment.EntryPoint,
                        Constants = state.Fragment.Constants,
                        Targets = state.Fragment.Targets,
                    },
            }),
            FingerprintRender);
        _computes = new Bucket<ComputePipelineState, IGpuComputePipeline>(
            (state, module) => _device.CreateComputePipelineAsync(new GpuComputePipelineDescriptor
            {
                Label = state.Label,
                Layout = state.Layout,
                Compute = new GpuProgrammableStage
                {
                    Module = module,
                    EntryPoint = state.Compute?.EntryPoint,
                    Constants = state.Compute?.Constants,
                },
            }),
            FingerprintCompute);
    }

    public CachedPipeline<IGpuRenderPipeline> Render(string key, RenderPipelineRequest request) =>
        Request(_renders, key, request.Shader, request.Descriptor, request.Fallback);

    public CachedPipeline<IGpuComputePipeline> Compute(string key, ComputePipelineRequest request) =>
        Request(_computes, key, request.Shader, request.Descriptor, request.Fallback);

    /// <summary>Completes once no pipeline is pending, including pipelines requested while waiting.</summary>
    public async Task ReadyAsync()
    {
        while (true)
        {
            Task[] snapshot;
            lock (_sync)
            {
                if (_pending.Count == 0) return;
                snapshot = [.. _pending];
            }
            await Task.WhenAll(snapshot).ConfigureAwait(false);
        }
    }

    /// <summary>Returns all requested pipelines by key, render pipelines first, each in request order.</summary>
    public IReadOnlyList<KeyValuePair<string, ICachedPipelineInfo>> Entries()
    {
        lock (_sync)
        {
            var result = new List<KeyValuePair<string, ICachedPipelineInfo>>(_renders.Order.Count + _computes.Order.Count);
            foreach (var kv in _renders.Order)
                result.Add(new KeyValuePair<string, ICachedPipelineInfo>(kv.Key, kv.Value));
            foreach (var kv in _computes.Order)
                result.Add(new KeyValuePair<string, ICachedPipelineInfo>(kv.Key, kv.Value));
            return result;
        }
    }

    private CachedPipeline<TPipeline> Request<TState, TPipeline>(
        Bucket<TState, TPipeline> bucket,
        string key,
        Func<ShaderSource> shaderFactory,
        TState descriptor,
        ShaderSource? fallback)
        where TPipeline : class
    {
        lock (_sync)
        {
            if (bucket.Entries.TryGetValue(key, out var existing))
                return existing;
        }

        ShaderSource? source = null;
        Exception? linkError = null;
        string? identity = null;
        try
        {
            source = shaderFactory();
            identity = string.Concat(source.Code, "\0", fallback?.Code ?? string.Empty, "\0", bucket.Fingerprint(descriptor));
        }
        catch (Exception ex)
        {
            linkError = ex;
        }

        CachedPipeline<TPipeline> entry;
        lock (_sync)
        {
            if (bucket.Entries.TryGetValue(key, out var existing))
                return existing;

            if (identity is not null && bucket.Shared.TryGetValue(identity, out var twin))
            {
                bucket.Entries.Add(key, twin);
                bucket.Order.Add(new KeyValuePair<string, CachedPipeline<TPipeline>>(key, twin));
                return twin;
            }

            entry = new CachedPipeline<TPipeline>();
            bucket.Entries.Add(key, entry);
            bucket.Order.Add(new KeyValuePair<string, CachedPipeline<TPipeline>>(key, entry));
            if (identity is not null)
                bucket.Shared.Add(identity, entry);
        }

        var job = BuildAsync(bucket, entry, source, linkError, descriptor, fallback);
        var added = false;
        lock (_sync)
        {
            if (!job.IsCompleted)
            {
                _pending.Add(job);
                added = true;
            }
        }
        if (added)
        {
            _ = job.ContinueWith(
                t =>
                {
                    lock (_sync) _pending.Remove(t);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        return entry;
    }

    private async Task BuildAsync<TState, TPipeline>(
        Bucket<TState, TPipeline> bucket,
        CachedPipeline<TPipeline> entry,
        ShaderSource? source,
        Exception? linkError,
        TState descriptor,
        ShaderSource? fallback)
        where TPipeline : class
    {
        try
        {
            if (linkError is not null)
                throw linkError;
            var module = await CompileAsync(source!).ConfigureAwait(false);
            entry.Pipeline = await bucket.Create(descriptor, module).ConfigureAwait(false);
            entry.Status = PipelineStatus.Ready;
        }
        catch (Exception ex)
        {
            entry.Status = PipelineStatus.Failed;
            var diagnostics = DiagnosticsOf(ex);
            entry.Diagnostics = diagnostics;
            if (fallback is null)
                return;
            try
            {
                var fbModule = await CompileAsync(fallback).ConfigureAwait(false);
                entry.Pipeline = await bucket.Create(descriptor, fbModule).ConfigureAwait(false);
            }
            catch (Exception fbEx)
            {
                var merged = new List<ShaderDiagnostic>(diagnostics.Count + 1);
                merged.AddRange(diagnostics);
                merged.AddRange(DiagnosticsOf(fbEx));
                entry.Diagnostics = merged;
            }
        }
    }

    private async Task<IGpuShaderModule> CompileAsync(ShaderSource shader)
    {
        IGpuShaderModule module;
        lock (_sync)
        {
            if (!_modules.TryGetValue(shader.Code, out var cached))
            {
                _device.PushErrorScope(GpuErrorFilter.Validation);
                cached = _device.CreateShaderModule(new GpuShaderModuleDescriptor { Code = shader.Code });
                _ = SuppressScopeAsync(_device.PopErrorScopeAsync());
                _modules.Add(shader.Code, cached);
            }
            module = cached;
        }

        var info = await module.GetCompilationInfoAsync().ConfigureAwait(false);
        List<ShaderDiagnostic>? errors = null;
        for (var i = 0; i < info.Messages.Count; i++)
        {
            var msg = info.Messages[i];
            if (msg.Type != GpuCompilationMessageType.Error) continue;
            errors ??= [];
            if (msg.LineNum > 0)
            {
                var loc = shader.Locate(msg.Offset);
                errors.Add(new ShaderDiagnostic(msg.Message, loc.Module, loc.Line, loc.Column));
            }
            else
            {
                errors.Add(new ShaderDiagnostic(msg.Message));
            }
        }

        if (errors is { Count: > 0 })
            throw new ShaderCompileException(errors);
        return module;
    }

    private static async Task SuppressScopeAsync(Task<GpuError?> task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Device-loss errors surface through compilation info or pipeline creation.
        }
    }

    private static IReadOnlyList<ShaderDiagnostic> DiagnosticsOf(Exception ex) =>
        ex is ShaderCompileException sce ? sce.Diagnostics : [new ShaderDiagnostic(ex.Message)];

    private string ObjectToken(object? value)
    {
        if (value is null) return "auto";
        var box = _ids.GetValue(value, _ => new IdentityBox(Interlocked.Increment(ref _nextId)));
        return $"#{box.Id}";
    }

    private string FingerprintCompute(ComputePipelineState state)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using var w = new Utf8JsonWriter(buffer);
        w.WriteStartObject();
        w.WriteString("layout", ObjectToken(state.Layout));
        if (state.Compute is { } c)
        {
            w.WritePropertyName("compute");
            w.WriteStartObject();
            if (c.EntryPoint is not null) w.WriteString("entryPoint", c.EntryPoint);
            WriteConstants(w, c.Constants);
            w.WriteEndObject();
        }
        w.WriteEndObject();
        w.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private string FingerprintRender(RenderPipelineState state)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using var w = new Utf8JsonWriter(buffer);
        w.WriteStartObject();
        w.WriteString("layout", ObjectToken(state.Layout));
        w.WritePropertyName("vertex");
        w.WriteStartObject();
        if (state.Vertex.EntryPoint is not null) w.WriteString("entryPoint", state.Vertex.EntryPoint);
        WriteConstants(w, state.Vertex.Constants);
        if (state.Vertex.Buffers is { } vbufs)
        {
            w.WritePropertyName("buffers");
            w.WriteStartArray();
            foreach (var b in vbufs)
            {
                if (b is null) { w.WriteNullValue(); continue; }
                w.WriteStartObject();
                w.WriteNumber("arrayStride", b.ArrayStride);
                w.WriteNumber("stepMode", (int)b.StepMode);
                w.WritePropertyName("attributes");
                w.WriteStartArray();
                foreach (var a in b.Attributes)
                {
                    w.WriteStartObject();
                    w.WriteNumber("format", (int)a.Format);
                    w.WriteNumber("offset", a.Offset);
                    w.WriteNumber("shaderLocation", a.ShaderLocation);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();

        if (state.Primitive is { } p)
        {
            w.WritePropertyName("primitive");
            w.WriteStartObject();
            w.WriteNumber("topology", (int)p.Topology);
            if (p.StripIndexFormat is { } sif) w.WriteNumber("stripIndexFormat", (int)sif);
            w.WriteNumber("frontFace", (int)p.FrontFace);
            w.WriteNumber("cullMode", (int)p.CullMode);
            w.WriteBoolean("unclippedDepth", p.UnclippedDepth);
            w.WriteEndObject();
        }

        if (state.DepthStencil is { } ds)
        {
            w.WritePropertyName("depthStencil");
            w.WriteStartObject();
            w.WriteNumber("format", (int)ds.Format);
            if (ds.DepthWriteEnabled is { } dwe) w.WriteBoolean("depthWriteEnabled", dwe);
            if (ds.DepthCompare is { } dc) w.WriteNumber("depthCompare", (int)dc);
            WriteStencilFace(w, "stencilFront", ds.StencilFront);
            WriteStencilFace(w, "stencilBack", ds.StencilBack);
            w.WriteNumber("stencilReadMask", ds.StencilReadMask);
            w.WriteNumber("stencilWriteMask", ds.StencilWriteMask);
            w.WriteNumber("depthBias", ds.DepthBias);
            w.WriteNumber("depthBiasSlopeScale", ds.DepthBiasSlopeScale);
            w.WriteNumber("depthBiasClamp", ds.DepthBiasClamp);
            w.WriteEndObject();
        }

        if (state.Multisample is { } ms)
        {
            w.WritePropertyName("multisample");
            w.WriteStartObject();
            w.WriteNumber("count", ms.Count);
            w.WriteNumber("mask", ms.Mask);
            w.WriteBoolean("alphaToCoverageEnabled", ms.AlphaToCoverageEnabled);
            w.WriteEndObject();
        }

        if (state.Fragment is { } f)
        {
            w.WritePropertyName("fragment");
            w.WriteStartObject();
            if (f.EntryPoint is not null) w.WriteString("entryPoint", f.EntryPoint);
            WriteConstants(w, f.Constants);
            w.WritePropertyName("targets");
            w.WriteStartArray();
            foreach (var t in f.Targets)
            {
                if (t is null) { w.WriteNullValue(); continue; }
                w.WriteStartObject();
                w.WriteNumber("format", (int)t.Format);
                w.WriteNumber("writeMask", (ulong)t.WriteMask);
                if (t.Blend is { } bl)
                {
                    w.WritePropertyName("blend");
                    w.WriteStartObject();
                    WriteBlendComponent(w, "color", bl.Color);
                    WriteBlendComponent(w, "alpha", bl.Alpha);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndObject();
        w.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteConstants(Utf8JsonWriter w, IReadOnlyDictionary<string, double>? constants)
    {
        if (constants is null || constants.Count == 0) return;
        w.WritePropertyName("constants");
        w.WriteStartObject();
        foreach (var kv in constants.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            w.WriteNumber(kv.Key, kv.Value);
        }
        w.WriteEndObject();
    }

    private static void WriteStencilFace(Utf8JsonWriter w, string name, GpuStencilFaceState? face)
    {
        if (face is null) return;
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteNumber("compare", (int)face.Compare);
        w.WriteNumber("failOp", (int)face.FailOp);
        w.WriteNumber("depthFailOp", (int)face.DepthFailOp);
        w.WriteNumber("passOp", (int)face.PassOp);
        w.WriteEndObject();
    }

    private static void WriteBlendComponent(Utf8JsonWriter w, string name, GpuBlendComponent c)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteNumber("operation", (int)c.Operation);
        w.WriteNumber("srcFactor", (int)c.SrcFactor);
        w.WriteNumber("dstFactor", (int)c.DstFactor);
        w.WriteEndObject();
    }
}
