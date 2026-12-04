#pragma once

#include <webgpu/webgpu.h>
#include <webgpu/wgpu.h>

#include <cstring>
#include <string>

namespace icicle::wgpu_ffi {

inline WGPUStringView sv(const std::string& s) {
  if (s.empty()) return {nullptr, 0};
  return {s.c_str(), s.size()};
}

inline std::string fromSv(WGPUStringView v) {
  if (!v.data) return "";
  if (v.length == WGPU_STRLEN) return std::string(v.data);
  return std::string(v.data, v.length);
}

inline WGPUTextureFormat parseTextureFormat(const std::string& s) {
  if (s == "r8unorm") return WGPUTextureFormat_R8Unorm;
  if (s == "r8snorm") return WGPUTextureFormat_R8Snorm;
  if (s == "r8uint") return WGPUTextureFormat_R8Uint;
  if (s == "r8sint") return WGPUTextureFormat_R8Sint;
  if (s == "r16uint") return WGPUTextureFormat_R16Uint;
  if (s == "r16sint") return WGPUTextureFormat_R16Sint;
  if (s == "r16float") return WGPUTextureFormat_R16Float;
  if (s == "rg8unorm") return WGPUTextureFormat_RG8Unorm;
  if (s == "rg8snorm") return WGPUTextureFormat_RG8Snorm;
  if (s == "rg8uint") return WGPUTextureFormat_RG8Uint;
  if (s == "rg8sint") return WGPUTextureFormat_RG8Sint;
  if (s == "r32float") return WGPUTextureFormat_R32Float;
  if (s == "r32uint") return WGPUTextureFormat_R32Uint;
  if (s == "r32sint") return WGPUTextureFormat_R32Sint;
  if (s == "rg16uint") return WGPUTextureFormat_RG16Uint;
  if (s == "rg16sint") return WGPUTextureFormat_RG16Sint;
  if (s == "rg16float") return WGPUTextureFormat_RG16Float;
  if (s == "rgba8unorm") return WGPUTextureFormat_RGBA8Unorm;
  if (s == "rgba8unorm-srgb") return WGPUTextureFormat_RGBA8UnormSrgb;
  if (s == "rgba8snorm") return WGPUTextureFormat_RGBA8Snorm;
  if (s == "rgba8uint") return WGPUTextureFormat_RGBA8Uint;
  if (s == "rgba8sint") return WGPUTextureFormat_RGBA8Sint;
  if (s == "bgra8unorm") return WGPUTextureFormat_BGRA8Unorm;
  if (s == "bgra8unorm-srgb") return WGPUTextureFormat_BGRA8UnormSrgb;
  if (s == "rgb10a2uint") return WGPUTextureFormat_RGB10A2Uint;
  if (s == "rgb10a2unorm") return WGPUTextureFormat_RGB10A2Unorm;
  if (s == "rg11b10ufloat") return WGPUTextureFormat_RG11B10Ufloat;
  if (s == "rgb9e5ufloat") return WGPUTextureFormat_RGB9E5Ufloat;
  if (s == "rg32float") return WGPUTextureFormat_RG32Float;
  if (s == "rg32uint") return WGPUTextureFormat_RG32Uint;
  if (s == "rg32sint") return WGPUTextureFormat_RG32Sint;
  if (s == "rgba16uint") return WGPUTextureFormat_RGBA16Uint;
  if (s == "rgba16sint") return WGPUTextureFormat_RGBA16Sint;
  if (s == "rgba16float") return WGPUTextureFormat_RGBA16Float;
  if (s == "rgba32float") return WGPUTextureFormat_RGBA32Float;
  if (s == "rgba32uint") return WGPUTextureFormat_RGBA32Uint;
  if (s == "rgba32sint") return WGPUTextureFormat_RGBA32Sint;
  if (s == "stencil8") return WGPUTextureFormat_Stencil8;
  if (s == "depth16unorm") return WGPUTextureFormat_Depth16Unorm;
  if (s == "depth24plus") return WGPUTextureFormat_Depth24Plus;
  if (s == "depth24plus-stencil8") return WGPUTextureFormat_Depth24PlusStencil8;
  if (s == "depth32float") return WGPUTextureFormat_Depth32Float;
  if (s == "depth32float-stencil8") return WGPUTextureFormat_Depth32FloatStencil8;
  if (s == "bc1-rgba-unorm") return WGPUTextureFormat_BC1RGBAUnorm;
  if (s == "bc1-rgba-unorm-srgb") return WGPUTextureFormat_BC1RGBAUnormSrgb;
  if (s == "bc2-rgba-unorm") return WGPUTextureFormat_BC2RGBAUnorm;
  if (s == "bc2-rgba-unorm-srgb") return WGPUTextureFormat_BC2RGBAUnormSrgb;
  if (s == "bc3-rgba-unorm") return WGPUTextureFormat_BC3RGBAUnorm;
  if (s == "bc3-rgba-unorm-srgb") return WGPUTextureFormat_BC3RGBAUnormSrgb;
  if (s == "bc4-r-unorm") return WGPUTextureFormat_BC4RUnorm;
  if (s == "bc4-r-snorm") return WGPUTextureFormat_BC4RSnorm;
  if (s == "bc5-rg-unorm") return WGPUTextureFormat_BC5RGUnorm;
  if (s == "bc5-rg-snorm") return WGPUTextureFormat_BC5RGSnorm;
  if (s == "bc6h-rgb-ufloat") return WGPUTextureFormat_BC6HRGBUfloat;
  if (s == "bc6h-rgb-float") return WGPUTextureFormat_BC6HRGBFloat;
  if (s == "bc7-rgba-unorm") return WGPUTextureFormat_BC7RGBAUnorm;
  if (s == "bc7-rgba-unorm-srgb") return WGPUTextureFormat_BC7RGBAUnormSrgb;
  if (s == "etc2-rgb8unorm") return WGPUTextureFormat_ETC2RGB8Unorm;
  if (s == "etc2-rgb8unorm-srgb") return WGPUTextureFormat_ETC2RGB8UnormSrgb;
  if (s == "etc2-rgb8a1unorm") return WGPUTextureFormat_ETC2RGB8A1Unorm;
  if (s == "etc2-rgb8a1unorm-srgb") return WGPUTextureFormat_ETC2RGB8A1UnormSrgb;
  if (s == "etc2-rgba8unorm") return WGPUTextureFormat_ETC2RGBA8Unorm;
  if (s == "etc2-rgba8unorm-srgb") return WGPUTextureFormat_ETC2RGBA8UnormSrgb;
  if (s == "eac-r11unorm") return WGPUTextureFormat_EACR11Unorm;
  if (s == "eac-r11snorm") return WGPUTextureFormat_EACR11Snorm;
  if (s == "eac-rg11unorm") return WGPUTextureFormat_EACRG11Unorm;
  if (s == "eac-rg11snorm") return WGPUTextureFormat_EACRG11Snorm;
  if (s == "astc-4x4-unorm") return WGPUTextureFormat_ASTC4x4Unorm;
  if (s == "astc-4x4-unorm-srgb") return WGPUTextureFormat_ASTC4x4UnormSrgb;
  if (s == "astc-5x4-unorm") return WGPUTextureFormat_ASTC5x4Unorm;
  if (s == "astc-5x4-unorm-srgb") return WGPUTextureFormat_ASTC5x4UnormSrgb;
  if (s == "astc-5x5-unorm") return WGPUTextureFormat_ASTC5x5Unorm;
  if (s == "astc-5x5-unorm-srgb") return WGPUTextureFormat_ASTC5x5UnormSrgb;
  if (s == "astc-6x5-unorm") return WGPUTextureFormat_ASTC6x5Unorm;
  if (s == "astc-6x5-unorm-srgb") return WGPUTextureFormat_ASTC6x5UnormSrgb;
  if (s == "astc-6x6-unorm") return WGPUTextureFormat_ASTC6x6Unorm;
  if (s == "astc-6x6-unorm-srgb") return WGPUTextureFormat_ASTC6x6UnormSrgb;
  if (s == "astc-8x5-unorm") return WGPUTextureFormat_ASTC8x5Unorm;
  if (s == "astc-8x5-unorm-srgb") return WGPUTextureFormat_ASTC8x5UnormSrgb;
  if (s == "astc-8x6-unorm") return WGPUTextureFormat_ASTC8x6Unorm;
  if (s == "astc-8x6-unorm-srgb") return WGPUTextureFormat_ASTC8x6UnormSrgb;
  if (s == "astc-8x8-unorm") return WGPUTextureFormat_ASTC8x8Unorm;
  if (s == "astc-8x8-unorm-srgb") return WGPUTextureFormat_ASTC8x8UnormSrgb;
  if (s == "astc-10x5-unorm") return WGPUTextureFormat_ASTC10x5Unorm;
  if (s == "astc-10x5-unorm-srgb") return WGPUTextureFormat_ASTC10x5UnormSrgb;
  if (s == "astc-10x6-unorm") return WGPUTextureFormat_ASTC10x6Unorm;
  if (s == "astc-10x6-unorm-srgb") return WGPUTextureFormat_ASTC10x6UnormSrgb;
  if (s == "astc-10x8-unorm") return WGPUTextureFormat_ASTC10x8Unorm;
  if (s == "astc-10x8-unorm-srgb") return WGPUTextureFormat_ASTC10x8UnormSrgb;
  if (s == "astc-10x10-unorm") return WGPUTextureFormat_ASTC10x10Unorm;
  if (s == "astc-10x10-unorm-srgb") return WGPUTextureFormat_ASTC10x10UnormSrgb;
  if (s == "astc-12x10-unorm") return WGPUTextureFormat_ASTC12x10Unorm;
  if (s == "astc-12x10-unorm-srgb") return WGPUTextureFormat_ASTC12x10UnormSrgb;
  if (s == "astc-12x12-unorm") return WGPUTextureFormat_ASTC12x12Unorm;
  if (s == "astc-12x12-unorm-srgb") return WGPUTextureFormat_ASTC12x12UnormSrgb;
  return WGPUTextureFormat_Undefined;
}

inline const char* textureFormatToStr(WGPUTextureFormat f) {
  switch (f) {
    case WGPUTextureFormat_R8Unorm: return "r8unorm";
    case WGPUTextureFormat_R8Snorm: return "r8snorm";
    case WGPUTextureFormat_R8Uint: return "r8uint";
    case WGPUTextureFormat_R8Sint: return "r8sint";
    case WGPUTextureFormat_R16Uint: return "r16uint";
    case WGPUTextureFormat_R16Sint: return "r16sint";
    case WGPUTextureFormat_R16Float: return "r16float";
    case WGPUTextureFormat_RG8Unorm: return "rg8unorm";
    case WGPUTextureFormat_RG8Snorm: return "rg8snorm";
    case WGPUTextureFormat_RG8Uint: return "rg8uint";
    case WGPUTextureFormat_RG8Sint: return "rg8sint";
    case WGPUTextureFormat_R32Float: return "r32float";
    case WGPUTextureFormat_R32Uint: return "r32uint";
    case WGPUTextureFormat_R32Sint: return "r32sint";
    case WGPUTextureFormat_RG16Uint: return "rg16uint";
    case WGPUTextureFormat_RG16Sint: return "rg16sint";
    case WGPUTextureFormat_RG16Float: return "rg16float";
    case WGPUTextureFormat_RGBA8Unorm: return "rgba8unorm";
    case WGPUTextureFormat_RGBA8UnormSrgb: return "rgba8unorm-srgb";
    case WGPUTextureFormat_RGBA8Snorm: return "rgba8snorm";
    case WGPUTextureFormat_RGBA8Uint: return "rgba8uint";
    case WGPUTextureFormat_RGBA8Sint: return "rgba8sint";
    case WGPUTextureFormat_BGRA8Unorm: return "bgra8unorm";
    case WGPUTextureFormat_BGRA8UnormSrgb: return "bgra8unorm-srgb";
    case WGPUTextureFormat_RGB10A2Uint: return "rgb10a2uint";
    case WGPUTextureFormat_RGB10A2Unorm: return "rgb10a2unorm";
    case WGPUTextureFormat_RG11B10Ufloat: return "rg11b10ufloat";
    case WGPUTextureFormat_RGB9E5Ufloat: return "rgb9e5ufloat";
    case WGPUTextureFormat_RG32Float: return "rg32float";
    case WGPUTextureFormat_RG32Uint: return "rg32uint";
    case WGPUTextureFormat_RG32Sint: return "rg32sint";
    case WGPUTextureFormat_RGBA16Uint: return "rgba16uint";
    case WGPUTextureFormat_RGBA16Sint: return "rgba16sint";
    case WGPUTextureFormat_RGBA16Float: return "rgba16float";
    case WGPUTextureFormat_RGBA32Float: return "rgba32float";
    case WGPUTextureFormat_RGBA32Uint: return "rgba32uint";
    case WGPUTextureFormat_RGBA32Sint: return "rgba32sint";
    case WGPUTextureFormat_Stencil8: return "stencil8";
    case WGPUTextureFormat_Depth16Unorm: return "depth16unorm";
    case WGPUTextureFormat_Depth24Plus: return "depth24plus";
    case WGPUTextureFormat_Depth24PlusStencil8: return "depth24plus-stencil8";
    case WGPUTextureFormat_Depth32Float: return "depth32float";
    case WGPUTextureFormat_Depth32FloatStencil8: return "depth32float-stencil8";
    case WGPUTextureFormat_BC1RGBAUnorm: return "bc1-rgba-unorm";
    case WGPUTextureFormat_BC1RGBAUnormSrgb: return "bc1-rgba-unorm-srgb";
    case WGPUTextureFormat_BC2RGBAUnorm: return "bc2-rgba-unorm";
    case WGPUTextureFormat_BC2RGBAUnormSrgb: return "bc2-rgba-unorm-srgb";
    case WGPUTextureFormat_BC3RGBAUnorm: return "bc3-rgba-unorm";
    case WGPUTextureFormat_BC3RGBAUnormSrgb: return "bc3-rgba-unorm-srgb";
    case WGPUTextureFormat_BC4RUnorm: return "bc4-r-unorm";
    case WGPUTextureFormat_BC4RSnorm: return "bc4-r-snorm";
    case WGPUTextureFormat_BC5RGUnorm: return "bc5-rg-unorm";
    case WGPUTextureFormat_BC5RGSnorm: return "bc5-rg-snorm";
    case WGPUTextureFormat_BC6HRGBUfloat: return "bc6h-rgb-ufloat";
    case WGPUTextureFormat_BC6HRGBFloat: return "bc6h-rgb-float";
    case WGPUTextureFormat_BC7RGBAUnorm: return "bc7-rgba-unorm";
    case WGPUTextureFormat_BC7RGBAUnormSrgb: return "bc7-rgba-unorm-srgb";
    default: return "rgba8unorm";
  }
}

inline WGPUTextureDimension parseTextureDimension(const std::string& s) {
  if (s == "1d") return WGPUTextureDimension_1D;
  if (s == "3d") return WGPUTextureDimension_3D;
  return WGPUTextureDimension_2D;
}

inline WGPUTextureViewDimension parseTextureViewDimension(const std::string& s) {
  if (s == "1d") return WGPUTextureViewDimension_1D;
  if (s == "2d") return WGPUTextureViewDimension_2D;
  if (s == "2d-array") return WGPUTextureViewDimension_2DArray;
  if (s == "cube") return WGPUTextureViewDimension_Cube;
  if (s == "cube-array") return WGPUTextureViewDimension_CubeArray;
  if (s == "3d") return WGPUTextureViewDimension_3D;
  return WGPUTextureViewDimension_Undefined;
}

inline WGPUTextureAspect parseTextureAspect(const std::string& s) {
  if (s == "stencil-only") return WGPUTextureAspect_StencilOnly;
  if (s == "depth-only") return WGPUTextureAspect_DepthOnly;
  return WGPUTextureAspect_All;
}

inline WGPUAddressMode parseAddressMode(const std::string& s) {
  if (s == "repeat") return WGPUAddressMode_Repeat;
  if (s == "mirror-repeat") return WGPUAddressMode_MirrorRepeat;
  return WGPUAddressMode_ClampToEdge;
}

inline WGPUFilterMode parseFilterMode(const std::string& s) {
  if (s == "linear") return WGPUFilterMode_Linear;
  return WGPUFilterMode_Nearest;
}

inline WGPUMipmapFilterMode parseMipmapFilterMode(const std::string& s) {
  if (s == "linear") return WGPUMipmapFilterMode_Linear;
  return WGPUMipmapFilterMode_Nearest;
}

inline WGPUCompareFunction parseCompareFunction(const std::string& s) {
  if (s == "never") return WGPUCompareFunction_Never;
  if (s == "less") return WGPUCompareFunction_Less;
  if (s == "equal") return WGPUCompareFunction_Equal;
  if (s == "less-equal") return WGPUCompareFunction_LessEqual;
  if (s == "greater") return WGPUCompareFunction_Greater;
  if (s == "not-equal") return WGPUCompareFunction_NotEqual;
  if (s == "greater-equal") return WGPUCompareFunction_GreaterEqual;
  if (s == "always") return WGPUCompareFunction_Always;
  return WGPUCompareFunction_Undefined;
}

inline WGPUBufferBindingType parseBufferBindingType(const std::string& s) {
  if (s == "storage") return WGPUBufferBindingType_Storage;
  if (s == "read-only-storage") return WGPUBufferBindingType_ReadOnlyStorage;
  return WGPUBufferBindingType_Uniform;
}

inline WGPUSamplerBindingType parseSamplerBindingType(const std::string& s) {
  if (s == "non-filtering") return WGPUSamplerBindingType_NonFiltering;
  if (s == "comparison") return WGPUSamplerBindingType_Comparison;
  return WGPUSamplerBindingType_Filtering;
}

inline WGPUTextureSampleType parseTextureSampleType(const std::string& s) {
  if (s == "unfilterable-float") return WGPUTextureSampleType_UnfilterableFloat;
  if (s == "depth") return WGPUTextureSampleType_Depth;
  if (s == "sint") return WGPUTextureSampleType_Sint;
  if (s == "uint") return WGPUTextureSampleType_Uint;
  return WGPUTextureSampleType_Float;
}

inline WGPUStorageTextureAccess parseStorageTextureAccess(const std::string& s) {
  if (s == "read-only") return WGPUStorageTextureAccess_ReadOnly;
  if (s == "read-write") return WGPUStorageTextureAccess_ReadWrite;
  return WGPUStorageTextureAccess_WriteOnly;
}

inline WGPUVertexFormat parseVertexFormat(const std::string& s) {
  if (s == "uint8") return WGPUVertexFormat_Uint8;
  if (s == "uint8x2") return WGPUVertexFormat_Uint8x2;
  if (s == "uint8x4") return WGPUVertexFormat_Uint8x4;
  if (s == "sint8") return WGPUVertexFormat_Sint8;
  if (s == "sint8x2") return WGPUVertexFormat_Sint8x2;
  if (s == "sint8x4") return WGPUVertexFormat_Sint8x4;
  if (s == "unorm8") return WGPUVertexFormat_Unorm8;
  if (s == "unorm8x2") return WGPUVertexFormat_Unorm8x2;
  if (s == "unorm8x4") return WGPUVertexFormat_Unorm8x4;
  if (s == "snorm8") return WGPUVertexFormat_Snorm8;
  if (s == "snorm8x2") return WGPUVertexFormat_Snorm8x2;
  if (s == "snorm8x4") return WGPUVertexFormat_Snorm8x4;
  if (s == "uint16") return WGPUVertexFormat_Uint16;
  if (s == "uint16x2") return WGPUVertexFormat_Uint16x2;
  if (s == "uint16x4") return WGPUVertexFormat_Uint16x4;
  if (s == "sint16") return WGPUVertexFormat_Sint16;
  if (s == "sint16x2") return WGPUVertexFormat_Sint16x2;
  if (s == "sint16x4") return WGPUVertexFormat_Sint16x4;
  if (s == "unorm16") return WGPUVertexFormat_Unorm16;
  if (s == "unorm16x2") return WGPUVertexFormat_Unorm16x2;
  if (s == "unorm16x4") return WGPUVertexFormat_Unorm16x4;
  if (s == "snorm16") return WGPUVertexFormat_Snorm16;
  if (s == "snorm16x2") return WGPUVertexFormat_Snorm16x2;
  if (s == "snorm16x4") return WGPUVertexFormat_Snorm16x4;
  if (s == "float16") return WGPUVertexFormat_Float16;
  if (s == "float16x2") return WGPUVertexFormat_Float16x2;
  if (s == "float16x4") return WGPUVertexFormat_Float16x4;
  if (s == "float32") return WGPUVertexFormat_Float32;
  if (s == "float32x2") return WGPUVertexFormat_Float32x2;
  if (s == "float32x3") return WGPUVertexFormat_Float32x3;
  if (s == "float32x4") return WGPUVertexFormat_Float32x4;
  if (s == "uint32") return WGPUVertexFormat_Uint32;
  if (s == "uint32x2") return WGPUVertexFormat_Uint32x2;
  if (s == "uint32x3") return WGPUVertexFormat_Uint32x3;
  if (s == "uint32x4") return WGPUVertexFormat_Uint32x4;
  if (s == "sint32") return WGPUVertexFormat_Sint32;
  if (s == "sint32x2") return WGPUVertexFormat_Sint32x2;
  if (s == "sint32x3") return WGPUVertexFormat_Sint32x3;
  if (s == "sint32x4") return WGPUVertexFormat_Sint32x4;
  if (s == "unorm10-10-10-2") return WGPUVertexFormat_Unorm10_10_10_2;
  if (s == "unorm8x4-bgra") return WGPUVertexFormat_Unorm8x4BGRA;
  return WGPUVertexFormat_Float32;
}

inline WGPUVertexStepMode parseVertexStepMode(const std::string& s) {
  if (s == "instance") return WGPUVertexStepMode_Instance;
  return WGPUVertexStepMode_Vertex;
}

inline WGPUPrimitiveTopology parsePrimitiveTopology(const std::string& s) {
  if (s == "point-list") return WGPUPrimitiveTopology_PointList;
  if (s == "line-list") return WGPUPrimitiveTopology_LineList;
  if (s == "line-strip") return WGPUPrimitiveTopology_LineStrip;
  if (s == "triangle-strip") return WGPUPrimitiveTopology_TriangleStrip;
  return WGPUPrimitiveTopology_TriangleList;
}

inline WGPUIndexFormat parseIndexFormat(const std::string& s) {
  if (s == "uint16") return WGPUIndexFormat_Uint16;
  if (s == "uint32") return WGPUIndexFormat_Uint32;
  return WGPUIndexFormat_Undefined;
}

inline WGPUFrontFace parseFrontFace(const std::string& s) {
  if (s == "cw") return WGPUFrontFace_CW;
  return WGPUFrontFace_CCW;
}

inline WGPUCullMode parseCullMode(const std::string& s) {
  if (s == "front") return WGPUCullMode_Front;
  if (s == "back") return WGPUCullMode_Back;
  return WGPUCullMode_None;
}

inline WGPUStencilOperation parseStencilOp(const std::string& s) {
  if (s == "zero") return WGPUStencilOperation_Zero;
  if (s == "replace") return WGPUStencilOperation_Replace;
  if (s == "invert") return WGPUStencilOperation_Invert;
  if (s == "increment-clamp") return WGPUStencilOperation_IncrementClamp;
  if (s == "decrement-clamp") return WGPUStencilOperation_DecrementClamp;
  if (s == "increment-wrap") return WGPUStencilOperation_IncrementWrap;
  if (s == "decrement-wrap") return WGPUStencilOperation_DecrementWrap;
  return WGPUStencilOperation_Keep;
}

inline WGPUBlendFactor parseBlendFactor(const std::string& s) {
  if (s == "zero") return WGPUBlendFactor_Zero;
  if (s == "one") return WGPUBlendFactor_One;
  if (s == "src") return WGPUBlendFactor_Src;
  if (s == "one-minus-src") return WGPUBlendFactor_OneMinusSrc;
  if (s == "src-alpha") return WGPUBlendFactor_SrcAlpha;
  if (s == "one-minus-src-alpha") return WGPUBlendFactor_OneMinusSrcAlpha;
  if (s == "dst") return WGPUBlendFactor_Dst;
  if (s == "one-minus-dst") return WGPUBlendFactor_OneMinusDst;
  if (s == "dst-alpha") return WGPUBlendFactor_DstAlpha;
  if (s == "one-minus-dst-alpha") return WGPUBlendFactor_OneMinusDstAlpha;
  if (s == "src-alpha-saturated") return WGPUBlendFactor_SrcAlphaSaturated;
  if (s == "constant") return WGPUBlendFactor_Constant;
  if (s == "one-minus-constant") return WGPUBlendFactor_OneMinusConstant;
  if (s == "src1") return WGPUBlendFactor_Src1;
  if (s == "one-minus-src1") return WGPUBlendFactor_OneMinusSrc1;
  if (s == "src1-alpha") return WGPUBlendFactor_Src1Alpha;
  if (s == "one-minus-src1-alpha") return WGPUBlendFactor_OneMinusSrc1Alpha;
  return WGPUBlendFactor_One;
}

inline WGPUBlendOperation parseBlendOp(const std::string& s) {
  if (s == "subtract") return WGPUBlendOperation_Subtract;
  if (s == "reverse-subtract") return WGPUBlendOperation_ReverseSubtract;
  if (s == "min") return WGPUBlendOperation_Min;
  if (s == "max") return WGPUBlendOperation_Max;
  return WGPUBlendOperation_Add;
}

inline WGPULoadOp parseLoadOp(const std::string& s) {
  if (s == "load") return WGPULoadOp_Load;
  if (s == "clear") return WGPULoadOp_Clear;
  return WGPULoadOp_Undefined;
}

inline WGPUStoreOp parseStoreOp(const std::string& s) {
  if (s == "store") return WGPUStoreOp_Store;
  if (s == "discard") return WGPUStoreOp_Discard;
  return WGPUStoreOp_Undefined;
}

inline WGPUQueryType parseQueryType(const std::string& s) {
  if (s == "timestamp") return WGPUQueryType_Timestamp;
  return WGPUQueryType_Occlusion;
}

inline WGPUErrorFilter parseErrorFilter(const std::string& s) {
  if (s == "out-of-memory") return WGPUErrorFilter_OutOfMemory;
  if (s == "internal") return WGPUErrorFilter_Internal;
  return WGPUErrorFilter_Validation;
}

inline WGPUPresentMode parsePresentMode(const std::string& s) {
  if (s == "fifo-relaxed") return WGPUPresentMode_FifoRelaxed;
  if (s == "immediate") return WGPUPresentMode_Immediate;
  if (s == "mailbox") return WGPUPresentMode_Mailbox;
  return WGPUPresentMode_Fifo;
}

inline uint32_t parseFeatureName(const std::string& s) {
  if (s == "core-features-and-limits") return WGPUFeatureName_CoreFeaturesAndLimits;
  if (s == "depth-clip-control") return WGPUFeatureName_DepthClipControl;
  if (s == "depth32float-stencil8") return WGPUFeatureName_Depth32FloatStencil8;
  if (s == "texture-compression-bc") return WGPUFeatureName_TextureCompressionBC;
  if (s == "texture-compression-bc-sliced-3d") return WGPUFeatureName_TextureCompressionBCSliced3D;
  if (s == "texture-compression-etc2") return WGPUFeatureName_TextureCompressionETC2;
  if (s == "texture-compression-astc") return WGPUFeatureName_TextureCompressionASTC;
  if (s == "texture-compression-astc-sliced-3d") return WGPUFeatureName_TextureCompressionASTCSliced3D;
  if (s == "timestamp-query") return WGPUFeatureName_TimestampQuery;
  if (s == "indirect-first-instance") return WGPUFeatureName_IndirectFirstInstance;
  if (s == "shader-f16") return WGPUFeatureName_ShaderF16;
  if (s == "rg11b10ufloat-renderable") return WGPUFeatureName_RG11B10UfloatRenderable;
  if (s == "bgra8unorm-storage") return WGPUFeatureName_BGRA8UnormStorage;
  if (s == "float32-filterable") return WGPUFeatureName_Float32Filterable;
  if (s == "float32-blendable") return WGPUFeatureName_Float32Blendable;
  if (s == "clip-distances") return WGPUFeatureName_ClipDistances;
  if (s == "dual-source-blending") return WGPUFeatureName_DualSourceBlending;
  if (s == "subgroups") return WGPUFeatureName_Subgroups;
  if (s == "texture-formats-tier1") return WGPUFeatureName_TextureFormatsTier1;
  if (s == "texture-formats-tier2") return WGPUFeatureName_TextureFormatsTier2;
  if (s == "primitive-index") return WGPUFeatureName_PrimitiveIndex;
  if (s == "texture-component-swizzle") return WGPUFeatureName_TextureComponentSwizzle;
  if (s == "multi-draw-indirect") return WGPUNativeFeature_MultiDrawIndirectCount;
  return 0;
}

inline const char* featureNameToStr(uint32_t f) {
  switch (f) {
    case WGPUFeatureName_CoreFeaturesAndLimits: return "core-features-and-limits";
    case WGPUFeatureName_DepthClipControl: return "depth-clip-control";
    case WGPUFeatureName_Depth32FloatStencil8: return "depth32float-stencil8";
    case WGPUFeatureName_TextureCompressionBC: return "texture-compression-bc";
    case WGPUFeatureName_TextureCompressionBCSliced3D: return "texture-compression-bc-sliced-3d";
    case WGPUFeatureName_TextureCompressionETC2: return "texture-compression-etc2";
    case WGPUFeatureName_TextureCompressionASTC: return "texture-compression-astc";
    case WGPUFeatureName_TextureCompressionASTCSliced3D: return "texture-compression-astc-sliced-3d";
    case WGPUFeatureName_TimestampQuery: return "timestamp-query";
    case WGPUFeatureName_IndirectFirstInstance: return "indirect-first-instance";
    case WGPUFeatureName_ShaderF16: return "shader-f16";
    case WGPUFeatureName_RG11B10UfloatRenderable: return "rg11b10ufloat-renderable";
    case WGPUFeatureName_BGRA8UnormStorage: return "bgra8unorm-storage";
    case WGPUFeatureName_Float32Filterable: return "float32-filterable";
    case WGPUFeatureName_Float32Blendable: return "float32-blendable";
    case WGPUFeatureName_ClipDistances: return "clip-distances";
    case WGPUFeatureName_DualSourceBlending: return "dual-source-blending";
    case WGPUFeatureName_Subgroups: return "subgroups";
    case WGPUFeatureName_TextureFormatsTier1: return "texture-formats-tier1";
    case WGPUFeatureName_TextureFormatsTier2: return "texture-formats-tier2";
    case WGPUFeatureName_PrimitiveIndex: return "primitive-index";
    case WGPUFeatureName_TextureComponentSwizzle: return "texture-component-swizzle";
    case WGPUNativeFeature_MultiDrawIndirectCount: return "multi-draw-indirect";
    default: return nullptr;
  }
}

}  // namespace icicle::wgpu_ffi
