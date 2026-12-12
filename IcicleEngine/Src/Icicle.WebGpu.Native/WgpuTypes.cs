using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Icicle.Gpu;

namespace Icicle.WebGpu.Native;

internal static class WgpuConst
{
    public static nuint StrLen => nuint.MaxValue;
    public const ulong WholeSize = ulong.MaxValue;
    public const uint CopyStrideUndefined = uint.MaxValue;
    public const uint MipLevelCountUndefined = uint.MaxValue;
    public const uint ArrayLayerCountUndefined = uint.MaxValue;
    public const uint DepthSliceUndefined = uint.MaxValue;
    public const uint QuerySetIndexUndefined = uint.MaxValue;
    public const uint LimitU32Undefined = uint.MaxValue;
    public const ulong LimitU64Undefined = ulong.MaxValue;
    public const ulong TextureUsageTransientAttachment = 0x20UL;
    public const ulong ShaderRuntimeChecksNone = 0UL;
}

internal static class WgpuSType
{
    public const uint ShaderSourceWgsl = 0x00000002;
    public const uint SurfaceSourceMetalLayer = 0x00000004;
    public const uint SurfaceSourceWindowsHwnd = 0x00000005;
    public const uint SurfaceSourceXlibWindow = 0x00000006;
    public const uint SurfaceSourceWaylandSurface = 0x00000007;
    public const uint SurfaceSourceAndroidNativeWindow = 0x00000008;
    public const uint InstanceExtras = 0x00030004;
}

internal static class WgpuInstanceBackend
{
    public const ulong Vulkan = 1UL << 0;
    public const ulong Metal = 1UL << 2;
}

internal static class WgpuInstanceFlag
{
    public const ulong DiscardHalLabels = 1UL << 2;
    public const ulong ValidationIndirectCall = 1UL << 5;
}

internal static class WgpuStatus
{
    public const uint Success = 1;
}

internal static class WgpuCallbackMode
{
    public const uint AllowSpontaneous = 3;
}

internal static class WgpuAdapterType
{
    public const uint DiscreteGpu = 1;
    public const uint IntegratedGpu = 2;
    public const uint Cpu = 3;
    public const uint Unknown = 4;
}

internal static class WgpuDeviceLostReason
{
    public const uint Unknown = 1;
    public const uint Destroyed = 2;
}

internal static class WgpuErrorType
{
    public const uint NoError = 1;
    public const uint Validation = 2;
    public const uint OutOfMemory = 3;
    public const uint Internal = 4;
}

internal static class WgpuMapAsyncStatus
{
    public const uint Success = 1;
    public const uint CallbackCancelled = 2;
    public const uint Aborted = 4;
}

internal static class WgpuOptionalBool
{
    public const uint False = 0;
    public const uint True = 1;
    public const uint Undefined = 2;
}

internal static class WgpuPresentMode
{
    public const uint Fifo = 1;
}

internal static class WgpuCompositeAlphaMode
{
    public const uint Auto = 0;
    public const uint Opaque = 1;
}

internal static class WgpuSurfaceGetCurrentTextureStatus
{
    public const uint SuccessOptimal = 1;
    public const uint SuccessSuboptimal = 2;
    public const uint Timeout = 3;
    public const uint Outdated = 4;
    public const uint Lost = 5;
    public const uint Error = 6;
    public const uint Occluded = 0x00030001;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuChainedStruct
{
    public WgpuChainedStruct* Next;
    public uint SType;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuStringView
{
    public byte* Data;
    public nuint Length;

    public static WgpuStringView Undefined => new() { Data = null, Length = WgpuConst.StrLen };

    public WgpuStringView(byte* data, nuint length)
    {
        Data = data;
        Length = length;
    }

    public readonly string ToManagedString()
    {
        if (Data is null) return string.Empty;
        if (Length == WgpuConst.StrLen) return Marshal.PtrToStringUTF8((nint)Data) ?? string.Empty;
        return Length == 0 ? string.Empty : Encoding.UTF8.GetString(Data, checked((int)Length));
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuFuture
{
    public ulong Id;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuColor(double r, double g, double b, double a)
{
    public double R = r;
    public double G = g;
    public double B = b;
    public double A = a;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuOrigin3D(uint x, uint y, uint z)
{
    public uint X = x;
    public uint Y = y;
    public uint Z = z;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuExtent3D(uint width, uint height, uint depthOrArrayLayers)
{
    public uint Width = width;
    public uint Height = height;
    public uint DepthOrArrayLayers = depthOrArrayLayers;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuInstanceDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public nuint RequiredFeatureCount;
    public uint* RequiredFeatures;
    public void* RequiredLimits;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuNativeDisplayHandle
{
    public uint Type;
    public nint Handle;
    public int Screen;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuInstanceExtras
{
    public WgpuChainedStruct Chain;
    public ulong Backends;
    public ulong Flags;
    public uint Dx12ShaderCompiler;
    public uint Gles3MinorVersion;
    public uint GlFenceBehaviour;
    public WgpuStringView DxcPath;
    public uint DxcMaxShaderModel;
    public uint Dx12PresentationSystem;
    public byte* BudgetForDeviceCreation;
    public byte* BudgetForDeviceLoss;
    public WgpuNativeDisplayHandle DisplayHandle;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuInstanceEnumerateAdapterOptions
{
    public WgpuChainedStruct* NextInChain;
    public ulong Backends;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuAdapterInfo
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Vendor;
    public WgpuStringView Architecture;
    public WgpuStringView Device;
    public WgpuStringView Description;
    public uint BackendType;
    public uint AdapterType;
    public uint VendorId;
    public uint DeviceId;
    public uint SubgroupMinSize;
    public uint SubgroupMaxSize;

    public static WgpuAdapterInfo Create() => new()
    {
        Vendor = WgpuStringView.Undefined,
        Architecture = WgpuStringView.Undefined,
        Device = WgpuStringView.Undefined,
        Description = WgpuStringView.Undefined,
    };
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuSupportedFeatures
{
    public nuint FeatureCount;
    public uint* Features;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuLimits
{
    public WgpuChainedStruct* NextInChain;
    public uint MaxTextureDimension1D;
    public uint MaxTextureDimension2D;
    public uint MaxTextureDimension3D;
    public uint MaxTextureArrayLayers;
    public uint MaxBindGroups;
    public uint MaxBindGroupsPlusVertexBuffers;
    public uint MaxBindingsPerBindGroup;
    public uint MaxDynamicUniformBuffersPerPipelineLayout;
    public uint MaxDynamicStorageBuffersPerPipelineLayout;
    public uint MaxSampledTexturesPerShaderStage;
    public uint MaxSamplersPerShaderStage;
    public uint MaxStorageBuffersPerShaderStage;
    public uint MaxStorageTexturesPerShaderStage;
    public uint MaxUniformBuffersPerShaderStage;
    public ulong MaxUniformBufferBindingSize;
    public ulong MaxStorageBufferBindingSize;
    public uint MinUniformBufferOffsetAlignment;
    public uint MinStorageBufferOffsetAlignment;
    public uint MaxVertexBuffers;
    public ulong MaxBufferSize;
    public uint MaxVertexAttributes;
    public uint MaxVertexBufferArrayStride;
    public uint MaxInterStageShaderVariables;
    public uint MaxColorAttachments;
    public uint MaxColorAttachmentBytesPerSample;
    public uint MaxComputeWorkgroupStorageSize;
    public uint MaxComputeInvocationsPerWorkgroup;
    public uint MaxComputeWorkgroupSizeX;
    public uint MaxComputeWorkgroupSizeY;
    public uint MaxComputeWorkgroupSizeZ;
    public uint MaxComputeWorkgroupsPerDimension;
    public uint MaxImmediateSize;

    public static WgpuLimits CreateUndefined() => new()
    {
        MaxTextureDimension1D = WgpuConst.LimitU32Undefined,
        MaxTextureDimension2D = WgpuConst.LimitU32Undefined,
        MaxTextureDimension3D = WgpuConst.LimitU32Undefined,
        MaxTextureArrayLayers = WgpuConst.LimitU32Undefined,
        MaxBindGroups = WgpuConst.LimitU32Undefined,
        MaxBindGroupsPlusVertexBuffers = WgpuConst.LimitU32Undefined,
        MaxBindingsPerBindGroup = WgpuConst.LimitU32Undefined,
        MaxDynamicUniformBuffersPerPipelineLayout = WgpuConst.LimitU32Undefined,
        MaxDynamicStorageBuffersPerPipelineLayout = WgpuConst.LimitU32Undefined,
        MaxSampledTexturesPerShaderStage = WgpuConst.LimitU32Undefined,
        MaxSamplersPerShaderStage = WgpuConst.LimitU32Undefined,
        MaxStorageBuffersPerShaderStage = WgpuConst.LimitU32Undefined,
        MaxStorageTexturesPerShaderStage = WgpuConst.LimitU32Undefined,
        MaxUniformBuffersPerShaderStage = WgpuConst.LimitU32Undefined,
        MaxUniformBufferBindingSize = WgpuConst.LimitU64Undefined,
        MaxStorageBufferBindingSize = WgpuConst.LimitU64Undefined,
        MinUniformBufferOffsetAlignment = WgpuConst.LimitU32Undefined,
        MinStorageBufferOffsetAlignment = WgpuConst.LimitU32Undefined,
        MaxVertexBuffers = WgpuConst.LimitU32Undefined,
        MaxBufferSize = WgpuConst.LimitU64Undefined,
        MaxVertexAttributes = WgpuConst.LimitU32Undefined,
        MaxVertexBufferArrayStride = WgpuConst.LimitU32Undefined,
        MaxInterStageShaderVariables = WgpuConst.LimitU32Undefined,
        MaxColorAttachments = WgpuConst.LimitU32Undefined,
        MaxColorAttachmentBytesPerSample = WgpuConst.LimitU32Undefined,
        MaxComputeWorkgroupStorageSize = WgpuConst.LimitU32Undefined,
        MaxComputeInvocationsPerWorkgroup = WgpuConst.LimitU32Undefined,
        MaxComputeWorkgroupSizeX = WgpuConst.LimitU32Undefined,
        MaxComputeWorkgroupSizeY = WgpuConst.LimitU32Undefined,
        MaxComputeWorkgroupSizeZ = WgpuConst.LimitU32Undefined,
        MaxComputeWorkgroupsPerDimension = WgpuConst.LimitU32Undefined,
        MaxImmediateSize = WgpuConst.LimitU32Undefined,
    };

    public readonly GpuLimits ToGpuLimits() => new()
    {
        MaxTextureDimension1D = MaxTextureDimension1D,
        MaxTextureDimension2D = MaxTextureDimension2D,
        MaxTextureDimension3D = MaxTextureDimension3D,
        MaxTextureArrayLayers = MaxTextureArrayLayers,
        MaxBindGroups = MaxBindGroups,
        MaxBindGroupsPlusVertexBuffers = MaxBindGroupsPlusVertexBuffers,
        MaxBindingsPerBindGroup = MaxBindingsPerBindGroup,
        MaxDynamicUniformBuffersPerPipelineLayout = MaxDynamicUniformBuffersPerPipelineLayout,
        MaxDynamicStorageBuffersPerPipelineLayout = MaxDynamicStorageBuffersPerPipelineLayout,
        MaxSampledTexturesPerShaderStage = MaxSampledTexturesPerShaderStage,
        MaxSamplersPerShaderStage = MaxSamplersPerShaderStage,
        MaxStorageBuffersPerShaderStage = MaxStorageBuffersPerShaderStage,
        MaxStorageTexturesPerShaderStage = MaxStorageTexturesPerShaderStage,
        MaxUniformBuffersPerShaderStage = MaxUniformBuffersPerShaderStage,
        MaxUniformBufferBindingSize = MaxUniformBufferBindingSize,
        MaxStorageBufferBindingSize = MaxStorageBufferBindingSize,
        MinUniformBufferOffsetAlignment = MinUniformBufferOffsetAlignment,
        MinStorageBufferOffsetAlignment = MinStorageBufferOffsetAlignment,
        MaxVertexBuffers = MaxVertexBuffers,
        MaxBufferSize = MaxBufferSize,
        MaxVertexAttributes = MaxVertexAttributes,
        MaxVertexBufferArrayStride = MaxVertexBufferArrayStride,
        MaxInterStageShaderVariables = MaxInterStageShaderVariables,
        MaxColorAttachments = MaxColorAttachments,
        MaxColorAttachmentBytesPerSample = MaxColorAttachmentBytesPerSample,
        MaxComputeWorkgroupStorageSize = MaxComputeWorkgroupStorageSize,
        MaxComputeInvocationsPerWorkgroup = MaxComputeInvocationsPerWorkgroup,
        MaxComputeWorkgroupSizeX = MaxComputeWorkgroupSizeX,
        MaxComputeWorkgroupSizeY = MaxComputeWorkgroupSizeY,
        MaxComputeWorkgroupSizeZ = MaxComputeWorkgroupSizeZ,
        MaxComputeWorkgroupsPerDimension = MaxComputeWorkgroupsPerDimension,
        MaxStorageBuffersInVertexStage = MaxStorageBuffersPerShaderStage,
        MaxStorageBuffersInFragmentStage = MaxStorageBuffersPerShaderStage,
        MaxStorageTexturesInVertexStage = MaxStorageTexturesPerShaderStage,
        MaxStorageTexturesInFragmentStage = MaxStorageTexturesPerShaderStage,
    };
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuQueueDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuDeviceLostCallbackInfo
{
    public WgpuChainedStruct* NextInChain;
    public uint Mode;
    public delegate* unmanaged[Cdecl]<nint*, uint, WgpuStringView, void*, void*, void> Callback;
    public void* Userdata1;
    public void* Userdata2;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuUncapturedErrorCallbackInfo
{
    public WgpuChainedStruct* NextInChain;
    public delegate* unmanaged[Cdecl]<nint*, uint, WgpuStringView, void*, void*, void> Callback;
    public void* Userdata1;
    public void* Userdata2;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuDeviceDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public nuint RequiredFeatureCount;
    public uint* RequiredFeatures;
    public WgpuLimits* RequiredLimits;
    public WgpuQueueDescriptor DefaultQueue;
    public WgpuDeviceLostCallbackInfo DeviceLostCallbackInfo;
    public WgpuUncapturedErrorCallbackInfo UncapturedErrorCallbackInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuRequestDeviceCallbackInfo
{
    public WgpuChainedStruct* NextInChain;
    public uint Mode;
    public delegate* unmanaged[Cdecl]<uint, nint, WgpuStringView, void*, void*, void> Callback;
    public void* Userdata1;
    public void* Userdata2;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuPopErrorScopeCallbackInfo
{
    public WgpuChainedStruct* NextInChain;
    public uint Mode;
    public delegate* unmanaged[Cdecl]<uint, uint, WgpuStringView, void*, void*, void> Callback;
    public void* Userdata1;
    public void* Userdata2;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuBufferDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public ulong Usage;
    public ulong Size;
    public uint MappedAtCreation;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuBufferMapCallbackInfo
{
    public WgpuChainedStruct* NextInChain;
    public uint Mode;
    public delegate* unmanaged[Cdecl]<uint, WgpuStringView, void*, void*, void> Callback;
    public void* Userdata1;
    public void* Userdata2;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuTextureDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public ulong Usage;
    public uint Dimension;
    public WgpuExtent3D Size;
    public uint Format;
    public uint MipLevelCount;
    public uint SampleCount;
    public nuint ViewFormatCount;
    public uint* ViewFormats;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuTextureViewDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public uint Format;
    public uint Dimension;
    public uint BaseMipLevel;
    public uint MipLevelCount;
    public uint BaseArrayLayer;
    public uint ArrayLayerCount;
    public uint Aspect;
    public ulong Usage;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuSamplerDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public uint AddressModeU;
    public uint AddressModeV;
    public uint AddressModeW;
    public uint MagFilter;
    public uint MinFilter;
    public uint MipmapFilter;
    public float LodMinClamp;
    public float LodMaxClamp;
    public uint Compare;
    public ushort MaxAnisotropy;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuBufferBindingLayout
{
    public WgpuChainedStruct* NextInChain;
    public uint Type;
    public uint HasDynamicOffset;
    public ulong MinBindingSize;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuSamplerBindingLayout
{
    public WgpuChainedStruct* NextInChain;
    public uint Type;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuTextureBindingLayout
{
    public WgpuChainedStruct* NextInChain;
    public uint SampleType;
    public uint ViewDimension;
    public uint Multisampled;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuStorageTextureBindingLayout
{
    public WgpuChainedStruct* NextInChain;
    public uint Access;
    public uint Format;
    public uint ViewDimension;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuBindGroupLayoutEntry
{
    public WgpuChainedStruct* NextInChain;
    public uint Binding;
    public ulong Visibility;
    public uint BindingArraySize;
    public WgpuBufferBindingLayout Buffer;
    public WgpuSamplerBindingLayout Sampler;
    public WgpuTextureBindingLayout Texture;
    public WgpuStorageTextureBindingLayout StorageTexture;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuBindGroupLayoutDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public nuint EntryCount;
    public WgpuBindGroupLayoutEntry* Entries;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuPipelineLayoutDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public nuint BindGroupLayoutCount;
    public nint* BindGroupLayouts;
    public uint ImmediateSize;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuBindGroupEntry
{
    public WgpuChainedStruct* NextInChain;
    public uint Binding;
    public nint Buffer;
    public ulong Offset;
    public ulong Size;
    public nint Sampler;
    public nint TextureView;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuBindGroupDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public nint Layout;
    public nuint EntryCount;
    public WgpuBindGroupEntry* Entries;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuShaderSourceWgsl
{
    public WgpuChainedStruct Chain;
    public WgpuStringView Code;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuShaderModuleDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuConstantEntry
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Key;
    public double Value;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuComputeState
{
    public WgpuChainedStruct* NextInChain;
    public nint Module;
    public WgpuStringView EntryPoint;
    public nuint ConstantCount;
    public WgpuConstantEntry* Constants;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuComputePipelineDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public nint Layout;
    public WgpuComputeState Compute;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuVertexAttribute
{
    public WgpuChainedStruct* NextInChain;
    public uint Format;
    public ulong Offset;
    public uint ShaderLocation;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuVertexBufferLayout
{
    public WgpuChainedStruct* NextInChain;
    public uint StepMode;
    public ulong ArrayStride;
    public nuint AttributeCount;
    public WgpuVertexAttribute* Attributes;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuVertexState
{
    public WgpuChainedStruct* NextInChain;
    public nint Module;
    public WgpuStringView EntryPoint;
    public nuint ConstantCount;
    public WgpuConstantEntry* Constants;
    public nuint BufferCount;
    public WgpuVertexBufferLayout* Buffers;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuPrimitiveState
{
    public WgpuChainedStruct* NextInChain;
    public uint Topology;
    public uint StripIndexFormat;
    public uint FrontFace;
    public uint CullMode;
    public uint UnclippedDepth;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuStencilFaceState
{
    public uint Compare;
    public uint FailOp;
    public uint DepthFailOp;
    public uint PassOp;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuDepthStencilState
{
    public WgpuChainedStruct* NextInChain;
    public uint Format;
    public uint DepthWriteEnabled;
    public uint DepthCompare;
    public WgpuStencilFaceState StencilFront;
    public WgpuStencilFaceState StencilBack;
    public uint StencilReadMask;
    public uint StencilWriteMask;
    public int DepthBias;
    public float DepthBiasSlopeScale;
    public float DepthBiasClamp;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuMultisampleState
{
    public WgpuChainedStruct* NextInChain;
    public uint Count;
    public uint Mask;
    public uint AlphaToCoverageEnabled;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuBlendComponent
{
    public uint Operation;
    public uint SrcFactor;
    public uint DstFactor;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuBlendState
{
    public WgpuBlendComponent Color;
    public WgpuBlendComponent Alpha;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuColorTargetState
{
    public WgpuChainedStruct* NextInChain;
    public uint Format;
    public WgpuBlendState* Blend;
    public ulong WriteMask;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuFragmentState
{
    public WgpuChainedStruct* NextInChain;
    public nint Module;
    public WgpuStringView EntryPoint;
    public nuint ConstantCount;
    public WgpuConstantEntry* Constants;
    public nuint TargetCount;
    public WgpuColorTargetState* Targets;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuRenderPipelineDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public nint Layout;
    public WgpuVertexState Vertex;
    public WgpuPrimitiveState Primitive;
    public WgpuDepthStencilState* DepthStencil;
    public WgpuMultisampleState Multisample;
    public WgpuFragmentState* Fragment;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuQuerySetDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public uint Type;
    public uint Count;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuTexelCopyBufferLayout
{
    public ulong Offset;
    public uint BytesPerRow;
    public uint RowsPerImage;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuTexelCopyBufferInfo
{
    public WgpuTexelCopyBufferLayout Layout;
    public nint Buffer;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuTexelCopyTextureInfo
{
    public nint Texture;
    public uint MipLevel;
    public WgpuOrigin3D Origin;
    public uint Aspect;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuQueueWorkDoneCallbackInfo
{
    public WgpuChainedStruct* NextInChain;
    public uint Mode;
    public delegate* unmanaged[Cdecl]<uint, WgpuStringView, void*, void*, void> Callback;
    public void* Userdata1;
    public void* Userdata2;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuCommandEncoderDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuCommandBufferDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuPassTimestampWrites
{
    public WgpuChainedStruct* NextInChain;
    public nint QuerySet;
    public uint BeginningOfPassWriteIndex;
    public uint EndOfPassWriteIndex;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuRenderPassColorAttachment
{
    public WgpuChainedStruct* NextInChain;
    public nint View;
    public uint DepthSlice;
    public nint ResolveTarget;
    public uint LoadOp;
    public uint StoreOp;
    public WgpuColor ClearValue;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuRenderPassDepthStencilAttachment
{
    public WgpuChainedStruct* NextInChain;
    public nint View;
    public uint DepthLoadOp;
    public uint DepthStoreOp;
    public float DepthClearValue;
    public uint DepthReadOnly;
    public uint StencilLoadOp;
    public uint StencilStoreOp;
    public uint StencilClearValue;
    public uint StencilReadOnly;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuRenderPassDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public nuint ColorAttachmentCount;
    public WgpuRenderPassColorAttachment* ColorAttachments;
    public WgpuRenderPassDepthStencilAttachment* DepthStencilAttachment;
    public nint OcclusionQuerySet;
    public WgpuPassTimestampWrites* TimestampWrites;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuComputePassDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public WgpuPassTimestampWrites* TimestampWrites;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuRenderBundleEncoderDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
    public nuint ColorFormatCount;
    public uint* ColorFormats;
    public uint DepthStencilFormat;
    public uint SampleCount;
    public uint DepthReadOnly;
    public uint StencilReadOnly;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuRenderBundleDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuSurfaceDescriptor
{
    public WgpuChainedStruct* NextInChain;
    public WgpuStringView Label;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuSurfaceSourceXlibWindow
{
    public WgpuChainedStruct Chain;
    public nint Display;
    public ulong Window;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuSurfaceSourceWaylandSurface
{
    public WgpuChainedStruct Chain;
    public nint Display;
    public nint Surface;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuSurfaceSourceWindowsHwnd
{
    public WgpuChainedStruct Chain;
    public nint Hinstance;
    public nint Hwnd;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuSurfaceSourceAndroidNativeWindow
{
    public WgpuChainedStruct Chain;
    public nint Window;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuSurfaceSourceMetalLayer
{
    public WgpuChainedStruct Chain;
    public nint Layer;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuSurfaceCapabilities
{
    public WgpuChainedStruct* NextInChain;
    public ulong Usages;
    public nuint FormatCount;
    public uint* Formats;
    public nuint PresentModeCount;
    public uint* PresentModes;
    public nuint AlphaModeCount;
    public uint* AlphaModes;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuSurfaceConfiguration
{
    public WgpuChainedStruct* NextInChain;
    public nint Device;
    public uint Format;
    public ulong Usage;
    public uint Width;
    public uint Height;
    public nuint ViewFormatCount;
    public uint* ViewFormats;
    public uint AlphaMode;
    public uint PresentMode;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WgpuSurfaceTexture
{
    public WgpuChainedStruct* NextInChain;
    public nint Texture;
    public uint Status;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WgpuNativeVulkanHandles
{
    public ulong Instance;
    public ulong PhysicalDevice;
    public ulong Device;
    public ulong Queue;
    public uint QueueFamilyIndex;
    public uint Pad;
    public ulong GetInstanceProcAddr;
    public ulong GetDeviceProcAddr;
}

internal static class WgpuEnums
{
    // Skips R16Unorm/Snorm (0x05..0x06), RG16Unorm/Snorm (0x11..0x12), RGBA16Unorm/Snorm (0x24..0x25).
    private static ReadOnlySpan<byte> TextureFormatMap =>
    [
        0x00, 0x01, 0x02, 0x03, 0x04, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10, 0x13,
        0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x20, 0x21, 0x22, 0x23,
        0x26, 0x27, 0x28, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x2E, 0x2F, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35,
        0x36, 0x37, 0x38, 0x39, 0x3A, 0x3B, 0x3C, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x42, 0x43, 0x44, 0x45,
        0x46, 0x47, 0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D, 0x4E, 0x4F, 0x50, 0x51, 0x52, 0x53, 0x54, 0x55,
        0x56, 0x57, 0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x5F, 0x60, 0x61, 0x62, 0x63, 0x64, 0x65,
    ];

    private static readonly GpuTextureFormat[] ReverseTextureFormatMap = BuildReverseTextureFormatMap();

    private static GpuTextureFormat[] BuildReverseTextureFormatMap()
    {
        var rev = new GpuTextureFormat[0x66];
        Array.Fill(rev, GpuTextureFormat.Rgba8Unorm);
        var map = TextureFormatMap;
        for (var i = 0; i < map.Length; i++)
            rev[map[i]] = (GpuTextureFormat)i;
        return rev;
    }

    public static uint ToTextureFormat(GpuTextureFormat f)
    {
        var i = (uint)f;
        var map = TextureFormatMap;
        return i < (uint)map.Length ? map[(int)i] : 0u;
    }

    public static GpuTextureFormat FromTextureFormat(uint raw) =>
        raw < (uint)ReverseTextureFormatMap.Length ? ReverseTextureFormatMap[raw] : GpuTextureFormat.Rgba8Unorm;

    public static uint ToTextureDimension(GpuTextureDimension v) => (uint)v <= 2u ? (uint)v + 1u : 2u;
    public static uint ToTextureViewDimension(GpuTextureViewDimension v) => (uint)v <= 5u ? (uint)v + 1u : 0u;
    public static uint ToTextureAspect(GpuTextureAspect v) => (uint)v <= 2u ? (uint)v + 1u : 1u;
    public static uint ToAddressMode(GpuAddressMode v) => (uint)v <= 2u ? (uint)v + 1u : 1u;
    public static uint ToFilterMode(GpuFilterMode v) => (uint)v <= 1u ? (uint)v + 1u : 1u;
    public static uint ToCompareFunction(GpuCompareFunction v) => (uint)v <= 7u ? (uint)v + 1u : 0u;
    public static uint ToBufferBindingType(GpuBufferBindingType v) => (uint)v <= 2u ? (uint)v + 2u : 2u;
    public static uint ToSamplerBindingType(GpuSamplerBindingType v) => (uint)v <= 2u ? (uint)v + 2u : 2u;
    public static uint ToTextureSampleType(GpuTextureSampleType v) => (uint)v <= 4u ? (uint)v + 2u : 2u;
    public static uint ToStorageTextureAccess(GpuStorageTextureAccess v) => (uint)v <= 2u ? (uint)v + 2u : 2u;
    public static uint ToVertexFormat(GpuVertexFormat v) => (uint)v <= 40u ? (uint)v + 1u : 0x1Cu;
    public static uint ToVertexStepMode(GpuVertexStepMode v) => v == GpuVertexStepMode.Instance ? 2u : 1u;
    public static uint ToPrimitiveTopology(GpuPrimitiveTopology v) => (uint)v <= 4u ? (uint)v + 1u : 4u;
    public static uint ToIndexFormat(GpuIndexFormat v) => v == GpuIndexFormat.Uint32 ? 2u : 1u;
    public static uint ToFrontFace(GpuFrontFace v) => v == GpuFrontFace.Cw ? 2u : 1u;
    public static uint ToCullMode(GpuCullMode v) => (uint)v <= 2u ? (uint)v + 1u : 1u;
    public static uint ToStencilOp(GpuStencilOperation v) => (uint)v <= 7u ? (uint)v + 1u : 1u;
    public static uint ToBlendFactor(GpuBlendFactor v) => (uint)v <= 16u ? (uint)v + 1u : 2u;
    public static uint ToBlendOp(GpuBlendOperation v) => (uint)v <= 4u ? (uint)v + 1u : 1u;
    public static uint ToLoadOp(GpuLoadOp v) => v == GpuLoadOp.Load ? 1u : 2u;
    public static uint ToStoreOp(GpuStoreOp v) => v == GpuStoreOp.Discard ? 2u : 1u;
    public static uint ToQueryType(GpuQueryType v) => v == GpuQueryType.Timestamp ? 2u : 1u;
    public static uint ToErrorFilter(GpuErrorFilter v) => (uint)v <= 2u ? (uint)v + 1u : 1u;
    public static uint ToPresentMode(GpuPresentMode v) => (uint)v <= 3u ? (uint)v + 1u : 1u;

    public static GpuErrorType FromErrorType(uint raw) => raw switch
    {
        WgpuErrorType.OutOfMemory => GpuErrorType.OutOfMemory,
        WgpuErrorType.Internal => GpuErrorType.Internal,
        _ => GpuErrorType.Validation,
    };

    public static bool TryParseFeature(string name, out uint feature)
    {
        feature = name switch
        {
            "core-features-and-limits" => 0x00000001u,
            "depth-clip-control" => 0x00000002u,
            "depth32float-stencil8" => 0x00000003u,
            "texture-compression-bc" => 0x00000004u,
            "texture-compression-bc-sliced-3d" => 0x00000005u,
            "texture-compression-etc2" => 0x00000006u,
            "texture-compression-astc" => 0x00000007u,
            "texture-compression-astc-sliced-3d" => 0x00000008u,
            "timestamp-query" => 0x00000009u,
            "indirect-first-instance" => 0x0000000Au,
            "shader-f16" => 0x0000000Bu,
            "rg11b10ufloat-renderable" => 0x0000000Cu,
            "bgra8unorm-storage" => 0x0000000Du,
            "float32-filterable" => 0x0000000Eu,
            "float32-blendable" => 0x0000000Fu,
            "clip-distances" => 0x00000010u,
            "dual-source-blending" => 0x00000011u,
            "subgroups" => 0x00000012u,
            "texture-formats-tier1" => 0x00000013u,
            "texture-formats-tier2" => 0x00000014u,
            "primitive-index" => 0x00000015u,
            "texture-component-swizzle" => 0x00000016u,
            "multi-draw-indirect" => 0x00030004u,
            _ => 0u,
        };
        return feature != 0u;
    }

    public static string? FeatureToString(uint feature) => feature switch
    {
        0x00000001u => "core-features-and-limits",
        0x00000002u => "depth-clip-control",
        0x00000003u => "depth32float-stencil8",
        0x00000004u => "texture-compression-bc",
        0x00000005u => "texture-compression-bc-sliced-3d",
        0x00000006u => "texture-compression-etc2",
        0x00000007u => "texture-compression-astc",
        0x00000008u => "texture-compression-astc-sliced-3d",
        0x00000009u => "timestamp-query",
        0x0000000Au => "indirect-first-instance",
        0x0000000Bu => "shader-f16",
        0x0000000Cu => "rg11b10ufloat-renderable",
        0x0000000Du => "bgra8unorm-storage",
        0x0000000Eu => "float32-filterable",
        0x0000000Fu => "float32-blendable",
        0x00000010u => "clip-distances",
        0x00000011u => "dual-source-blending",
        0x00000012u => "subgroups",
        0x00000013u => "texture-formats-tier1",
        0x00000014u => "texture-formats-tier2",
        0x00000015u => "primitive-index",
        0x00000016u => "texture-component-swizzle",
        0x00030004u => "multi-draw-indirect",
        _ => null,
    };

    public static string NormalizeIdentifier(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        Span<char> buf = input.Length <= 256 ? stackalloc char[input.Length] : new char[input.Length];
        var len = 0;
        var lastWasDash = false;
        var hadAlnum = false;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (char.IsAsciiLetterOrDigit(c))
            {
                buf[len++] = char.ToLowerInvariant(c);
                lastWasDash = false;
                hadAlnum = true;
            }
            else if (!lastWasDash && hadAlnum)
            {
                buf[len++] = '-';
                lastWasDash = true;
            }
        }
        while (len > 0 && buf[len - 1] == '-') len--;
        return new string(buf[..len]);
    }

    public static string FormatHex(ulong value) =>
        string.Concat("0x", value.ToString("x", CultureInfo.InvariantCulture));

    public static bool TryParseNonZeroHex(string? text, out ulong value)
    {
        value = 0;
        if (string.IsNullOrEmpty(text)) return false;
        var span = text.AsSpan();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            span = span[2..];
        return ulong.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value) && value != 0;
    }
}
