namespace Icicle.Gpu;

public readonly record struct GpuColor(double R, double G, double B, double A);

public readonly record struct GpuExtent3D(uint Width, uint Height = 1, uint DepthOrArrayLayers = 1);

public readonly record struct GpuOrigin3D(uint X = 0, uint Y = 0, uint Z = 0);

public readonly record struct GpuTextureRegion(uint X, uint Y, uint Width, uint Height);

public sealed record GpuLimits
{
    public uint MaxTextureDimension1D { get; init; } = 8192;
    public uint MaxTextureDimension2D { get; init; } = 8192;
    public uint MaxTextureDimension3D { get; init; } = 2048;
    public uint MaxTextureArrayLayers { get; init; } = 256;
    public uint MaxBindGroups { get; init; } = 4;
    public uint MaxBindGroupsPlusVertexBuffers { get; init; } = 24;
    public uint MaxBindingsPerBindGroup { get; init; } = 1000;
    public uint MaxDynamicUniformBuffersPerPipelineLayout { get; init; } = 8;
    public uint MaxDynamicStorageBuffersPerPipelineLayout { get; init; } = 4;
    public uint MaxSampledTexturesPerShaderStage { get; init; } = 16;
    public uint MaxSamplersPerShaderStage { get; init; } = 16;
    public uint MaxStorageBuffersPerShaderStage { get; init; } = 8;
    public uint MaxStorageTexturesPerShaderStage { get; init; } = 4;
    public uint MaxUniformBuffersPerShaderStage { get; init; } = 12;
    public ulong MaxUniformBufferBindingSize { get; init; } = 65536;
    public ulong MaxStorageBufferBindingSize { get; init; } = 134217728;
    public uint MinUniformBufferOffsetAlignment { get; init; } = 256;
    public uint MinStorageBufferOffsetAlignment { get; init; } = 256;
    public uint MaxVertexBuffers { get; init; } = 8;
    public ulong MaxBufferSize { get; init; } = 268435456;
    public uint MaxVertexAttributes { get; init; } = 16;
    public uint MaxVertexBufferArrayStride { get; init; } = 2048;
    public uint MaxInterStageShaderVariables { get; init; } = 16;
    public uint MaxColorAttachments { get; init; } = 8;
    public uint MaxColorAttachmentBytesPerSample { get; init; } = 32;
    public uint MaxComputeWorkgroupStorageSize { get; init; } = 16384;
    public uint MaxComputeInvocationsPerWorkgroup { get; init; } = 256;
    public uint MaxComputeWorkgroupSizeX { get; init; } = 256;
    public uint MaxComputeWorkgroupSizeY { get; init; } = 256;
    public uint MaxComputeWorkgroupSizeZ { get; init; } = 64;
    public uint MaxComputeWorkgroupsPerDimension { get; init; } = 65535;
    public uint MaxStorageBuffersInVertexStage { get; init; } = 8;
    public uint MaxStorageBuffersInFragmentStage { get; init; } = 8;
    public uint MaxStorageTexturesInVertexStage { get; init; } = 4;
    public uint MaxStorageTexturesInFragmentStage { get; init; } = 4;
}

public sealed record GpuAdapterInfo
{
    public string Vendor { get; init; } = string.Empty;
    public string Architecture { get; init; } = string.Empty;
    public string Device { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public uint SubgroupMinSize { get; init; }
    public uint SubgroupMaxSize { get; init; }
    public bool IsFallbackAdapter { get; init; }
}

public sealed record GpuCompilationMessage(
    string Message,
    GpuCompilationMessageType Type,
    int LineNum = 0,
    int LinePos = 0,
    int Offset = 0,
    int Length = 0);

public sealed record GpuCompilationInfo(IReadOnlyList<GpuCompilationMessage> Messages)
{
    public static readonly GpuCompilationInfo Empty = new([]);
}

public sealed record GpuError(GpuErrorType Type, string Message);

public sealed record GpuDeviceLostInfo(GpuDeviceLostReason Reason, string Message);

public class GpuException : Exception
{
    public GpuException(string message) : base(message) { }
    public GpuException(string message, Exception? innerException) : base(message, innerException) { }
}

public sealed class GpuAbortException : GpuException
{
    public GpuAbortException(string message) : base(message) { }
}

public sealed class GpuPipelineException : GpuException
{
    public string Reason { get; }

    public GpuPipelineException(string message, string reason = "validation") : base(message)
    {
        Reason = reason;
    }
}

public sealed class GpuSurfaceException : GpuException
{
    public GpuSurfaceAcquireStatus Status { get; }
    public uint RawStatus { get; }
    public bool IsTransient => Status is
        GpuSurfaceAcquireStatus.Timeout or
        GpuSurfaceAcquireStatus.Outdated or
        GpuSurfaceAcquireStatus.Lost or
        GpuSurfaceAcquireStatus.Occluded;

    public GpuSurfaceException(GpuSurfaceAcquireStatus status, uint? rawStatus = null, string? message = null)
        : base(FormatMessage(status, rawStatus ?? (uint)status, message))
    {
        Status = status;
        RawStatus = rawStatus ?? (uint)status;
    }

    private static string FormatMessage(GpuSurfaceAcquireStatus status, uint rawStatus, string? message) =>
        string.IsNullOrEmpty(message)
            ? $"getCurrentTexture: failed to acquire surface texture (status={status} (0x{rawStatus:X}))"
            : $"{message} (status={status} (0x{rawStatus:X}))";
}

public sealed record GpuRequestAdapterOptions
{
    public bool ForceFallbackAdapter { get; init; }
    public GpuPowerPreference PowerPreference { get; init; } = GpuPowerPreference.Default;
}

public sealed record GpuDeviceDescriptor
{
    public string Label { get; init; } = string.Empty;
    public IReadOnlyList<string>? RequiredFeatures { get; init; }
    public IReadOnlyDictionary<string, ulong>? RequiredLimits { get; init; }
}

public sealed record GpuBufferDescriptor
{
    public string Label { get; init; } = string.Empty;
    public required ulong Size { get; init; }
    public required GpuBufferUsage Usage { get; init; }
    public bool MappedAtCreation { get; init; }
}

public sealed record GpuTextureDescriptor
{
    public string Label { get; init; } = string.Empty;
    public required GpuExtent3D Size { get; init; }
    public required GpuTextureFormat Format { get; init; }
    public required GpuTextureUsage Usage { get; init; }
    public GpuTextureDimension Dimension { get; init; } = GpuTextureDimension.D2;
    public uint MipLevelCount { get; init; } = 1;
    public uint SampleCount { get; init; } = 1;
    public IReadOnlyList<GpuTextureFormat>? ViewFormats { get; init; }
}

public sealed record GpuTextureViewDescriptor
{
    public string Label { get; init; } = string.Empty;
    public GpuTextureFormat? Format { get; init; }
    public GpuTextureViewDimension? Dimension { get; init; }
    public uint BaseMipLevel { get; init; }
    public uint? MipLevelCount { get; init; }
    public uint BaseArrayLayer { get; init; }
    public uint? ArrayLayerCount { get; init; }
    public GpuTextureAspect Aspect { get; init; } = GpuTextureAspect.All;
    public GpuTextureUsage Usage { get; init; }
}

public sealed record GpuSamplerDescriptor
{
    public string Label { get; init; } = string.Empty;
    public GpuAddressMode AddressModeU { get; init; } = GpuAddressMode.ClampToEdge;
    public GpuAddressMode AddressModeV { get; init; } = GpuAddressMode.ClampToEdge;
    public GpuAddressMode AddressModeW { get; init; } = GpuAddressMode.ClampToEdge;
    public GpuFilterMode MagFilter { get; init; } = GpuFilterMode.Nearest;
    public GpuFilterMode MinFilter { get; init; } = GpuFilterMode.Nearest;
    public GpuFilterMode MipmapFilter { get; init; } = GpuFilterMode.Nearest;
    public float LodMinClamp { get; init; }
    public float LodMaxClamp { get; init; } = 32f;
    public GpuCompareFunction? Compare { get; init; }
    public ushort MaxAnisotropy { get; init; } = 1;
}

public sealed record GpuBufferBindingLayout
{
    public GpuBufferBindingType Type { get; init; } = GpuBufferBindingType.Uniform;
    public bool HasDynamicOffset { get; init; }
    public ulong MinBindingSize { get; init; }
}

public sealed record GpuSamplerBindingLayout
{
    public GpuSamplerBindingType Type { get; init; } = GpuSamplerBindingType.Filtering;
}

public sealed record GpuTextureBindingLayout
{
    public GpuTextureSampleType SampleType { get; init; } = GpuTextureSampleType.Float;
    public GpuTextureViewDimension ViewDimension { get; init; } = GpuTextureViewDimension.D2;
    public bool Multisampled { get; init; }
}

public sealed record GpuStorageTextureBindingLayout
{
    public GpuStorageTextureAccess Access { get; init; } = GpuStorageTextureAccess.WriteOnly;
    public required GpuTextureFormat Format { get; init; }
    public GpuTextureViewDimension ViewDimension { get; init; } = GpuTextureViewDimension.D2;
}

public sealed record GpuBindGroupLayoutEntry
{
    public required uint Binding { get; init; }
    public required GpuShaderStage Visibility { get; init; }
    public GpuBufferBindingLayout? Buffer { get; init; }
    public GpuSamplerBindingLayout? Sampler { get; init; }
    public GpuTextureBindingLayout? Texture { get; init; }
    public GpuStorageTextureBindingLayout? StorageTexture { get; init; }
}

public sealed record GpuBindGroupLayoutDescriptor
{
    public string Label { get; init; } = string.Empty;
    public required IReadOnlyList<GpuBindGroupLayoutEntry> Entries { get; init; }
}

public sealed record GpuPipelineLayoutDescriptor
{
    public string Label { get; init; } = string.Empty;
    public required IReadOnlyList<IGpuBindGroupLayout> BindGroupLayouts { get; init; }
}

public readonly record struct GpuBindGroupEntry
{
    public uint Binding { get; init; }
    public IGpuBuffer? Buffer { get; init; }
    public ulong Offset { get; init; }
    public ulong? Size { get; init; }
    public IGpuSampler? Sampler { get; init; }
    public IGpuTextureView? TextureView { get; init; }

    public static GpuBindGroupEntry FromBuffer(uint binding, IGpuBuffer buffer, ulong offset = 0, ulong? size = null) =>
        new() { Binding = binding, Buffer = buffer, Offset = offset, Size = size };

    public static GpuBindGroupEntry FromSampler(uint binding, IGpuSampler sampler) =>
        new() { Binding = binding, Sampler = sampler };

    public static GpuBindGroupEntry FromTextureView(uint binding, IGpuTextureView view) =>
        new() { Binding = binding, TextureView = view };
}

public sealed record GpuBindGroupDescriptor
{
    public string Label { get; init; } = string.Empty;
    public required IGpuBindGroupLayout Layout { get; init; }
    public required IReadOnlyList<GpuBindGroupEntry> Entries { get; init; }
}

public sealed record GpuShaderModuleDescriptor
{
    public string Label { get; init; } = string.Empty;
    public required string Code { get; init; }
    public bool Trusted { get; init; }
}

public sealed record GpuProgrammableStage
{
    public required IGpuShaderModule Module { get; init; }
    public string? EntryPoint { get; init; }
    public IReadOnlyDictionary<string, double>? Constants { get; init; }
}

public sealed record GpuVertexAttribute
{
    public required GpuVertexFormat Format { get; init; }
    public required ulong Offset { get; init; }
    public required uint ShaderLocation { get; init; }
}

public sealed record GpuVertexBufferLayout
{
    public required ulong ArrayStride { get; init; }
    public GpuVertexStepMode StepMode { get; init; } = GpuVertexStepMode.Vertex;
    public required IReadOnlyList<GpuVertexAttribute> Attributes { get; init; }
}

public sealed record GpuVertexState
{
    public required IGpuShaderModule Module { get; init; }
    public string? EntryPoint { get; init; }
    public IReadOnlyDictionary<string, double>? Constants { get; init; }
    public IReadOnlyList<GpuVertexBufferLayout?>? Buffers { get; init; }
}

public sealed record GpuPrimitiveState
{
    public GpuPrimitiveTopology Topology { get; init; } = GpuPrimitiveTopology.TriangleList;
    public GpuIndexFormat? StripIndexFormat { get; init; }
    public GpuFrontFace FrontFace { get; init; } = GpuFrontFace.Ccw;
    public GpuCullMode CullMode { get; init; } = GpuCullMode.None;
    public bool UnclippedDepth { get; init; }
}

public sealed record GpuStencilFaceState
{
    public GpuCompareFunction Compare { get; init; } = GpuCompareFunction.Always;
    public GpuStencilOperation FailOp { get; init; } = GpuStencilOperation.Keep;
    public GpuStencilOperation DepthFailOp { get; init; } = GpuStencilOperation.Keep;
    public GpuStencilOperation PassOp { get; init; } = GpuStencilOperation.Keep;
}

public sealed record GpuDepthStencilState
{
    public required GpuTextureFormat Format { get; init; }
    public bool? DepthWriteEnabled { get; init; }
    public GpuCompareFunction? DepthCompare { get; init; }
    public GpuStencilFaceState? StencilFront { get; init; }
    public GpuStencilFaceState? StencilBack { get; init; }
    public uint StencilReadMask { get; init; } = 0xFFFFFFFFu;
    public uint StencilWriteMask { get; init; } = 0xFFFFFFFFu;
    public int DepthBias { get; init; }
    public float DepthBiasSlopeScale { get; init; }
    public float DepthBiasClamp { get; init; }
}

public sealed record GpuMultisampleState
{
    public uint Count { get; init; } = 1;
    public uint Mask { get; init; } = 0xFFFFFFFFu;
    public bool AlphaToCoverageEnabled { get; init; }
}

public readonly record struct GpuBlendComponent(
    GpuBlendOperation Operation = GpuBlendOperation.Add,
    GpuBlendFactor SrcFactor = GpuBlendFactor.One,
    GpuBlendFactor DstFactor = GpuBlendFactor.Zero);

public sealed record GpuBlendState
{
    public GpuBlendComponent Color { get; init; } = new();
    public GpuBlendComponent Alpha { get; init; } = new();
}

public sealed record GpuColorTargetState
{
    public required GpuTextureFormat Format { get; init; }
    public GpuBlendState? Blend { get; init; }
    public GpuColorWrite WriteMask { get; init; } = GpuColorWrite.All;
}

public sealed record GpuFragmentState
{
    public required IGpuShaderModule Module { get; init; }
    public string? EntryPoint { get; init; }
    public IReadOnlyDictionary<string, double>? Constants { get; init; }
    public required IReadOnlyList<GpuColorTargetState?> Targets { get; init; }
}

public sealed record GpuRenderPipelineDescriptor
{
    public string Label { get; init; } = string.Empty;
    /// <summary>Null uses automatic layout inference ("auto").</summary>
    public IGpuPipelineLayout? Layout { get; init; }
    public required GpuVertexState Vertex { get; init; }
    public GpuPrimitiveState? Primitive { get; init; }
    public GpuDepthStencilState? DepthStencil { get; init; }
    public GpuMultisampleState? Multisample { get; init; }
    public GpuFragmentState? Fragment { get; init; }
}

public sealed record GpuComputePipelineDescriptor
{
    public string Label { get; init; } = string.Empty;
    /// <summary>Null uses automatic layout inference ("auto").</summary>
    public IGpuPipelineLayout? Layout { get; init; }
    public required GpuProgrammableStage Compute { get; init; }
}

public sealed record GpuCommandEncoderDescriptor
{
    public string Label { get; init; } = string.Empty;
}

public sealed record GpuCommandBufferDescriptor
{
    public string Label { get; init; } = string.Empty;
}

public readonly record struct GpuPassTimestampWrites(
    IGpuQuerySet QuerySet,
    uint? BeginningOfPassWriteIndex = null,
    uint? EndOfPassWriteIndex = null);

public readonly record struct GpuRenderPassColorAttachment
{
    public IGpuTextureView? View { get; init; }
    public IGpuTextureView? ResolveTarget { get; init; }
    public uint? DepthSlice { get; init; }
    public GpuLoadOp LoadOp { get; init; }
    public GpuStoreOp StoreOp { get; init; }
    public GpuColor? ClearValue { get; init; }
}

public readonly record struct GpuRenderPassDepthStencilAttachment
{
    public required IGpuTextureView View { get; init; }
    public float? DepthClearValue { get; init; }
    public GpuLoadOp? DepthLoadOp { get; init; }
    public GpuStoreOp? DepthStoreOp { get; init; }
    public bool DepthReadOnly { get; init; }
    public uint StencilClearValue { get; init; }
    public GpuLoadOp? StencilLoadOp { get; init; }
    public GpuStoreOp? StencilStoreOp { get; init; }
    public bool StencilReadOnly { get; init; }
}

public sealed record GpuRenderPassDescriptor
{
    public string Label { get; init; } = string.Empty;
    public required IReadOnlyList<GpuRenderPassColorAttachment> ColorAttachments { get; init; }
    public GpuRenderPassDepthStencilAttachment? DepthStencilAttachment { get; init; }
    public IGpuQuerySet? OcclusionQuerySet { get; init; }
    public GpuPassTimestampWrites? TimestampWrites { get; init; }
}

public sealed record GpuComputePassDescriptor
{
    public string Label { get; init; } = string.Empty;
    public GpuPassTimestampWrites? TimestampWrites { get; init; }
}

public readonly record struct GpuTexelCopyBufferLayout
{
    public ulong Offset { get; init; }
    public uint? BytesPerRow { get; init; }
    public uint? RowsPerImage { get; init; }
}

public readonly record struct GpuTexelCopyBufferInfo
{
    public required IGpuBuffer Buffer { get; init; }
    public ulong Offset { get; init; }
    public uint? BytesPerRow { get; init; }
    public uint? RowsPerImage { get; init; }
}

public readonly record struct GpuTexelCopyTextureInfo
{
    public required IGpuTexture Texture { get; init; }
    public uint MipLevel { get; init; }
    public GpuOrigin3D Origin { get; init; }
    public GpuTextureAspect Aspect { get; init; } = GpuTextureAspect.All;

    public GpuTexelCopyTextureInfo() { }
}

public sealed record GpuRenderBundleEncoderDescriptor
{
    public string Label { get; init; } = string.Empty;
    public required IReadOnlyList<GpuTextureFormat?> ColorFormats { get; init; }
    public GpuTextureFormat? DepthStencilFormat { get; init; }
    public uint SampleCount { get; init; } = 1;
    public bool DepthReadOnly { get; init; }
    public bool StencilReadOnly { get; init; }
}

public sealed record GpuRenderBundleDescriptor
{
    public string Label { get; init; } = string.Empty;
}

public sealed record GpuQuerySetDescriptor
{
    public string Label { get; init; } = string.Empty;
    public required GpuQueryType Type { get; init; }
    public required uint Count { get; init; }
}

public sealed record GpuCanvasConfiguration
{
    public required IGpuDevice Device { get; init; }
    public required GpuTextureFormat Format { get; init; }
    public GpuTextureUsage Usage { get; init; } = GpuTextureUsage.RenderAttachment;
    public uint Width { get; init; }
    public uint Height { get; init; }
    public GpuPresentMode PresentMode { get; init; } = GpuPresentMode.Fifo;
    public GpuCanvasAlphaMode AlphaMode { get; init; } = GpuCanvasAlphaMode.Opaque;
    public IReadOnlyList<GpuTextureFormat>? ViewFormats { get; init; }
}

public readonly record struct NativeWindowHandle(string Kind, string WindowHandle, string? DisplayHandle = null);

public sealed record NativeVulkanHandles(
    string Instance,
    string PhysicalDevice,
    string Device,
    string Queue,
    uint QueueFamilyIndex,
    string GetInstanceProcAddr,
    string GetDeviceProcAddr);
