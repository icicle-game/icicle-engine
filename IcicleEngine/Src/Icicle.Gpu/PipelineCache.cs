using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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
/// <see cref="Dispose"/> releases every pipeline and shader module it made.
/// </summary>
public sealed class PipelineCache : IDisposable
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

    private readonly struct ShaderHash(ulong h0, ulong h1, ulong h2, ulong h3) : IEquatable<ShaderHash>
    {
        private readonly ulong _h0 = h0;
        private readonly ulong _h1 = h1;
        private readonly ulong _h2 = h2;
        private readonly ulong _h3 = h3;

        public static ShaderHash Compute(ReadOnlySpan<char> text)
        {
            var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
            if (maxBytes <= 1024)
            {
                Span<byte> stack = stackalloc byte[maxBytes];
                var written = Encoding.UTF8.GetBytes(text, stack);
                return ComputeUtf8(stack[..written]);
            }

            var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                var written = Encoding.UTF8.GetBytes(text, rented);
                return ComputeUtf8(rented.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public static ShaderHash ComputeUtf8(ReadOnlySpan<byte> utf8)
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(utf8, digest);
            return new ShaderHash(
                BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]),
                BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]),
                BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]),
                BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]));
        }

        public bool Equals(ShaderHash other) =>
            _h0 == other._h0 && _h1 == other._h1 && _h2 == other._h2 && _h3 == other._h3;

        public override bool Equals(object? obj) => obj is ShaderHash other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_h0, _h1, _h2, _h3);
    }

    private readonly record struct PipelineIdentity(
        ShaderHash Shader,
        ShaderHash Fallback,
        bool HasFallback,
        ShaderHash Descriptor);

    private sealed class Bucket<TState, TPipeline>(
        Func<TState, IGpuShaderModule, Task<TPipeline>> create,
        Func<TState, ShaderHash> fingerprint)
        where TPipeline : class, IDisposable
    {
        public Dictionary<string, CachedPipeline<TPipeline>> Entries { get; } = new(StringComparer.Ordinal);
        public List<KeyValuePair<string, CachedPipeline<TPipeline>>> Order { get; } = [];
        public Dictionary<PipelineIdentity, CachedPipeline<TPipeline>> Shared { get; } = [];
        public Func<TState, IGpuShaderModule, Task<TPipeline>> Create { get; } = create;
        public Func<TState, ShaderHash> Fingerprint { get; } = fingerprint;
    }

    // A shader module and the builds still using it. Ending the session marks it released; whichever of the session
    // and its last build comes last disposes it, so a build never hands native code a released module. Guarded by _sync.
    private sealed class CachedModule(IGpuShaderModule module)
    {
        public IGpuShaderModule Module { get; } = module;
        public int Builds;
        public bool Released;
    }

    private const string SessionEnded = "The GPU Session ended before the pipeline was built.";

    private readonly IGpuDevice _device;
    private readonly Lock _sync = new();
    private readonly Dictionary<ShaderHash, CachedModule> _modules = [];
    private readonly ConditionalWeakTable<object, IdentityBox> _ids = new();
    private readonly HashSet<Task> _pending = [];
    private long _nextId;
    private bool _disposed;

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

    /// <summary>Whether any requested pipeline is still being built.</summary>
    public bool HasPending
    {
        get
        {
            lock (_sync) return _pending.Count > 0;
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

    /// <summary>Releases every pipeline and shader module this cache made and forgets every entry.</summary>
    public void Dispose()
    {
        var owned = new List<IDisposable>();
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            Forget(_renders, owned);
            Forget(_computes, owned);
            foreach (var module in _modules.Values)
            {
                module.Released = true;
                if (module.Builds == 0) owned.Add(module.Module);
            }
            _modules.Clear();
        }
        List<Exception>? errors = null;
        foreach (var o in owned)
        {
            try { o.Dispose(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        GpuSession.ThrowCollected(errors);
    }

    private static void Forget<TState, TPipeline>(Bucket<TState, TPipeline> bucket, List<IDisposable> owned)
        where TPipeline : class, IDisposable
    {
        foreach (var entry in bucket.Entries.Values.Distinct())
        {
            if (entry.Pipeline is { } pipeline) owned.Add(pipeline);
        }
        bucket.Entries.Clear();
        bucket.Order.Clear();
        bucket.Shared.Clear();
    }

    private CachedPipeline<TPipeline> Request<TState, TPipeline>(
        Bucket<TState, TPipeline> bucket,
        string key,
        Func<ShaderSource> shaderFactory,
        TState descriptor,
        ShaderSource? fallback)
        where TPipeline : class, IDisposable
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (bucket.Entries.TryGetValue(key, out var existing))
                return existing;
        }

        ShaderSource? source = null;
        Exception? linkError = null;
        PipelineIdentity? identity = null;
        ShaderHash sourceHash = default;
        ShaderHash fallbackHash = default;
        try
        {
            source = shaderFactory();
            sourceHash = ShaderHash.Compute(source.Code);
            if (fallback is not null)
                fallbackHash = ShaderHash.Compute(fallback.Code);
            identity = new PipelineIdentity(sourceHash, fallbackHash, fallback is not null, bucket.Fingerprint(descriptor));
        }
        catch (Exception ex)
        {
            linkError = ex;
        }

        CachedPipeline<TPipeline> entry;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (bucket.Entries.TryGetValue(key, out var existing))
                return existing;

            if (identity is { } id && bucket.Shared.TryGetValue(id, out var twin))
            {
                bucket.Entries.Add(key, twin);
                bucket.Order.Add(new KeyValuePair<string, CachedPipeline<TPipeline>>(key, twin));
                return twin;
            }

            entry = new CachedPipeline<TPipeline>();
            bucket.Entries.Add(key, entry);
            bucket.Order.Add(new KeyValuePair<string, CachedPipeline<TPipeline>>(key, entry));
            if (identity is { } idToAdd)
                bucket.Shared.Add(idToAdd, entry);
        }

        var job = BuildAsync(bucket, entry, source, sourceHash, linkError, descriptor, fallback, fallbackHash);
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
        ShaderHash sourceHash,
        Exception? linkError,
        TState descriptor,
        ShaderSource? fallback,
        ShaderHash fallbackHash)
        where TPipeline : class, IDisposable
    {
        try
        {
            if (linkError is not null)
                throw linkError;
            Settle(entry, await CreateAsync(bucket, descriptor, source!, sourceHash).ConfigureAwait(false), PipelineStatus.Ready);
        }
        catch (Exception ex)
        {
            var diagnostics = DiagnosticsOf(ex);
            if (!Fail(entry, diagnostics) || fallback is null)
                return;
            try
            {
                Settle(entry, await CreateAsync(bucket, descriptor, fallback, fallbackHash).ConfigureAwait(false), PipelineStatus.Failed);
            }
            catch (Exception fbEx)
            {
                Fail(entry, [.. diagnostics, .. DiagnosticsOf(fbEx)]);
            }
        }
    }

    // Hands the pipeline to the entry, or releases it when the session ended while it was being built.
    private void Settle<TPipeline>(CachedPipeline<TPipeline> entry, TPipeline pipeline, PipelineStatus status)
        where TPipeline : class, IDisposable
    {
        lock (_sync)
        {
            if (!_disposed)
            {
                entry.Pipeline = pipeline;
                entry.Status = status;
                return;
            }
        }
        pipeline.Dispose();
        throw new ObjectDisposedException(nameof(PipelineCache), SessionEnded);
    }

    // Marks the entry failed; false when the session has ended, whatever the failure was.
    private bool Fail<TPipeline>(CachedPipeline<TPipeline> entry, IReadOnlyList<ShaderDiagnostic> diagnostics)
        where TPipeline : class
    {
        lock (_sync)
        {
            entry.Status = PipelineStatus.Failed;
            entry.Diagnostics = _disposed ? [new ShaderDiagnostic(SessionEnded)] : diagnostics;
            return !_disposed;
        }
    }

    private void ThrowIfEnded()
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PipelineCache), SessionEnded);
        }
    }

    private async Task<TPipeline> CreateAsync<TState, TPipeline>(
        Bucket<TState, TPipeline> bucket,
        TState descriptor,
        ShaderSource shader,
        ShaderHash hash)
        where TPipeline : class, IDisposable
    {
        var module = Use(shader, hash);
        try
        {
            await CompileAsync(module.Module, shader).ConfigureAwait(false);
            return await bucket.Create(descriptor, module.Module).ConfigureAwait(false);
        }
        finally
        {
            Leave(module);
        }
    }

    private CachedModule Use(ShaderSource shader, ShaderHash hash)
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PipelineCache), SessionEnded);
            if (!_modules.TryGetValue(hash, out var cached))
            {
                IGpuShaderModule made;
                // Native devices push their own validation error scope inside CreateShaderModule to feed GetCompilationInfoAsync.
                if (GpuUnwrap.Unwrap<IGpuDevice>(_device) is INativeGpuDevice)
                {
                    made = _device.CreateShaderModule(new GpuShaderModuleDescriptor { Code = shader.Code });
                }
                else
                {
                    _device.PushErrorScope(GpuErrorFilter.Validation);
                    made = _device.CreateShaderModule(new GpuShaderModuleDescriptor { Code = shader.Code });
                    _ = SuppressScopeAsync(_device.PopErrorScopeAsync());
                }
                _modules.Add(hash, cached = new CachedModule(made));
            }
            cached.Builds++;
            return cached;
        }
    }

    private void Leave(CachedModule module)
    {
        lock (_sync)
        {
            if (--module.Builds > 0 || !module.Released) return;
        }
        module.Module.Dispose();
    }

    private async Task CompileAsync(IGpuShaderModule module, ShaderSource shader)
    {
        var info = await module.GetCompilationInfoAsync().ConfigureAwait(false);
        ThrowIfEnded();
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

    private ShaderHash FingerprintCompute(ComputePipelineState state)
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
        return ShaderHash.ComputeUtf8(buffer.WrittenSpan);
    }

    private ShaderHash FingerprintRender(RenderPipelineState state)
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
        return ShaderHash.ComputeUtf8(buffer.WrittenSpan);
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
