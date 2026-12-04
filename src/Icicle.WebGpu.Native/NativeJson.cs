using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Icicle.Gpu;

namespace Icicle.WebGpu.Native;

/// <summary>Reflection-free JSON encoders and decoders for icicle_webgpu descriptors and query payloads.</summary>
internal static class NativeJson
{
    [ThreadStatic]
    private static ArrayBufferWriter<byte>? s_buffer;

    private static string BuildJson(Action<Utf8JsonWriter> write)
    {
        var buf = s_buffer ??= new ArrayBufferWriter<byte>(512);
        buf.ResetWrittenCount();
        using var w = new Utf8JsonWriter(buf);
        write(w);
        w.Flush();
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    internal static string FormatHex(ulong handle) =>
        string.Concat("0x", handle.ToString("x", CultureInfo.InvariantCulture));

    internal static ulong ParseHex(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var span = text.AsSpan();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            span = span.Slice(2);
        return ulong.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var val) ? val : 0;
    }

    internal static string WriteRequestDeviceDescriptor(GpuDeviceDescriptor? desc)
    {
        if (desc is null) return "{}";
        return BuildJson(w =>
        {
            w.WriteStartObject();
            if (!string.IsNullOrEmpty(desc.Label))
                w.WriteString("label", desc.Label);
            if (desc.RequiredFeatures is { Count: > 0 } feats)
            {
                w.WritePropertyName("requiredFeatures");
                w.WriteStartArray();
                for (var i = 0; i < feats.Count; i++) w.WriteStringValue(feats[i]);
                w.WriteEndArray();
            }
            if (desc.RequiredLimits is { Count: > 0 } limits)
            {
                w.WritePropertyName("requiredLimits");
                w.WriteStartObject();
                foreach (var kv in limits) w.WriteNumber(kv.Key, kv.Value);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        });
    }

    internal static string WriteTextureDescriptor(GpuTextureDescriptor desc) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("label", desc.Label);
        w.WriteNumber("width", desc.Size.Width);
        w.WriteNumber("height", desc.Size.Height);
        w.WriteNumber("depthOrArrayLayers", desc.Size.DepthOrArrayLayers);
        w.WriteNumber("mipLevelCount", desc.MipLevelCount);
        w.WriteNumber("sampleCount", desc.SampleCount);
        w.WriteString("dimension", desc.Dimension.ToWebGpuString());
        w.WriteString("format", desc.Format.ToWebGpuString());
        w.WriteNumber("usage", (ulong)desc.Usage);
        if (desc.ViewFormats is { Count: > 0 } vf)
        {
            w.WritePropertyName("viewFormats");
            w.WriteStartArray();
            for (var i = 0; i < vf.Count; i++) w.WriteStringValue(vf[i].ToWebGpuString());
            w.WriteEndArray();
        }
        w.WriteEndObject();
    });

    internal static string WriteSamplerDescriptor(GpuSamplerDescriptor? desc)
    {
        if (desc is null) return "{}";
        return BuildJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("label", desc.Label);
            w.WriteString("addressModeU", desc.AddressModeU.ToWebGpuString());
            w.WriteString("addressModeV", desc.AddressModeV.ToWebGpuString());
            w.WriteString("addressModeW", desc.AddressModeW.ToWebGpuString());
            w.WriteString("magFilter", desc.MagFilter.ToWebGpuString());
            w.WriteString("minFilter", desc.MinFilter.ToWebGpuString());
            w.WriteString("mipmapFilter", desc.MipmapFilter.ToWebGpuString());
            w.WriteNumber("lodMinClamp", desc.LodMinClamp);
            w.WriteNumber("lodMaxClamp", desc.LodMaxClamp);
            if (desc.Compare is { } cmp) w.WriteString("compare", cmp.ToWebGpuString());
            w.WriteNumber("maxAnisotropy", desc.MaxAnisotropy);
            w.WriteEndObject();
        });
    }

    internal static string WriteBindGroupLayoutDescriptor(GpuBindGroupLayoutDescriptor desc) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("label", desc.Label);
        w.WritePropertyName("entries");
        w.WriteStartArray();
        for (var i = 0; i < desc.Entries.Count; i++)
        {
            var e = desc.Entries[i];
            w.WriteStartObject();
            w.WriteNumber("binding", e.Binding);
            w.WriteNumber("visibility", (ulong)e.Visibility);
            if (e.Buffer is { } b)
            {
                w.WritePropertyName("buffer");
                w.WriteStartObject();
                w.WriteString("type", b.Type.ToWebGpuString());
                w.WriteBoolean("hasDynamicOffset", b.HasDynamicOffset);
                w.WriteNumber("minBindingSize", b.MinBindingSize);
                w.WriteEndObject();
            }
            if (e.Sampler is { } sm)
            {
                w.WritePropertyName("sampler");
                w.WriteStartObject();
                w.WriteString("type", sm.Type.ToWebGpuString());
                w.WriteEndObject();
            }
            if (e.Texture is { } tx)
            {
                w.WritePropertyName("texture");
                w.WriteStartObject();
                w.WriteString("sampleType", tx.SampleType.ToWebGpuString());
                w.WriteString("viewDimension", tx.ViewDimension.ToWebGpuString());
                w.WriteBoolean("multisampled", tx.Multisampled);
                w.WriteEndObject();
            }
            if (e.StorageTexture is { } st)
            {
                w.WritePropertyName("storageTexture");
                w.WriteStartObject();
                w.WriteString("access", st.Access.ToWebGpuString());
                w.WriteString("format", st.Format.ToWebGpuString());
                w.WriteString("viewDimension", st.ViewDimension.ToWebGpuString());
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    });

    internal static string WriteComputePipelineDescriptor(
        GpuComputePipelineDescriptor desc,
        ulong layoutHandle,
        ulong moduleHandle) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("label", desc.Label);
        if (layoutHandle != 0) w.WriteString("layout", FormatHex(layoutHandle));
        w.WritePropertyName("compute");
        w.WriteStartObject();
        w.WriteString("module", FormatHex(moduleHandle));
        if (!string.IsNullOrEmpty(desc.Compute.EntryPoint))
            w.WriteString("entryPoint", desc.Compute.EntryPoint);
        WriteConstants(w, desc.Compute.Constants);
        w.WriteEndObject();
        w.WriteEndObject();
    });

    internal static string WriteRenderPipelineDescriptor(
        GpuRenderPipelineDescriptor desc,
        ulong layoutHandle,
        ulong vertexModuleHandle,
        ulong fragmentModuleHandle) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("label", desc.Label);
        if (layoutHandle != 0) w.WriteString("layout", FormatHex(layoutHandle));

        w.WritePropertyName("vertex");
        w.WriteStartObject();
        w.WriteString("module", FormatHex(vertexModuleHandle));
        if (!string.IsNullOrEmpty(desc.Vertex.EntryPoint))
            w.WriteString("entryPoint", desc.Vertex.EntryPoint);
        WriteConstants(w, desc.Vertex.Constants);
        if (desc.Vertex.Buffers is { } vbufs)
        {
            w.WritePropertyName("buffers");
            w.WriteStartArray();
            for (var i = 0; i < vbufs.Count; i++)
            {
                var b = vbufs[i];
                if (b is null) { w.WriteNullValue(); continue; }
                w.WriteStartObject();
                w.WriteNumber("arrayStride", b.ArrayStride);
                w.WriteString("stepMode", b.StepMode.ToWebGpuString());
                w.WritePropertyName("attributes");
                w.WriteStartArray();
                for (var a = 0; a < b.Attributes.Count; a++)
                {
                    var attr = b.Attributes[a];
                    w.WriteStartObject();
                    w.WriteString("format", attr.Format.ToWebGpuString());
                    w.WriteNumber("offset", attr.Offset);
                    w.WriteNumber("shaderLocation", attr.ShaderLocation);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();

        if (desc.Primitive is { } pr)
        {
            w.WritePropertyName("primitive");
            w.WriteStartObject();
            w.WriteString("topology", pr.Topology.ToWebGpuString());
            if (pr.StripIndexFormat is { } sif) w.WriteString("stripIndexFormat", sif.ToWebGpuString());
            w.WriteString("frontFace", pr.FrontFace.ToWebGpuString());
            w.WriteString("cullMode", pr.CullMode.ToWebGpuString());
            w.WriteBoolean("unclippedDepth", pr.UnclippedDepth);
            w.WriteEndObject();
        }

        if (desc.DepthStencil is { } ds)
        {
            w.WritePropertyName("depthStencil");
            w.WriteStartObject();
            w.WriteString("format", ds.Format.ToWebGpuString());
            if (ds.DepthWriteEnabled is { } dwe) w.WriteBoolean("depthWriteEnabled", dwe);
            if (ds.DepthCompare is { } dc) w.WriteString("depthCompare", dc.ToWebGpuString());
            WriteStencilFace(w, "stencilFront", ds.StencilFront);
            WriteStencilFace(w, "stencilBack", ds.StencilBack);
            w.WriteNumber("stencilReadMask", ds.StencilReadMask);
            w.WriteNumber("stencilWriteMask", ds.StencilWriteMask);
            w.WriteNumber("depthBias", ds.DepthBias);
            w.WriteNumber("depthBiasSlopeScale", ds.DepthBiasSlopeScale);
            w.WriteNumber("depthBiasClamp", ds.DepthBiasClamp);
            w.WriteEndObject();
        }

        if (desc.Multisample is { } ms)
        {
            w.WritePropertyName("multisample");
            w.WriteStartObject();
            w.WriteNumber("count", ms.Count);
            w.WriteNumber("mask", ms.Mask);
            w.WriteBoolean("alphaToCoverageEnabled", ms.AlphaToCoverageEnabled);
            w.WriteEndObject();
        }

        if (desc.Fragment is { } fg)
        {
            w.WritePropertyName("fragment");
            w.WriteStartObject();
            w.WriteString("module", FormatHex(fragmentModuleHandle));
            if (!string.IsNullOrEmpty(fg.EntryPoint))
                w.WriteString("entryPoint", fg.EntryPoint);
            WriteConstants(w, fg.Constants);
            w.WritePropertyName("targets");
            w.WriteStartArray();
            for (var i = 0; i < fg.Targets.Count; i++)
            {
                var t = fg.Targets[i];
                if (t is null) { w.WriteNullValue(); continue; }
                w.WriteStartObject();
                w.WriteString("format", t.Format.ToWebGpuString());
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
    });

    internal static string WriteRenderBundleEncoderDescriptor(GpuRenderBundleEncoderDescriptor desc) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("label", desc.Label);
        w.WritePropertyName("colorFormats");
        w.WriteStartArray();
        for (var i = 0; i < desc.ColorFormats.Count; i++)
        {
            if (desc.ColorFormats[i] is { } cf) w.WriteStringValue(cf.ToWebGpuString());
            else w.WriteNullValue();
        }
        w.WriteEndArray();
        if (desc.DepthStencilFormat is { } dsf)
            w.WriteString("depthStencilFormat", dsf.ToWebGpuString());
        w.WriteNumber("sampleCount", desc.SampleCount);
        w.WriteBoolean("depthReadOnly", desc.DepthReadOnly);
        w.WriteBoolean("stencilReadOnly", desc.StencilReadOnly);
        w.WriteEndObject();
    });

    internal static string WriteViewFormats(IReadOnlyList<GpuTextureFormat>? formats)
    {
        if (formats is null || formats.Count == 0) return "[]";
        return BuildJson(w =>
        {
            w.WriteStartArray();
            for (var i = 0; i < formats.Count; i++) w.WriteStringValue(formats[i].ToWebGpuString());
            w.WriteEndArray();
        });
    }

    internal static (ulong Handle, GpuAdapterInfo Info, HashSet<string> Features, GpuLimits Limits) ParseAdapter(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return (
            ParseHex(GetString(root, "handle")),
            ParseAdapterInfo(root.GetProperty("info")),
            ParseFeatures(root.GetProperty("features")),
            ParseLimits(root.GetProperty("limits")));
    }

    internal static (ulong Handle, ulong State, ulong Queue, double TimestampPeriod, HashSet<string> Features, GpuLimits Limits, GpuAdapterInfo Info) ParseDevice(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return (
            ParseHex(GetString(root, "handle")),
            ParseHex(GetString(root, "state")),
            ParseHex(GetString(root, "queue")),
            root.TryGetProperty("timestampPeriod", out var tp) && tp.ValueKind == JsonValueKind.Number ? tp.GetDouble() : 1.0,
            ParseFeatures(root.GetProperty("features")),
            ParseLimits(root.GetProperty("limits")),
            ParseAdapterInfo(root.GetProperty("info")));
    }

    internal static NativeVulkanHandles? ParseVulkanHandles(string json)
    {
        if (string.IsNullOrEmpty(json) || json == "null") return null;
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) return null;
        return new NativeVulkanHandles(
            GetString(r, "instance"),
            GetString(r, "physicalDevice"),
            GetString(r, "device"),
            GetString(r, "queue"),
            GetU32(r, "queueFamilyIndex"),
            GetString(r, "getInstanceProcAddr"),
            GetString(r, "getDeviceProcAddr"));
    }

    internal readonly record struct AsyncPollResult(bool Done, bool Ok, uint Status, uint ErrorType, string Message, bool Aborted = false);

    internal static AsyncPollResult ParseAsyncPoll(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new AsyncPollResult(
            GetBool(r, "done"),
            GetBool(r, "ok"),
            GetU32(r, "status"),
            GetU32(r, "errorType"),
            GetString(r, "message"));
    }

    internal static List<GpuError> ParseErrors(string json)
    {
        var list = new List<GpuError>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var typeStr = GetString(item, "type");
            var errType = typeStr switch
            {
                "out-of-memory" => GpuErrorType.OutOfMemory,
                "internal" => GpuErrorType.Internal,
                _ => GpuErrorType.Validation,
            };
            list.Add(new GpuError(errType, GetString(item, "message")));
        }
        return list;
    }

    internal static GpuDeviceLostInfo? ParseLost(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!GetBool(r, "lost")) return null;
        var reason = string.Equals(GetString(r, "reason"), "destroyed", StringComparison.Ordinal)
            ? GpuDeviceLostReason.Destroyed
            : GpuDeviceLostReason.Unknown;
        return new GpuDeviceLostInfo(reason, GetString(r, "message"));
    }

    internal static (ulong Handle, uint Width, uint Height, GpuTextureFormat Format, GpuTextureUsage Usage) ParseSurfaceTexture(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return (
            ParseHex(GetString(r, "handle")),
            GetU32(r, "width"),
            GetU32(r, "height"),
            GpuEnumExtensions.ParseTextureFormat(GetString(r, "format")),
            (GpuTextureUsage)GetU64(r, "usage"));
    }

    private static HashSet<string> ParseFeatures(JsonElement arr)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (arr.ValueKind != JsonValueKind.Array) return set;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                set.Add(s);
        }
        return set;
    }

    private static GpuAdapterInfo ParseAdapterInfo(JsonElement el) => new()
    {
        Vendor = GetString(el, "vendor"),
        Architecture = GetString(el, "architecture"),
        Device = GetString(el, "device"),
        Description = GetString(el, "description"),
        SubgroupMinSize = GetU32(el, "subgroupMinSize"),
        SubgroupMaxSize = GetU32(el, "subgroupMaxSize"),
        IsFallbackAdapter = GetBool(el, "isFallbackAdapter"),
    };

    private static GpuLimits ParseLimits(JsonElement el) => new()
    {
        MaxTextureDimension1D = GetU32(el, "maxTextureDimension1D", 8192),
        MaxTextureDimension2D = GetU32(el, "maxTextureDimension2D", 8192),
        MaxTextureDimension3D = GetU32(el, "maxTextureDimension3D", 2048),
        MaxTextureArrayLayers = GetU32(el, "maxTextureArrayLayers", 256),
        MaxBindGroups = GetU32(el, "maxBindGroups", 4),
        MaxBindGroupsPlusVertexBuffers = GetU32(el, "maxBindGroupsPlusVertexBuffers", 24),
        MaxBindingsPerBindGroup = GetU32(el, "maxBindingsPerBindGroup", 1000),
        MaxDynamicUniformBuffersPerPipelineLayout = GetU32(el, "maxDynamicUniformBuffersPerPipelineLayout", 8),
        MaxDynamicStorageBuffersPerPipelineLayout = GetU32(el, "maxDynamicStorageBuffersPerPipelineLayout", 4),
        MaxSampledTexturesPerShaderStage = GetU32(el, "maxSampledTexturesPerShaderStage", 16),
        MaxSamplersPerShaderStage = GetU32(el, "maxSamplersPerShaderStage", 16),
        MaxStorageBuffersPerShaderStage = GetU32(el, "maxStorageBuffersPerShaderStage", 8),
        MaxStorageTexturesPerShaderStage = GetU32(el, "maxStorageTexturesPerShaderStage", 4),
        MaxUniformBuffersPerShaderStage = GetU32(el, "maxUniformBuffersPerShaderStage", 12),
        MaxUniformBufferBindingSize = GetU64(el, "maxUniformBufferBindingSize", 65536),
        MaxStorageBufferBindingSize = GetU64(el, "maxStorageBufferBindingSize", 134217728),
        MinUniformBufferOffsetAlignment = GetU32(el, "minUniformBufferOffsetAlignment", 256),
        MinStorageBufferOffsetAlignment = GetU32(el, "minStorageBufferOffsetAlignment", 256),
        MaxVertexBuffers = GetU32(el, "maxVertexBuffers", 8),
        MaxBufferSize = GetU64(el, "maxBufferSize", 268435456),
        MaxVertexAttributes = GetU32(el, "maxVertexAttributes", 16),
        MaxVertexBufferArrayStride = GetU32(el, "maxVertexBufferArrayStride", 2048),
        MaxInterStageShaderVariables = GetU32(el, "maxInterStageShaderVariables", 16),
        MaxColorAttachments = GetU32(el, "maxColorAttachments", 8),
        MaxColorAttachmentBytesPerSample = GetU32(el, "maxColorAttachmentBytesPerSample", 32),
        MaxComputeWorkgroupStorageSize = GetU32(el, "maxComputeWorkgroupStorageSize", 16384),
        MaxComputeInvocationsPerWorkgroup = GetU32(el, "maxComputeInvocationsPerWorkgroup", 256),
        MaxComputeWorkgroupSizeX = GetU32(el, "maxComputeWorkgroupSizeX", 256),
        MaxComputeWorkgroupSizeY = GetU32(el, "maxComputeWorkgroupSizeY", 256),
        MaxComputeWorkgroupSizeZ = GetU32(el, "maxComputeWorkgroupSizeZ", 64),
        MaxComputeWorkgroupsPerDimension = GetU32(el, "maxComputeWorkgroupsPerDimension", 65535),
        MaxStorageBuffersInVertexStage = GetU32(el, "maxStorageBuffersInVertexStage", 8),
        MaxStorageBuffersInFragmentStage = GetU32(el, "maxStorageBuffersInFragmentStage", 8),
        MaxStorageTexturesInVertexStage = GetU32(el, "maxStorageTexturesInVertexStage", 4),
        MaxStorageTexturesInFragmentStage = GetU32(el, "maxStorageTexturesInFragmentStage", 4),
    };

    private static void WriteConstants(Utf8JsonWriter w, IReadOnlyDictionary<string, double>? constants)
    {
        if (constants is null || constants.Count == 0) return;
        w.WritePropertyName("constants");
        w.WriteStartObject();
        foreach (var kv in constants) w.WriteNumber(kv.Key, kv.Value);
        w.WriteEndObject();
    }

    private static void WriteStencilFace(Utf8JsonWriter w, string name, GpuStencilFaceState? face)
    {
        if (face is null) return;
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("compare", face.Compare.ToWebGpuString());
        w.WriteString("failOp", face.FailOp.ToWebGpuString());
        w.WriteString("depthFailOp", face.DepthFailOp.ToWebGpuString());
        w.WriteString("passOp", face.PassOp.ToWebGpuString());
        w.WriteEndObject();
    }

    private static void WriteBlendComponent(Utf8JsonWriter w, string name, GpuBlendComponent c)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("operation", c.Operation.ToWebGpuString());
        w.WriteString("srcFactor", c.SrcFactor.ToWebGpuString());
        w.WriteString("dstFactor", c.DstFactor.ToWebGpuString());
        w.WriteEndObject();
    }

    private static string GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static bool GetBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False && prop.GetBoolean();

    private static uint GetU32(JsonElement el, string name, uint fallback = 0) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetUInt32(out var v)
            ? v
            : fallback;

    private static ulong GetU64(JsonElement el, string name, ulong fallback = 0) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetUInt64(out var v)
            ? v
            : fallback;
}
