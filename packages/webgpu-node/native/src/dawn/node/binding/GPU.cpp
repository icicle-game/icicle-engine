// Copyright 2021 The Dawn & Tint Authors
//
// Redistribution and use in source and binary forms, with or without
// modification, are permitted provided that the following conditions are met:
//
// 1. Redistributions of source code must retain the above copyright notice, this
//    list of conditions and the following disclaimer.
//
// 2. Redistributions in binary form must reproduce the above copyright notice,
//    this list of conditions and the following disclaimer in the documentation
//    and/or other materials provided with the distribution.
//
// 3. Neither the name of the copyright holder nor the names of its
//    contributors may be used to endorse or promote products derived from
//    this software without specific prior written permission.
//
// THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
// AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
// IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
// DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
// FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
// DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
// SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
// CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
// OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
// OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

#include "src/dawn/node/binding/GPU.h"

#include <algorithm>
#include <cstdlib>
#include <span>
#include <string>
#include <unordered_set>
#include <utility>
#include <vector>

#include "webgpu/webgpu_cpp_print.h"
#include "src/dawn/node/binding/Converter.h"
#include "src/dawn/node/binding/GPUAdapter.h"
#include "src/dawn/node/binding/IteratorHelper.h"
#include "src/dawn/node/binding/GPUCanvasContext.h"
#include <webgpu/wgpu.h>
#include "src/utils/compiler.h"


namespace wgpu::binding {

////////////////////////////////////////////////////////////////////////////////
// wgpu::bindings::GPU
////////////////////////////////////////////////////////////////////////////////
GPU::GPU(Napi::Env env, Flags flags) : flags_(std::move(flags)) {
    // Vulkan only: the GL backend lacks binding arrays and subgroups, and DX12 under Wine fails
    // to compile wgpu's own shaders.
    WGPUInstanceExtras extras = {};
    extras.chain.sType = static_cast<WGPUSType>(WGPUSType_InstanceExtras);
    extras.backends = WGPUInstanceBackend_Vulkan;
    extras.flags = WGPUInstanceFlag_ValidationIndirectCall;
    if (auto validate = flags_.Get("validate"); validate == "1" || validate == "true") {
        extras.flags |= WGPUInstanceFlag_Validation | WGPUInstanceFlag_Debug;
    } else {
        extras.flags |= WGPUInstanceFlag_DiscardHalLabels;
    }
    WGPUInstanceDescriptor desc = {};
    desc.nextInChain = &extras.chain;
    instance_ = wgpu::Instance::Acquire(wgpuCreateInstance(&desc));
    async_ = AsyncRunner::Create(env, instance_);
}

interop::Promise<std::optional<interop::Interface<interop::GPUAdapter>>> GPU::requestAdapter(
    Napi::Env env,
    interop::GPURequestAdapterOptions options) {
    auto promise =
        interop::Promise<std::optional<interop::Interface<interop::GPUAdapter>>>(env, PROMISE_INFO);

    RequestAdapterOptions nativeOptions;
    nativeOptions.forceFallbackAdapter = options.forceFallbackAdapter;

    // Convert the feature level.
    nativeOptions.featureLevel = FeatureLevel::Undefined;
    if (options.featureLevel == "compatibility") {
        nativeOptions.featureLevel = FeatureLevel::Compatibility;
    } else if (options.featureLevel == "core") {
        nativeOptions.featureLevel = FeatureLevel::Core;
    } else {
        promise.Resolve({});
        return promise;
    }

    // Convert the power preference.
    nativeOptions.powerPreference = PowerPreference::Undefined;
    if (options.powerPreference.has_value()) {
        switch (options.powerPreference.value()) {
            case interop::GPUPowerPreference::kLowPower:
                nativeOptions.powerPreference = PowerPreference::LowPower;
                break;
            case interop::GPUPowerPreference::kHighPerformance:
                nativeOptions.powerPreference = PowerPreference::HighPerformance;
                break;
        }
    }

    // Vulkan only, on every platform; "fallback" picks the CPU adapter (lavapipe), as
    // forceFallbackAdapter does.
    bool fallback = nativeOptions.forceFallbackAdapter || flags_.Get("fallback") == "1";
    std::vector<wgpu::Adapter> adapters;
    size_t vulkanAdapters = 0;
    {
        WGPUInstanceEnumerateAdapterOptions enumOptions = {};
        enumOptions.backends = WGPUInstanceBackend_Vulkan;
        size_t count = wgpuInstanceEnumerateAdapters(instance_.Get(), &enumOptions, nullptr);
        std::vector<WGPUAdapter> raw(count);
        wgpuInstanceEnumerateAdapters(instance_.Get(), &enumOptions, raw.data());
        vulkanAdapters = count;
        for (WGPUAdapter a : raw) {
            wgpu::Adapter adapter = wgpu::Adapter::Acquire(a);
            wgpu::AdapterInfo info;
            adapter.GetInfo(&info);
            // CPU adapters go last.
            bool isCpu = info.adapterType == wgpu::AdapterType::CPU;
            if (fallback && !isCpu) {
                continue;
            }
            if (isCpu) {
                adapters.push_back(adapter);
            } else {
                adapters.insert(adapters.begin(), adapter);
            }
        }
    }
    if (vulkanAdapters == 0) {
        promise.Reject(
            "no Vulkan adapter: install a Vulkan driver, such as Mesa's lavapipe "
            "(mesa-vulkan-drivers) for the software adapter");
        return promise;
    }
    if (adapters.empty()) {
        promise.Resolve({});
        return promise;
    }
    wgpu::Adapter* adapter = &adapters[0];
    wgpu::AdapterInfo adapterInfo;
    adapter->GetInfo(&adapterInfo);

    if (flags_.Get("verbose")) {
        std::cout << "using GPU adapter: " << adapterInfo.device << "\n";
    }

    auto gpuAdapter = GPUAdapter::Create<GPUAdapter>(env, *adapter, flags_, async_);
    promise.Resolve(std::optional<interop::Interface<interop::GPUAdapter>>(gpuAdapter));
    return promise;
}

interop::GPUTextureFormat GPU::getPreferredCanvasFormat(Napi::Env) {
#if defined(__ANDROID__)
    return interop::GPUTextureFormat::kRgba8Unorm;
#else
    return interop::GPUTextureFormat::kBgra8Unorm;
#endif  // defined(__ANDROID__)
}

interop::Interface<interop::WGSLLanguageFeatures> GPU::getWgslLanguageFeatures(Napi::Env env) {
    using InteropWGSLFeatureSet = std::unordered_set<interop::WGSLLanguageFeatureName>;

    struct Features : public interop::WGSLLanguageFeatures {
        explicit Features(InteropWGSLFeatureSet features) : features_(features) {}
        ~Features() override = default;

        bool has(Napi::Env env, std::string name) override {
            interop::WGSLLanguageFeatureName feature;
            if (!interop::Converter<interop::WGSLLanguageFeatureName>::FromString(name, feature)) {
                return false;
            }
            return features_.count(feature) != 0u;
        }
        std::vector<std::string> keys(Napi::Env env) override {
            std::vector<std::string> out;
            out.reserve(features_.size());
            for (auto feature : features_) {
                out.push_back(
                    interop::Converter<interop::WGSLLanguageFeatureName>::ToString(feature));
            }
            return out;
        }
        size_t getSize(Napi::Env env) override { return features_.size(); }
        Napi::Value iterator(const Napi::CallbackInfo& info) override {
            return CreateIterator<InteropWGSLFeatureSet>(info, this->features_);
        }

        InteropWGSLFeatureSet features_;
    };

    // wgpu-native does not implement GetWGSLLanguageFeatures; report none.
    InteropWGSLFeatureSet featureSet;

    return interop::WGSLLanguageFeatures::Create<Features>(env, std::move(featureSet));
}

interop::Interface<interop::GPUCanvasContext> GPU::createCanvasContext(
    Napi::Env env,
    interop::GPUNativeWindow window) {
    return GPUCanvasContext::FromNativeWindow(env, instance_, window);
}

}  // namespace wgpu::binding
