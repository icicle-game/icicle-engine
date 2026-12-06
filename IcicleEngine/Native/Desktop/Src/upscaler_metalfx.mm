#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#import <MetalFX/MetalFX.h>

#include "upscaler_common.h"

namespace icicle::desktop {
namespace {

// No Metal work is encoded yet, so the backend never reports Ready.
constexpr const char* kMetalFxDispatchMissing = "MetalFX dispatch is not implemented";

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
        e.available = false;
        e.temporal = temporal ? true : false;
        e.reason = e.hardwareMatch ? std::string(kMetalFxDispatchMissing)
                                   : std::string("Metal device does not support MetalFX");
      } else {
        e.available = false;
        e.hardwareMatch = false;
        e.reason = "MetalFX requires macOS 13.0 or newer";
      }
    }
    return e;
  }

  std::unique_ptr<INativeUpscalerContext> createContext(
      const UpscalerCreateParams& /*params*/, std::string& errorOut) const override {
    errorOut = kMetalFxDispatchMissing;
    return nullptr;
  }
};

}  // namespace

std::unique_ptr<INativeUpscalerBackend> createMetalFxBackend() {
  return std::make_unique<MetalFxBackend>();
}

}  // namespace icicle::desktop
