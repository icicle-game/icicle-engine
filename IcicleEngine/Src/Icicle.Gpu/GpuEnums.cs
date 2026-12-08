namespace Icicle.Gpu;

public enum GpuAdapterPreference
{
    Hardware,
    Software,
}

public enum GpuPowerPreference
{
    Default,
    LowPower,
    HighPerformance,
}

public enum GpuTextureFormat
{
    Undefined,
    R8Unorm,
    R8Snorm,
    R8Uint,
    R8Sint,
    R16Uint,
    R16Sint,
    R16Float,
    Rg8Unorm,
    Rg8Snorm,
    Rg8Uint,
    Rg8Sint,
    R32Float,
    R32Uint,
    R32Sint,
    Rg16Uint,
    Rg16Sint,
    Rg16Float,
    Rgba8Unorm,
    Rgba8UnormSrgb,
    Rgba8Snorm,
    Rgba8Uint,
    Rgba8Sint,
    Bgra8Unorm,
    Bgra8UnormSrgb,
    Rgb10A2Uint,
    Rgb10A2Unorm,
    Rg11B10Ufloat,
    Rgb9E5Ufloat,
    Rg32Float,
    Rg32Uint,
    Rg32Sint,
    Rgba16Uint,
    Rgba16Sint,
    Rgba16Float,
    Rgba32Float,
    Rgba32Uint,
    Rgba32Sint,
    Stencil8,
    Depth16Unorm,
    Depth24Plus,
    Depth24PlusStencil8,
    Depth32Float,
    Depth32FloatStencil8,
    Bc1RgbaUnorm,
    Bc1RgbaUnormSrgb,
    Bc2RgbaUnorm,
    Bc2RgbaUnormSrgb,
    Bc3RgbaUnorm,
    Bc3RgbaUnormSrgb,
    Bc4RUnorm,
    Bc4RSnorm,
    Bc5RgUnorm,
    Bc5RgSnorm,
    Bc6HRgbUfloat,
    Bc6HRgbFloat,
    Bc7RgbaUnorm,
    Bc7RgbaUnormSrgb,
    Etc2Rgb8Unorm,
    Etc2Rgb8UnormSrgb,
    Etc2Rgb8A1Unorm,
    Etc2Rgb8A1UnormSrgb,
    Etc2Rgba8Unorm,
    Etc2Rgba8UnormSrgb,
    EacR11Unorm,
    EacR11Snorm,
    EacRg11Unorm,
    EacRg11Snorm,
    Astc4x4Unorm,
    Astc4x4UnormSrgb,
    Astc5x4Unorm,
    Astc5x4UnormSrgb,
    Astc5x5Unorm,
    Astc5x5UnormSrgb,
    Astc6x5Unorm,
    Astc6x5UnormSrgb,
    Astc6x6Unorm,
    Astc6x6UnormSrgb,
    Astc8x5Unorm,
    Astc8x5UnormSrgb,
    Astc8x6Unorm,
    Astc8x6UnormSrgb,
    Astc8x8Unorm,
    Astc8x8UnormSrgb,
    Astc10x5Unorm,
    Astc10x5UnormSrgb,
    Astc10x6Unorm,
    Astc10x6UnormSrgb,
    Astc10x8Unorm,
    Astc10x8UnormSrgb,
    Astc10x10Unorm,
    Astc10x10UnormSrgb,
    Astc12x10Unorm,
    Astc12x10UnormSrgb,
    Astc12x12Unorm,
    Astc12x12UnormSrgb,
}

[Flags]
public enum GpuBufferUsage : ulong
{
    None = 0,
    MapRead = 0x0001,
    MapWrite = 0x0002,
    CopySrc = 0x0004,
    CopyDst = 0x0008,
    Index = 0x0010,
    Vertex = 0x0020,
    Uniform = 0x0040,
    Storage = 0x0080,
    Indirect = 0x0100,
    QueryResolve = 0x0200,
}

[Flags]
public enum GpuTextureUsage : ulong
{
    None = 0,
    CopySrc = 0x01,
    CopyDst = 0x02,
    TextureBinding = 0x04,
    StorageBinding = 0x08,
    RenderAttachment = 0x10,
    TransientAttachment = 0x20,
}

[Flags]
public enum GpuShaderStage : ulong
{
    None = 0,
    Vertex = 0x1,
    Fragment = 0x2,
    Compute = 0x4,
}

[Flags]
public enum GpuMapMode : ulong
{
    None = 0,
    Read = 0x0001,
    Write = 0x0002,
}

public enum GpuBufferMapState
{
    Unmapped,
    Pending,
    Mapped,
}

public enum GpuLoadOp
{
    Clear,
    Load,
}

public enum GpuStoreOp
{
    Store,
    Discard,
}

public enum GpuCompareFunction
{
    Never,
    Less,
    Equal,
    LessEqual,
    Greater,
    NotEqual,
    GreaterEqual,
    Always,
}

public enum GpuPrimitiveTopology
{
    PointList,
    LineList,
    LineStrip,
    TriangleList,
    TriangleStrip,
}

public enum GpuCullMode
{
    None,
    Front,
    Back,
}

public enum GpuFrontFace
{
    Ccw,
    Cw,
}

public enum GpuFilterMode
{
    Nearest,
    Linear,
}

public enum GpuAddressMode
{
    ClampToEdge,
    Repeat,
    MirrorRepeat,
}

public enum GpuIndexFormat
{
    Uint16,
    Uint32,
}

public enum GpuVertexFormat
{
    Uint8,
    Uint8x2,
    Uint8x4,
    Sint8,
    Sint8x2,
    Sint8x4,
    Unorm8,
    Unorm8x2,
    Unorm8x4,
    Snorm8,
    Snorm8x2,
    Snorm8x4,
    Uint16,
    Uint16x2,
    Uint16x4,
    Sint16,
    Sint16x2,
    Sint16x4,
    Unorm16,
    Unorm16x2,
    Unorm16x4,
    Snorm16,
    Snorm16x2,
    Snorm16x4,
    Float16,
    Float16x2,
    Float16x4,
    Float32,
    Float32x2,
    Float32x3,
    Float32x4,
    Uint32,
    Uint32x2,
    Uint32x3,
    Uint32x4,
    Sint32,
    Sint32x2,
    Sint32x3,
    Sint32x4,
    Unorm1010102,
    Unorm8x4Bgra,
}

public enum GpuVertexStepMode
{
    Vertex,
    Instance,
}

public enum GpuBlendFactor
{
    Zero,
    One,
    Src,
    OneMinusSrc,
    SrcAlpha,
    OneMinusSrcAlpha,
    Dst,
    OneMinusDst,
    DstAlpha,
    OneMinusDstAlpha,
    SrcAlphaSaturated,
    Constant,
    OneMinusConstant,
    Src1,
    OneMinusSrc1,
    Src1Alpha,
    OneMinusSrc1Alpha,
}

public enum GpuBlendOperation
{
    Add,
    Subtract,
    ReverseSubtract,
    Min,
    Max,
}

public enum GpuStencilOperation
{
    Keep,
    Zero,
    Replace,
    Invert,
    IncrementClamp,
    DecrementClamp,
    IncrementWrap,
    DecrementWrap,
}

[Flags]
public enum GpuColorWrite : ulong
{
    None = 0,
    Red = 0x1,
    Green = 0x2,
    Blue = 0x4,
    Alpha = 0x8,
    All = 0xF,
}

public enum GpuErrorFilter
{
    Validation,
    OutOfMemory,
    Internal,
}

public enum GpuErrorType
{
    NoError,
    Validation,
    OutOfMemory,
    Internal,
    Unknown,
}

public enum GpuTextureDimension
{
    D1,
    D2,
    D3,
}

public enum GpuTextureViewDimension
{
    D1,
    D2,
    D2Array,
    Cube,
    CubeArray,
    D3,
}

public enum GpuTextureAspect
{
    All,
    StencilOnly,
    DepthOnly,
}

public enum GpuBufferBindingType
{
    Uniform,
    Storage,
    ReadOnlyStorage,
}

public enum GpuSamplerBindingType
{
    Filtering,
    NonFiltering,
    Comparison,
}

public enum GpuTextureSampleType
{
    Float,
    UnfilterableFloat,
    Depth,
    Sint,
    Uint,
}

public enum GpuStorageTextureAccess
{
    WriteOnly,
    ReadOnly,
    ReadWrite,
}

public enum GpuQueryType
{
    Occlusion,
    Timestamp,
}

public enum GpuPresentMode
{
    Fifo,
    FifoRelaxed,
    Immediate,
    Mailbox,
}

public enum GpuCanvasAlphaMode
{
    Opaque,
    Premultiplied,
}

public enum GpuCompilationMessageType
{
    Error,
    Warning,
    Info,
}

public enum GpuDeviceLostReason
{
    Unknown,
    Destroyed,
}

public enum GpuSurfaceAcquireStatus : uint
{
    Unknown = 0,
    SuccessOptimal = 1,
    SuccessSuboptimal = 2,
    Timeout = 3,
    Outdated = 4,
    Lost = 5,
    Error = 6,
    OutOfMemory = 7,
    DeviceLost = 8,
    Occluded = 0x00030001,
}

public static class GpuEnumExtensions
{
    public static string ToWebGpuString(this GpuTextureFormat format) => format switch
    {
        GpuTextureFormat.R8Unorm => "r8unorm",
        GpuTextureFormat.R8Snorm => "r8snorm",
        GpuTextureFormat.R8Uint => "r8uint",
        GpuTextureFormat.R8Sint => "r8sint",
        GpuTextureFormat.R16Uint => "r16uint",
        GpuTextureFormat.R16Sint => "r16sint",
        GpuTextureFormat.R16Float => "r16float",
        GpuTextureFormat.Rg8Unorm => "rg8unorm",
        GpuTextureFormat.Rg8Snorm => "rg8snorm",
        GpuTextureFormat.Rg8Uint => "rg8uint",
        GpuTextureFormat.Rg8Sint => "rg8sint",
        GpuTextureFormat.R32Float => "r32float",
        GpuTextureFormat.R32Uint => "r32uint",
        GpuTextureFormat.R32Sint => "r32sint",
        GpuTextureFormat.Rg16Uint => "rg16uint",
        GpuTextureFormat.Rg16Sint => "rg16sint",
        GpuTextureFormat.Rg16Float => "rg16float",
        GpuTextureFormat.Rgba8Unorm => "rgba8unorm",
        GpuTextureFormat.Rgba8UnormSrgb => "rgba8unorm-srgb",
        GpuTextureFormat.Rgba8Snorm => "rgba8snorm",
        GpuTextureFormat.Rgba8Uint => "rgba8uint",
        GpuTextureFormat.Rgba8Sint => "rgba8sint",
        GpuTextureFormat.Bgra8Unorm => "bgra8unorm",
        GpuTextureFormat.Bgra8UnormSrgb => "bgra8unorm-srgb",
        GpuTextureFormat.Rgb10A2Uint => "rgb10a2uint",
        GpuTextureFormat.Rgb10A2Unorm => "rgb10a2unorm",
        GpuTextureFormat.Rg11B10Ufloat => "rg11b10ufloat",
        GpuTextureFormat.Rgb9E5Ufloat => "rgb9e5ufloat",
        GpuTextureFormat.Rg32Float => "rg32float",
        GpuTextureFormat.Rg32Uint => "rg32uint",
        GpuTextureFormat.Rg32Sint => "rg32sint",
        GpuTextureFormat.Rgba16Uint => "rgba16uint",
        GpuTextureFormat.Rgba16Sint => "rgba16sint",
        GpuTextureFormat.Rgba16Float => "rgba16float",
        GpuTextureFormat.Rgba32Float => "rgba32float",
        GpuTextureFormat.Rgba32Uint => "rgba32uint",
        GpuTextureFormat.Rgba32Sint => "rgba32sint",
        GpuTextureFormat.Stencil8 => "stencil8",
        GpuTextureFormat.Depth16Unorm => "depth16unorm",
        GpuTextureFormat.Depth24Plus => "depth24plus",
        GpuTextureFormat.Depth24PlusStencil8 => "depth24plus-stencil8",
        GpuTextureFormat.Depth32Float => "depth32float",
        GpuTextureFormat.Depth32FloatStencil8 => "depth32float-stencil8",
        GpuTextureFormat.Bc1RgbaUnorm => "bc1-rgba-unorm",
        GpuTextureFormat.Bc1RgbaUnormSrgb => "bc1-rgba-unorm-srgb",
        GpuTextureFormat.Bc2RgbaUnorm => "bc2-rgba-unorm",
        GpuTextureFormat.Bc2RgbaUnormSrgb => "bc2-rgba-unorm-srgb",
        GpuTextureFormat.Bc3RgbaUnorm => "bc3-rgba-unorm",
        GpuTextureFormat.Bc3RgbaUnormSrgb => "bc3-rgba-unorm-srgb",
        GpuTextureFormat.Bc4RUnorm => "bc4-r-unorm",
        GpuTextureFormat.Bc4RSnorm => "bc4-r-snorm",
        GpuTextureFormat.Bc5RgUnorm => "bc5-rg-unorm",
        GpuTextureFormat.Bc5RgSnorm => "bc5-rg-snorm",
        GpuTextureFormat.Bc6HRgbUfloat => "bc6h-rgb-ufloat",
        GpuTextureFormat.Bc6HRgbFloat => "bc6h-rgb-float",
        GpuTextureFormat.Bc7RgbaUnorm => "bc7-rgba-unorm",
        GpuTextureFormat.Bc7RgbaUnormSrgb => "bc7-rgba-unorm-srgb",
        GpuTextureFormat.Etc2Rgb8Unorm => "etc2-rgb8unorm",
        GpuTextureFormat.Etc2Rgb8UnormSrgb => "etc2-rgb8unorm-srgb",
        GpuTextureFormat.Etc2Rgb8A1Unorm => "etc2-rgb8a1unorm",
        GpuTextureFormat.Etc2Rgb8A1UnormSrgb => "etc2-rgb8a1unorm-srgb",
        GpuTextureFormat.Etc2Rgba8Unorm => "etc2-rgba8unorm",
        GpuTextureFormat.Etc2Rgba8UnormSrgb => "etc2-rgba8unorm-srgb",
        GpuTextureFormat.EacR11Unorm => "eac-r11unorm",
        GpuTextureFormat.EacR11Snorm => "eac-r11snorm",
        GpuTextureFormat.EacRg11Unorm => "eac-rg11unorm",
        GpuTextureFormat.EacRg11Snorm => "eac-rg11snorm",
        GpuTextureFormat.Astc4x4Unorm => "astc-4x4-unorm",
        GpuTextureFormat.Astc4x4UnormSrgb => "astc-4x4-unorm-srgb",
        GpuTextureFormat.Astc5x4Unorm => "astc-5x4-unorm",
        GpuTextureFormat.Astc5x4UnormSrgb => "astc-5x4-unorm-srgb",
        GpuTextureFormat.Astc5x5Unorm => "astc-5x5-unorm",
        GpuTextureFormat.Astc5x5UnormSrgb => "astc-5x5-unorm-srgb",
        GpuTextureFormat.Astc6x5Unorm => "astc-6x5-unorm",
        GpuTextureFormat.Astc6x5UnormSrgb => "astc-6x5-unorm-srgb",
        GpuTextureFormat.Astc6x6Unorm => "astc-6x6-unorm",
        GpuTextureFormat.Astc6x6UnormSrgb => "astc-6x6-unorm-srgb",
        GpuTextureFormat.Astc8x5Unorm => "astc-8x5-unorm",
        GpuTextureFormat.Astc8x5UnormSrgb => "astc-8x5-unorm-srgb",
        GpuTextureFormat.Astc8x6Unorm => "astc-8x6-unorm",
        GpuTextureFormat.Astc8x6UnormSrgb => "astc-8x6-unorm-srgb",
        GpuTextureFormat.Astc8x8Unorm => "astc-8x8-unorm",
        GpuTextureFormat.Astc8x8UnormSrgb => "astc-8x8-unorm-srgb",
        GpuTextureFormat.Astc10x5Unorm => "astc-10x5-unorm",
        GpuTextureFormat.Astc10x5UnormSrgb => "astc-10x5-unorm-srgb",
        GpuTextureFormat.Astc10x6Unorm => "astc-10x6-unorm",
        GpuTextureFormat.Astc10x6UnormSrgb => "astc-10x6-unorm-srgb",
        GpuTextureFormat.Astc10x8Unorm => "astc-10x8-unorm",
        GpuTextureFormat.Astc10x8UnormSrgb => "astc-10x8-unorm-srgb",
        GpuTextureFormat.Astc10x10Unorm => "astc-10x10-unorm",
        GpuTextureFormat.Astc10x10UnormSrgb => "astc-10x10-unorm-srgb",
        GpuTextureFormat.Astc12x10Unorm => "astc-12x10-unorm",
        GpuTextureFormat.Astc12x10UnormSrgb => "astc-12x10-unorm-srgb",
        GpuTextureFormat.Astc12x12Unorm => "astc-12x12-unorm",
        GpuTextureFormat.Astc12x12UnormSrgb => "astc-12x12-unorm-srgb",
        _ => "",
    };

    public static GpuTextureFormat ParseTextureFormat(string? value) => value switch
    {
        "r8unorm" => GpuTextureFormat.R8Unorm,
        "r8snorm" => GpuTextureFormat.R8Snorm,
        "r8uint" => GpuTextureFormat.R8Uint,
        "r8sint" => GpuTextureFormat.R8Sint,
        "r16uint" => GpuTextureFormat.R16Uint,
        "r16sint" => GpuTextureFormat.R16Sint,
        "r16float" => GpuTextureFormat.R16Float,
        "rg8unorm" => GpuTextureFormat.Rg8Unorm,
        "rg8snorm" => GpuTextureFormat.Rg8Snorm,
        "rg8uint" => GpuTextureFormat.Rg8Uint,
        "rg8sint" => GpuTextureFormat.Rg8Sint,
        "r32float" => GpuTextureFormat.R32Float,
        "r32uint" => GpuTextureFormat.R32Uint,
        "r32sint" => GpuTextureFormat.R32Sint,
        "rg16uint" => GpuTextureFormat.Rg16Uint,
        "rg16sint" => GpuTextureFormat.Rg16Sint,
        "rg16float" => GpuTextureFormat.Rg16Float,
        "rgba8unorm" => GpuTextureFormat.Rgba8Unorm,
        "rgba8unorm-srgb" => GpuTextureFormat.Rgba8UnormSrgb,
        "rgba8snorm" => GpuTextureFormat.Rgba8Snorm,
        "rgba8uint" => GpuTextureFormat.Rgba8Uint,
        "rgba8sint" => GpuTextureFormat.Rgba8Sint,
        "bgra8unorm" => GpuTextureFormat.Bgra8Unorm,
        "bgra8unorm-srgb" => GpuTextureFormat.Bgra8UnormSrgb,
        "rgb10a2uint" => GpuTextureFormat.Rgb10A2Uint,
        "rgb10a2unorm" => GpuTextureFormat.Rgb10A2Unorm,
        "rg11b10ufloat" => GpuTextureFormat.Rg11B10Ufloat,
        "rgb9e5ufloat" => GpuTextureFormat.Rgb9E5Ufloat,
        "rg32float" => GpuTextureFormat.Rg32Float,
        "rg32uint" => GpuTextureFormat.Rg32Uint,
        "rg32sint" => GpuTextureFormat.Rg32Sint,
        "rgba16uint" => GpuTextureFormat.Rgba16Uint,
        "rgba16sint" => GpuTextureFormat.Rgba16Sint,
        "rgba16float" => GpuTextureFormat.Rgba16Float,
        "rgba32float" => GpuTextureFormat.Rgba32Float,
        "rgba32uint" => GpuTextureFormat.Rgba32Uint,
        "rgba32sint" => GpuTextureFormat.Rgba32Sint,
        "stencil8" => GpuTextureFormat.Stencil8,
        "depth16unorm" => GpuTextureFormat.Depth16Unorm,
        "depth24plus" => GpuTextureFormat.Depth24Plus,
        "depth24plus-stencil8" => GpuTextureFormat.Depth24PlusStencil8,
        "depth32float" => GpuTextureFormat.Depth32Float,
        "depth32float-stencil8" => GpuTextureFormat.Depth32FloatStencil8,
        "bc1-rgba-unorm" => GpuTextureFormat.Bc1RgbaUnorm,
        "bc1-rgba-unorm-srgb" => GpuTextureFormat.Bc1RgbaUnormSrgb,
        "bc2-rgba-unorm" => GpuTextureFormat.Bc2RgbaUnorm,
        "bc2-rgba-unorm-srgb" => GpuTextureFormat.Bc2RgbaUnormSrgb,
        "bc3-rgba-unorm" => GpuTextureFormat.Bc3RgbaUnorm,
        "bc3-rgba-unorm-srgb" => GpuTextureFormat.Bc3RgbaUnormSrgb,
        "bc4-r-unorm" => GpuTextureFormat.Bc4RUnorm,
        "bc4-r-snorm" => GpuTextureFormat.Bc4RSnorm,
        "bc5-rg-unorm" => GpuTextureFormat.Bc5RgUnorm,
        "bc5-rg-snorm" => GpuTextureFormat.Bc5RgSnorm,
        "bc6h-rgb-ufloat" => GpuTextureFormat.Bc6HRgbUfloat,
        "bc6h-rgb-float" => GpuTextureFormat.Bc6HRgbFloat,
        "bc7-rgba-unorm" => GpuTextureFormat.Bc7RgbaUnorm,
        "bc7-rgba-unorm-srgb" => GpuTextureFormat.Bc7RgbaUnormSrgb,
        "etc2-rgb8unorm" => GpuTextureFormat.Etc2Rgb8Unorm,
        "etc2-rgb8unorm-srgb" => GpuTextureFormat.Etc2Rgb8UnormSrgb,
        "etc2-rgb8a1unorm" => GpuTextureFormat.Etc2Rgb8A1Unorm,
        "etc2-rgb8a1unorm-srgb" => GpuTextureFormat.Etc2Rgb8A1UnormSrgb,
        "etc2-rgba8unorm" => GpuTextureFormat.Etc2Rgba8Unorm,
        "etc2-rgba8unorm-srgb" => GpuTextureFormat.Etc2Rgba8UnormSrgb,
        "eac-r11unorm" => GpuTextureFormat.EacR11Unorm,
        "eac-r11snorm" => GpuTextureFormat.EacR11Snorm,
        "eac-rg11unorm" => GpuTextureFormat.EacRg11Unorm,
        "eac-rg11snorm" => GpuTextureFormat.EacRg11Snorm,
        "astc-4x4-unorm" => GpuTextureFormat.Astc4x4Unorm,
        "astc-4x4-unorm-srgb" => GpuTextureFormat.Astc4x4UnormSrgb,
        "astc-5x4-unorm" => GpuTextureFormat.Astc5x4Unorm,
        "astc-5x4-unorm-srgb" => GpuTextureFormat.Astc5x4UnormSrgb,
        "astc-5x5-unorm" => GpuTextureFormat.Astc5x5Unorm,
        "astc-5x5-unorm-srgb" => GpuTextureFormat.Astc5x5UnormSrgb,
        "astc-6x5-unorm" => GpuTextureFormat.Astc6x5Unorm,
        "astc-6x5-unorm-srgb" => GpuTextureFormat.Astc6x5UnormSrgb,
        "astc-6x6-unorm" => GpuTextureFormat.Astc6x6Unorm,
        "astc-6x6-unorm-srgb" => GpuTextureFormat.Astc6x6UnormSrgb,
        "astc-8x5-unorm" => GpuTextureFormat.Astc8x5Unorm,
        "astc-8x5-unorm-srgb" => GpuTextureFormat.Astc8x5UnormSrgb,
        "astc-8x6-unorm" => GpuTextureFormat.Astc8x6Unorm,
        "astc-8x6-unorm-srgb" => GpuTextureFormat.Astc8x6UnormSrgb,
        "astc-8x8-unorm" => GpuTextureFormat.Astc8x8Unorm,
        "astc-8x8-unorm-srgb" => GpuTextureFormat.Astc8x8UnormSrgb,
        "astc-10x5-unorm" => GpuTextureFormat.Astc10x5Unorm,
        "astc-10x5-unorm-srgb" => GpuTextureFormat.Astc10x5UnormSrgb,
        "astc-10x6-unorm" => GpuTextureFormat.Astc10x6Unorm,
        "astc-10x6-unorm-srgb" => GpuTextureFormat.Astc10x6UnormSrgb,
        "astc-10x8-unorm" => GpuTextureFormat.Astc10x8Unorm,
        "astc-10x8-unorm-srgb" => GpuTextureFormat.Astc10x8UnormSrgb,
        "astc-10x10-unorm" => GpuTextureFormat.Astc10x10Unorm,
        "astc-10x10-unorm-srgb" => GpuTextureFormat.Astc10x10UnormSrgb,
        "astc-12x10-unorm" => GpuTextureFormat.Astc12x10Unorm,
        "astc-12x10-unorm-srgb" => GpuTextureFormat.Astc12x10UnormSrgb,
        "astc-12x12-unorm" => GpuTextureFormat.Astc12x12Unorm,
        "astc-12x12-unorm-srgb" => GpuTextureFormat.Astc12x12UnormSrgb,
        _ => GpuTextureFormat.Undefined,
    };

    /// <summary>Bytes of one texel for an uncompressed color format, or null otherwise.</summary>
    public static int? TexelByteSize(this GpuTextureFormat format) => format switch
    {
        GpuTextureFormat.R8Unorm or GpuTextureFormat.R8Snorm or GpuTextureFormat.R8Uint or GpuTextureFormat.R8Sint => 1,
        GpuTextureFormat.R16Uint or GpuTextureFormat.R16Sint or GpuTextureFormat.R16Float => 2,
        GpuTextureFormat.Rg8Unorm or GpuTextureFormat.Rg8Snorm or GpuTextureFormat.Rg8Uint or GpuTextureFormat.Rg8Sint => 2,
        GpuTextureFormat.R32Float or GpuTextureFormat.R32Uint or GpuTextureFormat.R32Sint => 4,
        GpuTextureFormat.Rg16Uint or GpuTextureFormat.Rg16Sint or GpuTextureFormat.Rg16Float => 4,
        GpuTextureFormat.Rgba8Unorm or GpuTextureFormat.Rgba8UnormSrgb or GpuTextureFormat.Rgba8Snorm or GpuTextureFormat.Rgba8Uint or GpuTextureFormat.Rgba8Sint => 4,
        GpuTextureFormat.Bgra8Unorm or GpuTextureFormat.Bgra8UnormSrgb => 4,
        GpuTextureFormat.Rg32Float or GpuTextureFormat.Rg32Uint or GpuTextureFormat.Rg32Sint => 8,
        GpuTextureFormat.Rgba16Uint or GpuTextureFormat.Rgba16Sint or GpuTextureFormat.Rgba16Float => 8,
        GpuTextureFormat.Rgba32Float or GpuTextureFormat.Rgba32Uint or GpuTextureFormat.Rgba32Sint => 16,
        _ => null,
    };

    /// <summary>Texel block width, height and byte size; uncompressed formats are 1x1 blocks.</summary>
    public static (uint Width, uint Height, uint Bytes) BlockFootprint(this GpuTextureFormat format)
    {
        if (format.TexelByteSize() is int texel) return (1, 1, (uint)texel);
        return format switch
        {
            GpuTextureFormat.Stencil8 => (1, 1, 1),
            GpuTextureFormat.Depth16Unorm => (1, 1, 2),
            GpuTextureFormat.Depth24Plus or GpuTextureFormat.Depth24PlusStencil8 or GpuTextureFormat.Depth32Float => (1, 1, 4),
            GpuTextureFormat.Depth32FloatStencil8 => (1, 1, 8),
            GpuTextureFormat.Rgb10A2Uint or GpuTextureFormat.Rgb10A2Unorm or GpuTextureFormat.Rg11B10Ufloat or GpuTextureFormat.Rgb9E5Ufloat => (1, 1, 4),
            GpuTextureFormat.Bc1RgbaUnorm or GpuTextureFormat.Bc1RgbaUnormSrgb or GpuTextureFormat.Bc4RUnorm or GpuTextureFormat.Bc4RSnorm => (4, 4, 8),
            GpuTextureFormat.Etc2Rgb8Unorm or GpuTextureFormat.Etc2Rgb8UnormSrgb or GpuTextureFormat.Etc2Rgb8A1Unorm or GpuTextureFormat.Etc2Rgb8A1UnormSrgb => (4, 4, 8),
            GpuTextureFormat.EacR11Unorm or GpuTextureFormat.EacR11Snorm => (4, 4, 8),
            >= GpuTextureFormat.Bc2RgbaUnorm and <= GpuTextureFormat.EacRg11Snorm => (4, 4, 16),
            >= GpuTextureFormat.Astc4x4Unorm and <= GpuTextureFormat.Astc12x12UnormSrgb => AstcBlock(format),
            _ => (1, 1, 4),
        };
    }

    private static (uint Width, uint Height, uint Bytes) AstcBlock(GpuTextureFormat format) => format switch
    {
        GpuTextureFormat.Astc4x4Unorm or GpuTextureFormat.Astc4x4UnormSrgb => (4, 4, 16),
        GpuTextureFormat.Astc5x4Unorm or GpuTextureFormat.Astc5x4UnormSrgb => (5, 4, 16),
        GpuTextureFormat.Astc5x5Unorm or GpuTextureFormat.Astc5x5UnormSrgb => (5, 5, 16),
        GpuTextureFormat.Astc6x5Unorm or GpuTextureFormat.Astc6x5UnormSrgb => (6, 5, 16),
        GpuTextureFormat.Astc6x6Unorm or GpuTextureFormat.Astc6x6UnormSrgb => (6, 6, 16),
        GpuTextureFormat.Astc8x5Unorm or GpuTextureFormat.Astc8x5UnormSrgb => (8, 5, 16),
        GpuTextureFormat.Astc8x6Unorm or GpuTextureFormat.Astc8x6UnormSrgb => (8, 6, 16),
        GpuTextureFormat.Astc8x8Unorm or GpuTextureFormat.Astc8x8UnormSrgb => (8, 8, 16),
        GpuTextureFormat.Astc10x5Unorm or GpuTextureFormat.Astc10x5UnormSrgb => (10, 5, 16),
        GpuTextureFormat.Astc10x6Unorm or GpuTextureFormat.Astc10x6UnormSrgb => (10, 6, 16),
        GpuTextureFormat.Astc10x8Unorm or GpuTextureFormat.Astc10x8UnormSrgb => (10, 8, 16),
        GpuTextureFormat.Astc10x10Unorm or GpuTextureFormat.Astc10x10UnormSrgb => (10, 10, 16),
        GpuTextureFormat.Astc12x10Unorm or GpuTextureFormat.Astc12x10UnormSrgb => (12, 10, 16),
        _ => (12, 12, 16),
    };

    public static bool HasDepth(this GpuTextureFormat format) => format is
        GpuTextureFormat.Depth16Unorm or
        GpuTextureFormat.Depth24Plus or
        GpuTextureFormat.Depth24PlusStencil8 or
        GpuTextureFormat.Depth32Float or
        GpuTextureFormat.Depth32FloatStencil8;

    public static bool HasStencil(this GpuTextureFormat format) => format is
        GpuTextureFormat.Stencil8 or
        GpuTextureFormat.Depth24PlusStencil8 or
        GpuTextureFormat.Depth32FloatStencil8;

    public static bool IsCompressed(this GpuTextureFormat format) =>
        format is >= GpuTextureFormat.Bc1RgbaUnorm and <= GpuTextureFormat.Astc12x12UnormSrgb;

    public static bool IsSrgb(this GpuTextureFormat format) => format is
        GpuTextureFormat.Rgba8UnormSrgb or
        GpuTextureFormat.Bgra8UnormSrgb or
        GpuTextureFormat.Bc1RgbaUnormSrgb or
        GpuTextureFormat.Bc2RgbaUnormSrgb or
        GpuTextureFormat.Bc3RgbaUnormSrgb or
        GpuTextureFormat.Bc7RgbaUnormSrgb or
        GpuTextureFormat.Etc2Rgb8UnormSrgb or
        GpuTextureFormat.Etc2Rgb8A1UnormSrgb or
        GpuTextureFormat.Etc2Rgba8UnormSrgb or
        GpuTextureFormat.Astc4x4UnormSrgb or
        GpuTextureFormat.Astc5x4UnormSrgb or
        GpuTextureFormat.Astc5x5UnormSrgb or
        GpuTextureFormat.Astc6x5UnormSrgb or
        GpuTextureFormat.Astc6x6UnormSrgb or
        GpuTextureFormat.Astc8x5UnormSrgb or
        GpuTextureFormat.Astc8x6UnormSrgb or
        GpuTextureFormat.Astc8x8UnormSrgb or
        GpuTextureFormat.Astc10x5UnormSrgb or
        GpuTextureFormat.Astc10x6UnormSrgb or
        GpuTextureFormat.Astc10x8UnormSrgb or
        GpuTextureFormat.Astc10x10UnormSrgb or
        GpuTextureFormat.Astc12x10UnormSrgb or
        GpuTextureFormat.Astc12x12UnormSrgb;

    public static string? RequiredCompressionFeature(this GpuTextureFormat format) => format switch
    {
        >= GpuTextureFormat.Bc1RgbaUnorm and <= GpuTextureFormat.Bc7RgbaUnormSrgb => "texture-compression-bc",
        >= GpuTextureFormat.Etc2Rgb8Unorm and <= GpuTextureFormat.EacRg11Snorm => "texture-compression-etc2",
        >= GpuTextureFormat.Astc4x4Unorm and <= GpuTextureFormat.Astc12x12UnormSrgb => "texture-compression-astc",
        _ => null,
    };

    public static string ToWebGpuString(this GpuLoadOp op) => op switch
    {
        GpuLoadOp.Clear => "clear",
        GpuLoadOp.Load => "load",
        _ => "clear",
    };

    public static string ToWebGpuString(this GpuStoreOp op) => op switch
    {
        GpuStoreOp.Store => "store",
        GpuStoreOp.Discard => "discard",
        _ => "store",
    };

    public static string ToWebGpuString(this GpuCompareFunction fn) => fn switch
    {
        GpuCompareFunction.Never => "never",
        GpuCompareFunction.Less => "less",
        GpuCompareFunction.Equal => "equal",
        GpuCompareFunction.LessEqual => "less-equal",
        GpuCompareFunction.Greater => "greater",
        GpuCompareFunction.NotEqual => "not-equal",
        GpuCompareFunction.GreaterEqual => "greater-equal",
        GpuCompareFunction.Always => "always",
        _ => "always",
    };

    public static string ToWebGpuString(this GpuPrimitiveTopology topology) => topology switch
    {
        GpuPrimitiveTopology.PointList => "point-list",
        GpuPrimitiveTopology.LineList => "line-list",
        GpuPrimitiveTopology.LineStrip => "line-strip",
        GpuPrimitiveTopology.TriangleStrip => "triangle-strip",
        _ => "triangle-list",
    };

    public static string ToWebGpuString(this GpuCullMode mode) => mode switch
    {
        GpuCullMode.Front => "front",
        GpuCullMode.Back => "back",
        _ => "none",
    };

    public static string ToWebGpuString(this GpuFrontFace face) => face switch
    {
        GpuFrontFace.Cw => "cw",
        _ => "ccw",
    };

    public static string ToWebGpuString(this GpuFilterMode mode) => mode switch
    {
        GpuFilterMode.Linear => "linear",
        _ => "nearest",
    };

    public static string ToWebGpuString(this GpuAddressMode mode) => mode switch
    {
        GpuAddressMode.Repeat => "repeat",
        GpuAddressMode.MirrorRepeat => "mirror-repeat",
        _ => "clamp-to-edge",
    };

    public static string ToWebGpuString(this GpuIndexFormat format) => format switch
    {
        GpuIndexFormat.Uint32 => "uint32",
        _ => "uint16",
    };

    public static string ToWebGpuString(this GpuVertexStepMode mode) => mode switch
    {
        GpuVertexStepMode.Instance => "instance",
        _ => "vertex",
    };

    public static string ToWebGpuString(this GpuVertexFormat format) => format switch
    {
        GpuVertexFormat.Uint8 => "uint8",
        GpuVertexFormat.Uint8x2 => "uint8x2",
        GpuVertexFormat.Uint8x4 => "uint8x4",
        GpuVertexFormat.Sint8 => "sint8",
        GpuVertexFormat.Sint8x2 => "sint8x2",
        GpuVertexFormat.Sint8x4 => "sint8x4",
        GpuVertexFormat.Unorm8 => "unorm8",
        GpuVertexFormat.Unorm8x2 => "unorm8x2",
        GpuVertexFormat.Unorm8x4 => "unorm8x4",
        GpuVertexFormat.Snorm8 => "snorm8",
        GpuVertexFormat.Snorm8x2 => "snorm8x2",
        GpuVertexFormat.Snorm8x4 => "snorm8x4",
        GpuVertexFormat.Uint16 => "uint16",
        GpuVertexFormat.Uint16x2 => "uint16x2",
        GpuVertexFormat.Uint16x4 => "uint16x4",
        GpuVertexFormat.Sint16 => "sint16",
        GpuVertexFormat.Sint16x2 => "sint16x2",
        GpuVertexFormat.Sint16x4 => "sint16x4",
        GpuVertexFormat.Unorm16 => "unorm16",
        GpuVertexFormat.Unorm16x2 => "unorm16x2",
        GpuVertexFormat.Unorm16x4 => "unorm16x4",
        GpuVertexFormat.Snorm16 => "snorm16",
        GpuVertexFormat.Snorm16x2 => "snorm16x2",
        GpuVertexFormat.Snorm16x4 => "snorm16x4",
        GpuVertexFormat.Float16 => "float16",
        GpuVertexFormat.Float16x2 => "float16x2",
        GpuVertexFormat.Float16x4 => "float16x4",
        GpuVertexFormat.Float32 => "float32",
        GpuVertexFormat.Float32x2 => "float32x2",
        GpuVertexFormat.Float32x3 => "float32x3",
        GpuVertexFormat.Float32x4 => "float32x4",
        GpuVertexFormat.Uint32 => "uint32",
        GpuVertexFormat.Uint32x2 => "uint32x2",
        GpuVertexFormat.Uint32x3 => "uint32x3",
        GpuVertexFormat.Uint32x4 => "uint32x4",
        GpuVertexFormat.Sint32 => "sint32",
        GpuVertexFormat.Sint32x2 => "sint32x2",
        GpuVertexFormat.Sint32x3 => "sint32x3",
        GpuVertexFormat.Sint32x4 => "sint32x4",
        GpuVertexFormat.Unorm1010102 => "unorm10-10-10-2",
        GpuVertexFormat.Unorm8x4Bgra => "unorm8x4-bgra",
        _ => "float32",
    };

    public static string ToWebGpuString(this GpuBlendFactor factor) => factor switch
    {
        GpuBlendFactor.Zero => "zero",
        GpuBlendFactor.One => "one",
        GpuBlendFactor.Src => "src",
        GpuBlendFactor.OneMinusSrc => "one-minus-src",
        GpuBlendFactor.SrcAlpha => "src-alpha",
        GpuBlendFactor.OneMinusSrcAlpha => "one-minus-src-alpha",
        GpuBlendFactor.Dst => "dst",
        GpuBlendFactor.OneMinusDst => "one-minus-dst",
        GpuBlendFactor.DstAlpha => "dst-alpha",
        GpuBlendFactor.OneMinusDstAlpha => "one-minus-dst-alpha",
        GpuBlendFactor.SrcAlphaSaturated => "src-alpha-saturated",
        GpuBlendFactor.Constant => "constant",
        GpuBlendFactor.OneMinusConstant => "one-minus-constant",
        GpuBlendFactor.Src1 => "src1",
        GpuBlendFactor.OneMinusSrc1 => "one-minus-src1",
        GpuBlendFactor.Src1Alpha => "src1-alpha",
        GpuBlendFactor.OneMinusSrc1Alpha => "one-minus-src1-alpha",
        _ => "one",
    };

    public static string ToWebGpuString(this GpuBlendOperation op) => op switch
    {
        GpuBlendOperation.Subtract => "subtract",
        GpuBlendOperation.ReverseSubtract => "reverse-subtract",
        GpuBlendOperation.Min => "min",
        GpuBlendOperation.Max => "max",
        _ => "add",
    };

    public static string ToWebGpuString(this GpuStencilOperation op) => op switch
    {
        GpuStencilOperation.Zero => "zero",
        GpuStencilOperation.Replace => "replace",
        GpuStencilOperation.Invert => "invert",
        GpuStencilOperation.IncrementClamp => "increment-clamp",
        GpuStencilOperation.DecrementClamp => "decrement-clamp",
        GpuStencilOperation.IncrementWrap => "increment-wrap",
        GpuStencilOperation.DecrementWrap => "decrement-wrap",
        _ => "keep",
    };

    public static string ToWebGpuString(this GpuErrorFilter filter) => filter switch
    {
        GpuErrorFilter.OutOfMemory => "out-of-memory",
        GpuErrorFilter.Internal => "internal",
        _ => "validation",
    };

    public static string ToWebGpuString(this GpuTextureDimension dimension) => dimension switch
    {
        GpuTextureDimension.D1 => "1d",
        GpuTextureDimension.D3 => "3d",
        _ => "2d",
    };

    public static string ToWebGpuString(this GpuTextureViewDimension dimension) => dimension switch
    {
        GpuTextureViewDimension.D1 => "1d",
        GpuTextureViewDimension.D2 => "2d",
        GpuTextureViewDimension.D2Array => "2d-array",
        GpuTextureViewDimension.Cube => "cube",
        GpuTextureViewDimension.CubeArray => "cube-array",
        GpuTextureViewDimension.D3 => "3d",
        _ => "2d",
    };

    public static string ToWebGpuString(this GpuTextureAspect aspect) => aspect switch
    {
        GpuTextureAspect.StencilOnly => "stencil-only",
        GpuTextureAspect.DepthOnly => "depth-only",
        _ => "all",
    };

    public static string ToWebGpuString(this GpuBufferBindingType type) => type switch
    {
        GpuBufferBindingType.Storage => "storage",
        GpuBufferBindingType.ReadOnlyStorage => "read-only-storage",
        _ => "uniform",
    };

    public static string ToWebGpuString(this GpuSamplerBindingType type) => type switch
    {
        GpuSamplerBindingType.NonFiltering => "non-filtering",
        GpuSamplerBindingType.Comparison => "comparison",
        _ => "filtering",
    };

    public static string ToWebGpuString(this GpuTextureSampleType type) => type switch
    {
        GpuTextureSampleType.UnfilterableFloat => "unfilterable-float",
        GpuTextureSampleType.Depth => "depth",
        GpuTextureSampleType.Sint => "sint",
        GpuTextureSampleType.Uint => "uint",
        _ => "float",
    };

    public static string ToWebGpuString(this GpuStorageTextureAccess access) => access switch
    {
        GpuStorageTextureAccess.ReadOnly => "read-only",
        GpuStorageTextureAccess.ReadWrite => "read-write",
        _ => "write-only",
    };

    public static string ToWebGpuString(this GpuQueryType type) => type switch
    {
        GpuQueryType.Timestamp => "timestamp",
        _ => "occlusion",
    };

    public static string ToWebGpuString(this GpuPresentMode mode) => mode switch
    {
        GpuPresentMode.FifoRelaxed => "fifo-relaxed",
        GpuPresentMode.Immediate => "immediate",
        GpuPresentMode.Mailbox => "mailbox",
        _ => "fifo",
    };

    public static string ToWebGpuString(this GpuCanvasAlphaMode mode) => mode switch
    {
        GpuCanvasAlphaMode.Premultiplied => "premultiplied",
        _ => "opaque",
    };
}
