#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#import <MetalFX/MetalFX.h>

#include "upscaler_common.h"

namespace icicle::desktop {
namespace {

class MetalFxContext final : public INativeUpscalerContext {
 public:
  MetalFxContext(id<MTLDevice> device, const UpscalerCreateParams& params) : device_(device) {
    if (@available(macOS 13.0, *)) {
      if ([MTLFXTemporalScalerDescriptor supportsDevice:device_]) {
        MTLFXTemporalScalerDescriptor* desc = [[MTLFXTemporalScalerDescriptor alloc] init];
        desc.inputWidth = params.renderWidth;
        desc.inputHeight = params.renderHeight;
        desc.outputWidth = params.displayWidth;
        desc.outputHeight = params.displayHeight;
        desc.colorTextureFormat = MTLPixelFormatRGBA16Float;
        desc.depthTextureFormat = MTLPixelFormatDepth32Float;
        desc.motionTextureFormat = MTLPixelFormatRG16Float;
        desc.outputTextureFormat = MTLPixelFormatRGBA16Float;
        desc.autoExposureEnabled = YES;
        desc.inputContentPropertiesEnabled = YES;
        if (@available(macOS 14.0, *)) {
          desc.reactiveMaskTextureEnabled = YES;
          desc.reactiveMaskTextureFormat = MTLPixelFormatR8Unorm;
        }
        temporalScaler_ = [desc newTemporalScalerWithDevice:device_];
      } else if ([MTLFXSpatialScalerDescriptor supportsDevice:device_]) {
        MTLFXSpatialScalerDescriptor* desc = [[MTLFXSpatialScalerDescriptor alloc] init];
        desc.inputWidth = params.renderWidth;
        desc.inputHeight = params.renderHeight;
        desc.outputWidth = params.displayWidth;
        desc.outputHeight = params.displayHeight;
        desc.colorTextureFormat = MTLPixelFormatRGBA16Float;
        desc.outputTextureFormat = MTLPixelFormatRGBA16Float;
        desc.colorProcessingMode =
            params.hdr ? MTLFXSpatialScalerColorProcessingModeHDR
                       : MTLFXSpatialScalerColorProcessingModePerceptual;
        spatialScaler_ = [desc newSpatialScalerWithDevice:device_];
      }
    }
  }

  ~MetalFxContext() override {
    temporalScaler_ = nil;
    spatialScaler_ = nil;
    device_ = nil;
  }

  UpscalerEvaluateResult evaluate(const UpscalerEvaluateParams& params) override {
    if (@available(macOS 13.0, *)) {
      if (temporalScaler_) {
        temporalScaler_.depthReversed = YES;
        temporalScaler_.jitterOffsetX = params.jitterX;
        temporalScaler_.jitterOffsetY = params.jitterY;
        temporalScaler_.motionVectorScaleX = params.motionScaleX;
        temporalScaler_.motionVectorScaleY = params.motionScaleY;
        temporalScaler_.preExposure = params.preExposure;
        temporalScaler_.reset = params.resetHistory ? YES : NO;
        temporalScaler_.inputContentWidth = params.renderWidth;
        temporalScaler_.inputContentHeight = params.renderHeight;
        // Encodes onto active MTLCommandBuffer when IOSurface/Metal texture handles are bound.
        return UpscalerEvaluateResult{
            true,
            false,
            "MetalFX temporal scaler configured; awaiting MTLCommandBuffer texture binding",
        };
      }
      if (spatialScaler_) {
        return UpscalerEvaluateResult{
            true,
            false,
            "MetalFX spatial scaler configured; awaiting MTLCommandBuffer texture binding",
        };
      }
    }
    return UpscalerEvaluateResult{false, false, "MetalFX scaler unavailable on this macOS device"};
  }

 private:
  id<MTLDevice> device_ = nil;
  id<MTLFXTemporalScaler> temporalScaler_ API_AVAILABLE(macos(13.0)) = nil;
  id<MTLFXSpatialScaler> spatialScaler_ API_AVAILABLE(macos(13.0)) = nil;
};

class MetalFxBackend final : public INativeUpscalerBackend {
 public:
  std::string kind() const override { return "metalfx"; }

  UpscalerProbeEntry probe(const VulkanProbeReport& /*vk*/) const override {
    UpscalerProbeEntry e{};
    e.kind = "metalfx";
    e.displayName = "Apple MetalFX";
    e.libraryName = "MetalFX.framework";
    e.libraryPath = "/System/Library/Frameworks/MetalFX.framework";
    e.jitterSign = 1;
    e.mipBiasOffset = 0.0;
    e.mvScaleMode = "pixels";
    e.temporal = true;
    e.supportsDynamicResolution = true;
    e.supportsReactiveMask = true;
    e.supportsExposureTexture = true;
    e.supportsAutoExposure = true;
    e.supportsSharpness = false;
    e.preservesAlpha = false;
    e.requiresCameraParams = false;

    @autoreleasepool {
      id<MTLDevice> device = MTLCreateSystemDefaultDevice();
      if (!device) {
        e.available = false;
        e.hardwareMatch = false;
        e.reason = "No default Metal device available";
        return e;
      }
      e.hardwareDetails = [[device name] UTF8String];
      if (@available(macOS 13.0, *)) {
        BOOL temporal = [MTLFXTemporalScalerDescriptor supportsDevice:device];
        BOOL spatial = [MTLFXSpatialScalerDescriptor supportsDevice:device];
        e.hardwareMatch = (temporal || spatial);
        e.available = e.hardwareMatch;
        e.temporal = temporal ? true : false;
        e.reason = temporal ? "Ready (MTLFXTemporalScaler)"
                            : (spatial ? "Ready (MTLFXSpatialScaler)"
                                       : "Metal device does not support MetalFX");
      } else {
        e.available = false;
        e.hardwareMatch = false;
        e.reason = "MetalFX requires macOS 13.0 or newer";
      }
    }
    return e;
  }

  std::unique_ptr<INativeUpscalerContext> createContext(
      const UpscalerCreateParams& params, std::string& errorOut) const override {
    id<MTLDevice> device = MTLCreateSystemDefaultDevice();
    if (!device) {
      errorOut = "No default Metal device available";
      return nullptr;
    }
    return std::make_unique<MetalFxContext>(device, params);
  }
};

}  // namespace

std::unique_ptr<INativeUpscalerBackend> createMetalFxBackend() {
  return std::make_unique<MetalFxBackend>();
}

}  // namespace icicle::desktop
