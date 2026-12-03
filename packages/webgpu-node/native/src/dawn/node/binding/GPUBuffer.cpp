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

#include "src/dawn/node/binding/GPUBuffer.h"

#include <cassert>
#include <memory>
#include <utility>

#include "src/dawn/node/binding/Converter.h"
#include "src/dawn/node/binding/Errors.h"
#include "src/utils/numeric.h"

namespace wgpu::binding {

////////////////////////////////////////////////////////////////////////////////
// wgpu::bindings::GPUBuffer
////////////////////////////////////////////////////////////////////////////////
GPUBuffer::GPUBuffer(wgpu::Buffer buffer,
                     wgpu::BufferDescriptor desc,
                     wgpu::Device device,
                     std::shared_ptr<AsyncRunner> async,
                     std::shared_ptr<DeviceBufferState> device_state)
    : buffer_(std::move(buffer)),
      desc_(desc),
      device_(std::move(device)),
      async_(std::move(async)),
      device_state_(std::move(device_state)),
      mapped_(desc.mappedAtCreation),
      label_(CopyLabel(desc.label)) {
    if (device_state_ && !device_state_->destroyed) {
        device_state_->buffers.insert(this);
    }
}

GPUBuffer::~GPUBuffer() {
    *alive_ = false;
    if (device_state_) {
        device_state_->buffers.erase(this);
    }
    if (pending_map_) {
        pending_map_->Discard();
        pending_map_.reset();
    }
    AsyncRunner::ScopedFinalizer guard(*async_);
    buffer_ = nullptr;
}

void GPUBuffer::OnDeviceLost(Napi::Env env) {
    DetachMappings(env);
}

interop::Promise<void> GPUBuffer::mapAsync(Napi::Env env,
                                           interop::GPUMapModeFlags modeIn,
                                           interop::GPUSize64 offset,
                                           std::optional<interop::GPUSize64> size) {
    // Convert the mapMode and reject with the TypeError if it happens.
    Converter conv(env, device_);
    wgpu::MapMode mode;
    if (!conv(mode, modeIn)) {
        return {env, interop::kUnusedPromise};
    }

    if (mode != wgpu::MapMode::Read && mode != wgpu::MapMode::Write) {
        auto promise = interop::Promise<void>(env, PROMISE_INFO);
        promise.Reject(Errors::OperationError(env, "Invalid map mode."));
        return promise;
    }

    // Early rejection when there is already a mapping pending.
    if (pending_map_) {
        auto promise = interop::Promise<void>(env, PROMISE_INFO);
        promise.Reject(Errors::OperationError(env));
        return promise;
    }

    if (device_state_ && device_state_->destroyed) {
        auto promise = interop::Promise<void>(env, PROMISE_INFO);
        promise.Reject(Errors::AbortError(env));
        return promise;
    }

    uint64_t off = offset;
    uint64_t rangeSize = size.has_value() ? size.value().value
                                          : (off <= desc_.size ? desc_.size - off : 0);

    auto ctx = std::make_unique<AsyncContext<void>>(env, PROMISE_INFO, async_);
    pending_map_.emplace(ctx->promise);
    // wgpu-native calls back before MapAsync returns when the mapping fails at once.
    auto promise = ctx->promise;

    auto alive = alive_;
    auto async = async_;
    auto device_state = device_state_;
    // Hold the AsyncContext in a movable slot so it is destroyed (calling AsyncRunner::End) as
    // soon as settle runs, rather than waiting for V8 to GC a deferred setImmediate closure.
    auto ctx_slot = std::make_shared<std::unique_ptr<AsyncContext<void>>>(std::move(ctx));
    auto settle = [ctx_slot, alive, async, device_state, this, offset = off,
                   rangeSize](wgpu::MapAsyncStatus status) {
        auto local_ctx = std::move(*ctx_slot);
        if (!local_ctx) {
            return;
        }
        if (!async->CanCallJS()) {
            local_ctx->promise.Discard();
            return;
        }
        Napi::HandleScope scope(local_ctx->env);
        // The promise may already have been rejected with an AbortError if there was an early
        // destroy() or early unmap().
        if (local_ctx->promise.GetState() != interop::PromiseState::Pending) {
            return;
        }
        if (!*alive || (device_state && device_state->destroyed)) {
            local_ctx->promise.Reject(Errors::AbortError(local_ctx->env));
            if (*alive && pending_map_ && *pending_map_ == local_ctx->promise) {
                pending_map_.reset();
            }
            return;
        }

        switch (status) {
            case wgpu::MapAsyncStatus::Success:
                // wgpu-native completes a mapping the device was destroyed under; WebGPU aborts it.
                if (!buffer_.GetConstMappedRange(offset, rangeSize)) {
                    async_->Reject(local_ctx->env, local_ctx->promise,
                                   Errors::AbortError(local_ctx->env));
                    break;
                }
                local_ctx->promise.Resolve();
                mapped_ = true;
                break;
            case wgpu::MapAsyncStatus::CallbackCancelled:
            case wgpu::MapAsyncStatus::Aborted:
                async_->Reject(local_ctx->env, local_ctx->promise,
                               Errors::AbortError(local_ctx->env));
                break;
            case wgpu::MapAsyncStatus::Error:
                async_->Reject(local_ctx->env, local_ctx->promise,
                               Errors::OperationError(local_ctx->env));
                break;
        }

        // This captured promise is the currently pending mapping, reset it so we can start new
        // mappings.
        if (pending_map_ && *pending_map_ == local_ctx->promise) {
            pending_map_.reset();
        }
    };

    buffer_.MapAsync(
        mode, dawn::checked_cast<size_t>(off), dawn::checked_cast<size_t>(rangeSize),
        wgpu::CallbackMode::AllowProcessEvents,
        [settle = std::move(settle), ctx_slot, async, env](wgpu::MapAsyncStatus status,
                                                           wgpu::StringView) {
            if (!async->CanCallJS()) {
                if (*ctx_slot) {
                    (*ctx_slot)->promise.Discard();
                    ctx_slot->reset();
                }
                return;
            }
            if (!*ctx_slot || (*ctx_slot)->promise.GetState() != interop::PromiseState::Pending) {
                ctx_slot->reset();
                return;
            }
            if (!async->InProcessEvents()) {
                // Defer callbacks fired synchronously inside MapAsync or QueueSubmit so same-turn
                // destroy/unmap aborts the pending map and earlier pending operations resolve first.
                async->Defer(env, [settle, status]() { settle(status); });
                return;
            }
            settle(status);
        });

    return promise;
}

interop::ArrayBuffer GPUBuffer::getMappedRange(Napi::Env env,
                                               interop::GPUSize64 offset,
                                               std::optional<interop::GPUSize64> size) {
    uint64_t s = size.has_value() ? size.value().value : (offset <= desc_.size ? desc_.size - offset : 0);

    uint64_t start = offset;
    uint64_t end = offset + s;
    for (auto& mapping : mappings_) {
        if (mapping.Intersects(start, end)) {
            Errors::OperationError(env).ThrowAsJavaScriptException();
            return {};
        }
    }

    if (!mapped_ || (device_state_ && device_state_->destroyed)) {
        Errors::OperationError(env).ThrowAsJavaScriptException();
        return {};
    }

    auto* ptr =
        (desc_.usage & wgpu::BufferUsage::MapWrite)
            ? buffer_.GetMappedRange(dawn::checked_cast<size_t>(uint64_t{offset}),
                                     dawn::checked_cast<size_t>(s))
            : const_cast<void*>(buffer_.GetConstMappedRange(
                  dawn::checked_cast<size_t>(uint64_t{offset}), dawn::checked_cast<size_t>(s)));
    if (!ptr) {
        Errors::OperationError(env).ThrowAsJavaScriptException();
        return {};
    }
    auto array_buffer = Napi::ArrayBuffer::New(env, ptr, dawn::checked_cast<size_t>(s));
    // TODO(crbug.com/dawn/1135): Ownership here is the wrong way around.
    mappings_.emplace_back(Mapping{start, end, Napi::Persistent(array_buffer)});
    return array_buffer;
}

void GPUBuffer::unmap(Napi::Env env) {
    DetachMappings(env);
    buffer_.Unmap();
}

void GPUBuffer::destroy(Napi::Env env) {
    DetachMappings(env);
    buffer_.Destroy();
}

interop::GPUSize64Out GPUBuffer::getSize(Napi::Env) {
    return buffer_.GetSize();
}

interop::GPUBufferMapState GPUBuffer::getMapState(Napi::Env env) {
    if (mapped_) {
        return interop::GPUBufferMapState::kMapped;
    }

    if (pending_map_) {
        assert(pending_map_->GetState() == interop::PromiseState::Pending);
        return interop::GPUBufferMapState::kPending;
    }

    return interop::GPUBufferMapState::kUnmapped;
}

interop::GPUFlagsConstant GPUBuffer::getUsage(Napi::Env env) {
    interop::GPUBufferUsageFlags result;

    Converter conv(env);
    if (!conv(result, buffer_.GetUsage())) {
        Napi::Error::New(env, "Couldn't convert usage to a JavaScript value.")
            .ThrowAsJavaScriptException();
        return 0u;  // Doesn't get used.
    }

    return result;
}

void GPUBuffer::DetachMappings(Napi::Env env) {
    mapped_ = false;

    if (pending_map_) {
        pending_map_->Reject(Errors::AbortError(env));
        pending_map_.reset();
    }

    for (auto& mapping : mappings_) {
        mapping.buffer.Value().Detach();
    }
    mappings_.clear();
}

std::string GPUBuffer::getLabel(Napi::Env) {
    return label_;
}

void GPUBuffer::setLabel(Napi::Env, std::string value) {
    buffer_.SetLabel(std::string_view(value));
    label_ = value;
}

}  // namespace wgpu::binding
