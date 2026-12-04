using System.Buffers;
using System.Text;
using System.Text.Json;
using Icicle.Gpu;

namespace Icicle.Host.Browser;

/// <summary>Reflection-free JSON encoders and decoders for browser WebGPU descriptors and queries.</summary>
public static class BrowserGpuJson
{
    [ThreadStatic]
    private static ArrayBufferWriter<byte>? t_buffer;

    private static string BuildJson(Action<Utf8JsonWriter> write)
    {
        var buf = t_buffer ??= new ArrayBufferWriter<byte>(512);
        buf.ResetWrittenCount();
        using var w = new Utf8JsonWriter(buf);
        write(w);
        w.Flush();
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    public static string WriteDeviceDescriptor(GpuDeviceDescriptor? desc)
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

    public static string WriteTextureDescriptor(GpuTextureDescriptor desc) => BuildJson(w =>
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

    public static string WriteTextureViewDescriptor(GpuTextureViewDescriptor? desc)
    {
        if (desc is null) return string.Empty;
        return BuildJson(w =>
        {
            w.WriteStartObject();
            if (!string.IsNullOrEmpty(desc.Label)) w.WriteString("label", desc.Label);
            if (desc.Format is { } fmt) w.WriteString("format", fmt.ToWebGpuString());
            if (desc.Dimension is { } dim) w.WriteString("dimension", dim.ToWebGpuString());
            w.WriteNumber("baseMipLevel", desc.BaseMipLevel);
            if (desc.MipLevelCount is { } mlc) w.WriteNumber("mipLevelCount", mlc);
            w.WriteNumber("baseArrayLayer", desc.BaseArrayLayer);
            if (desc.ArrayLayerCount is { } alc) w.WriteNumber("arrayLayerCount", alc);
            w.WriteString("aspect", desc.Aspect.ToWebGpuString());
            if (desc.Usage != GpuTextureUsage.None) w.WriteNumber("usage", (ulong)desc.Usage);
            w.WriteEndObject();
        });
    }

    public static string WriteSamplerDescriptor(GpuSamplerDescriptor? desc)
    {
        if (desc is null) return string.Empty;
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

    public static string WriteBindGroupLayoutDescriptor(GpuBindGroupLayoutDescriptor desc) => BuildJson(w =>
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

    internal static string WriteBindGroupDescriptor(
        string label,
        int layoutHandle,
        IReadOnlyList<GpuBindGroupEntry> entries,
        Func<IGpuBuffer, int> bufferHandle,
        Func<IGpuSampler, int> samplerHandle,
        Func<IGpuTextureView, int> viewHandle) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("label", label);
        w.WriteNumber("layout", layoutHandle);
        w.WritePropertyName("entries");
        w.WriteStartArray();
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            w.WriteStartObject();
            w.WriteNumber("binding", e.Binding);
            if (e.Buffer is not null)
            {
                w.WriteNumber("buffer", bufferHandle(e.Buffer));
                w.WriteNumber("offset", e.Offset);
                if (e.Size is { } sz) w.WriteNumber("size", sz);
            }
            else if (e.Sampler is not null)
            {
                w.WriteNumber("sampler", samplerHandle(e.Sampler));
            }
            else if (e.TextureView is not null)
            {
                w.WriteNumber("textureView", viewHandle(e.TextureView));
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    });

    public static string WriteComputePipelineDescriptor(
        GpuComputePipelineDescriptor desc,
        int layoutHandle,
        int moduleHandle) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("label", desc.Label);
        if (layoutHandle != 0) w.WriteNumber("layout", layoutHandle);
        w.WritePropertyName("compute");
        w.WriteStartObject();
        w.WriteNumber("module", moduleHandle);
        if (!string.IsNullOrEmpty(desc.Compute.EntryPoint))
            w.WriteString("entryPoint", desc.Compute.EntryPoint);
        WriteConstants(w, desc.Compute.Constants);
        w.WriteEndObject();
        w.WriteEndObject();
    });

    public static string WriteRenderPipelineDescriptor(
        GpuRenderPipelineDescriptor desc,
        int layoutHandle,
        int vertexModuleHandle,
        int fragmentModuleHandle) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("label", desc.Label);
        if (layoutHandle != 0) w.WriteNumber("layout", layoutHandle);

        w.WritePropertyName("vertex");
        w.WriteStartObject();
        w.WriteNumber("module", vertexModuleHandle);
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
            w.WriteNumber("module", fragmentModuleHandle);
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

    public static string WriteRenderBundleEncoderDescriptor(GpuRenderBundleEncoderDescriptor desc) => BuildJson(w =>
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

    internal static string WriteRenderPassDescriptor(
        GpuRenderPassDescriptor desc,
        Func<IGpuTextureView, int> viewHandle,
        Func<IGpuQuerySet, int> queryHandle) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("label", desc.Label);
        w.WritePropertyName("colorAttachments");
        w.WriteStartArray();
        for (var i = 0; i < desc.ColorAttachments.Count; i++)
        {
            var a = desc.ColorAttachments[i];
            if (a.View is null) { w.WriteNullValue(); continue; }
            w.WriteStartObject();
            w.WriteNumber("view", viewHandle(a.View));
            if (a.ResolveTarget is not null) w.WriteNumber("resolveTarget", viewHandle(a.ResolveTarget));
            if (a.DepthSlice is { } slice) w.WriteNumber("depthSlice", slice);
            w.WriteString("loadOp", a.LoadOp.ToWebGpuString());
            w.WriteString("storeOp", a.StoreOp.ToWebGpuString());
            if (a.ClearValue is { } cv)
            {
                w.WritePropertyName("clearValue");
                w.WriteStartObject();
                w.WriteNumber("r", cv.R);
                w.WriteNumber("g", cv.G);
                w.WriteNumber("b", cv.B);
                w.WriteNumber("a", cv.A);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();

        if (desc.DepthStencilAttachment is { } ds)
        {
            w.WritePropertyName("depthStencilAttachment");
            w.WriteStartObject();
            w.WriteNumber("view", viewHandle(ds.View));
            if (ds.DepthClearValue is { } dcv) w.WriteNumber("depthClearValue", dcv);
            if (ds.DepthLoadOp is { } dlo) w.WriteString("depthLoadOp", dlo.ToWebGpuString());
            if (ds.DepthStoreOp is { } dso) w.WriteString("depthStoreOp", dso.ToWebGpuString());
            w.WriteBoolean("depthReadOnly", ds.DepthReadOnly);
            w.WriteNumber("stencilClearValue", ds.StencilClearValue);
            if (ds.StencilLoadOp is { } slo) w.WriteString("stencilLoadOp", slo.ToWebGpuString());
            if (ds.StencilStoreOp is { } sso) w.WriteString("stencilStoreOp", sso.ToWebGpuString());
            w.WriteBoolean("stencilReadOnly", ds.StencilReadOnly);
            w.WriteEndObject();
        }

        if (desc.OcclusionQuerySet is not null)
            w.WriteNumber("occlusionQuerySet", queryHandle(desc.OcclusionQuerySet));

        if (desc.TimestampWrites is { } ts)
            WriteTimestampWrites(w, ts, queryHandle);

        w.WriteEndObject();
    });

    internal static string WriteComputePassDescriptor(
        GpuComputePassDescriptor? desc,
        Func<IGpuQuerySet, int> queryHandle)
    {
        if (desc is null) return string.Empty;
        return BuildJson(w =>
        {
            w.WriteStartObject();
            if (!string.IsNullOrEmpty(desc.Label)) w.WriteString("label", desc.Label);
            if (desc.TimestampWrites is { } ts) WriteTimestampWrites(w, ts, queryHandle);
            w.WriteEndObject();
        });
    }

    internal static string WriteCopyBufferToTexture(
        int srcBuf,
        in GpuTexelCopyBufferInfo src,
        int dstTex,
        in GpuTexelCopyTextureInfo dst,
        GpuExtent3D copySize)
    {
        var s = src;
        var d = dst;
        return BuildJson(w =>
        {
            w.WriteStartObject();
            WriteTexelCopyBuffer(w, "source", srcBuf, s.Offset, s.BytesPerRow, s.RowsPerImage);
            WriteTexelCopyTexture(w, "destination", dstTex, d);
            WriteExtent(w, "copySize", copySize);
            w.WriteEndObject();
        });
    }

    internal static string WriteCopyTextureToBuffer(
        int srcTex,
        in GpuTexelCopyTextureInfo src,
        int dstBuf,
        in GpuTexelCopyBufferInfo dst,
        GpuExtent3D copySize)
    {
        var s = src;
        var d = dst;
        return BuildJson(w =>
        {
            w.WriteStartObject();
            WriteTexelCopyTexture(w, "source", srcTex, s);
            WriteTexelCopyBuffer(w, "destination", dstBuf, d.Offset, d.BytesPerRow, d.RowsPerImage);
            WriteExtent(w, "copySize", copySize);
            w.WriteEndObject();
        });
    }

    internal static string WriteCopyTextureToTexture(
        int srcTex,
        in GpuTexelCopyTextureInfo src,
        int dstTex,
        in GpuTexelCopyTextureInfo dst,
        GpuExtent3D copySize)
    {
        var s = src;
        var d = dst;
        return BuildJson(w =>
        {
            w.WriteStartObject();
            WriteTexelCopyTexture(w, "source", srcTex, s);
            WriteTexelCopyTexture(w, "destination", dstTex, d);
            WriteExtent(w, "copySize", copySize);
            w.WriteEndObject();
        });
    }

    internal static string WriteQueueWriteTexture(
        int dstTex,
        in GpuTexelCopyTextureInfo dst,
        in GpuTexelCopyBufferLayout layout,
        GpuExtent3D size)
    {
        var d = dst;
        var l = layout;
        return BuildJson(w =>
        {
            w.WriteStartObject();
            WriteTexelCopyTexture(w, "destination", dstTex, d);
            w.WritePropertyName("dataLayout");
            w.WriteStartObject();
            w.WriteNumber("offset", l.Offset);
            if (l.BytesPerRow is { } bpr) w.WriteNumber("bytesPerRow", bpr);
            if (l.RowsPerImage is { } rpi) w.WriteNumber("rowsPerImage", rpi);
            w.WriteEndObject();
            WriteExtent(w, "size", size);
            w.WriteEndObject();
        });
    }

    internal static string WriteCanvasConfiguration(int deviceHandle, GpuCanvasConfiguration cfg) => BuildJson(w =>
    {
        w.WriteStartObject();
        w.WriteNumber("device", deviceHandle);
        w.WriteString("format", cfg.Format.ToWebGpuString());
        w.WriteNumber("usage", (ulong)cfg.Usage);
        if (cfg.Width > 0) w.WriteNumber("width", cfg.Width);
        if (cfg.Height > 0) w.WriteNumber("height", cfg.Height);
        w.WriteString("alphaMode", cfg.AlphaMode.ToWebGpuString());
        if (cfg.ViewFormats is { Count: > 0 } vf)
        {
            w.WritePropertyName("viewFormats");
            w.WriteStartArray();
            for (var i = 0; i < vf.Count; i++) w.WriteStringValue(vf[i].ToWebGpuString());
            w.WriteEndArray();
        }
        w.WriteEndObject();
    });

    internal static (int Handle, GpuAdapterInfo Info, HashSet<string> Features, GpuLimits Limits) ParseAdapter(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return (
            GetInt(r, "handle"),
            r.TryGetProperty("info", out var info) ? ParseAdapterInfo(info) : new GpuAdapterInfo(),
            r.TryGetProperty("features", out var feats) ? ParseFeatures(feats) : new HashSet<string>(StringComparer.Ordinal),
            r.TryGetProperty("limits", out var limits) ? ParseLimits(limits) : new GpuLimits());
    }

    internal static (int Handle, int Queue, double TimestampPeriod, HashSet<string> Features, GpuLimits Limits, GpuAdapterInfo Info) ParseDevice(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return (
            GetInt(r, "handle"),
            GetInt(r, "queue"),
            r.TryGetProperty("timestampPeriod", out var tp) && tp.ValueKind == JsonValueKind.Number ? tp.GetDouble() : 1.0,
            r.TryGetProperty("features", out var feats) ? ParseFeatures(feats) : new HashSet<string>(StringComparer.Ordinal),
            r.TryGetProperty("limits", out var limits) ? ParseLimits(limits) : new GpuLimits(),
            r.TryGetProperty("info", out var info) ? ParseAdapterInfo(info) : new GpuAdapterInfo());
    }

    internal static GpuError? ParseError(string json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return ParseErrorElement(doc.RootElement);
    }

    internal static List<GpuError> ParseErrors(string json)
    {
        var list = new List<GpuError>();
        if (string.IsNullOrEmpty(json) || json == "[]") return list;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in doc.RootElement.EnumerateArray())
            list.Add(ParseErrorElement(item));
        return list;
    }

    internal static GpuDeviceLostInfo ParseDeviceLost(string json)
    {
        if (string.IsNullOrEmpty(json))
            return new GpuDeviceLostInfo(GpuDeviceLostReason.Unknown, string.Empty);
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var reason = string.Equals(GetString(r, "reason"), "destroyed", StringComparison.Ordinal)
            ? GpuDeviceLostReason.Destroyed
            : GpuDeviceLostReason.Unknown;
        return new GpuDeviceLostInfo(reason, GetString(r, "message"));
    }

    internal static GpuCompilationInfo ParseCompilationInfo(string json)
    {
        if (string.IsNullOrEmpty(json) || json == "[]") return GpuCompilationInfo.Empty;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return GpuCompilationInfo.Empty;
        var list = new List<GpuCompilationMessage>(doc.RootElement.GetArrayLength());
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var type = GetString(item, "type") switch
            {
                "error" => GpuCompilationMessageType.Error,
                "warning" => GpuCompilationMessageType.Warning,
                _ => GpuCompilationMessageType.Info,
            };
            list.Add(new GpuCompilationMessage(
                GetString(item, "message"),
                type,
                GetInt(item, "lineNum"),
                GetInt(item, "linePos"),
                GetInt(item, "offset"),
                GetInt(item, "length")));
        }
        return new GpuCompilationInfo(list);
    }

    internal static (int Handle, uint Width, uint Height, GpuTextureFormat Format, GpuTextureUsage Usage) ParseCanvasTexture(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return (
            GetInt(r, "handle"),
            GetU32(r, "width"),
            GetU32(r, "height"),
            GpuEnumExtensions.ParseTextureFormat(GetString(r, "format")),
            (GpuTextureUsage)GetU64(r, "usage"));
    }

    private static GpuError ParseErrorElement(JsonElement el)
    {
        var type = GetString(el, "type") switch
        {
            "out-of-memory" => GpuErrorType.OutOfMemory,
            "internal" => GpuErrorType.Internal,
            _ => GpuErrorType.Validation,
        };
        return new GpuError(type, GetString(el, "message"));
    }

    private static void WriteTimestampWrites(Utf8JsonWriter w, in GpuPassTimestampWrites ts, Func<IGpuQuerySet, int> queryHandle)
    {
        w.WritePropertyName("timestampWrites");
        w.WriteStartObject();
        w.WriteNumber("querySet", queryHandle(ts.QuerySet));
        if (ts.BeginningOfPassWriteIndex is { } b) w.WriteNumber("beginningOfPassWriteIndex", b);
        if (ts.EndOfPassWriteIndex is { } e) w.WriteNumber("endOfPassWriteIndex", e);
        w.WriteEndObject();
    }

    private static void WriteTexelCopyBuffer(Utf8JsonWriter w, string name, int bufferHandle, ulong offset, uint? bytesPerRow, uint? rowsPerImage)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteNumber("buffer", bufferHandle);
        w.WriteNumber("offset", offset);
        if (bytesPerRow is { } bpr) w.WriteNumber("bytesPerRow", bpr);
        if (rowsPerImage is { } rpi) w.WriteNumber("rowsPerImage", rpi);
        w.WriteEndObject();
    }

    private static void WriteTexelCopyTexture(Utf8JsonWriter w, string name, int textureHandle, in GpuTexelCopyTextureInfo info)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteNumber("texture", textureHandle);
        w.WriteNumber("mipLevel", info.MipLevel);
        w.WritePropertyName("origin");
        w.WriteStartObject();
        w.WriteNumber("x", info.Origin.X);
        w.WriteNumber("y", info.Origin.Y);
        w.WriteNumber("z", info.Origin.Z);
        w.WriteEndObject();
        w.WriteString("aspect", info.Aspect.ToWebGpuString());
        w.WriteEndObject();
    }

    private static void WriteExtent(Utf8JsonWriter w, string name, GpuExtent3D size)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteNumber("width", size.Width);
        w.WriteNumber("height", size.Height);
        w.WriteNumber("depthOrArrayLayers", size.DepthOrArrayLayers);
        w.WriteEndObject();
    }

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

    private static string GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? string.Empty : string.Empty;

    private static bool GetBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static int GetInt(JsonElement el, string name, int fallback = 0) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : fallback;

    private static uint GetU32(JsonElement el, string name, uint fallback = 0) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetUInt32(out var v) ? v : fallback;

    private static ulong GetU64(JsonElement el, string name, ulong fallback = 0) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetUInt64(out var v) ? v : fallback;
}
