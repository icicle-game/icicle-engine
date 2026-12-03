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

#include "src/dawn/node/binding/AsyncRunner.h"

#include <cassert>
#include <limits>

namespace wgpu::binding {

// static
std::shared_ptr<AsyncRunner> AsyncRunner::Create(Napi::Env env, wgpu::Instance instance) {
    auto runner = std::make_shared<AsyncRunner>(std::move(instance));
    runner->weak_this_ = runner;
    auto* weak_holder = new std::weak_ptr<AsyncRunner>(runner);
    if (napi_add_env_cleanup_hook(
            env,
            [](void* arg) {
                auto* holder = static_cast<std::weak_ptr<AsyncRunner>*>(arg);
                if (auto self = holder->lock()) {
                    self->OnEnvCleanup();
                }
                delete holder;
            },
            weak_holder) != napi_ok) {
        delete weak_holder;
    }
    return runner;
}

AsyncRunner::AsyncRunner(wgpu::Instance instance) : instance_(std::move(instance)) {}

void AsyncRunner::OnEnvCleanup() {
    tearing_down_ = true;
    deferred_.clear();
}

void AsyncRunner::Begin(Napi::Env env) {
    assert(tasks_waiting_ != std::numeric_limits<decltype(tasks_waiting_)>::max());
    tasks_waiting_++;
    last_change_ = std::chrono::steady_clock::now();
    ScheduleProcessEvents(env);
}

void AsyncRunner::End() {
    assert(tasks_waiting_ > 0);
    tasks_waiting_--;
    last_change_ = std::chrono::steady_clock::now();
}

void AsyncRunner::Drain(Napi::Env env) {
    if (!CanCallJS()) {
        return;
    }
    // Synchronous completions fired inside earlier submits finished before anything still
    // waiting in wgpuInstanceProcessEvents, so drain them first to preserve submission order.
    while (!deferred_.empty() && CanCallJS()) {
        auto batch = std::move(deferred_);
        deferred_.clear();
        for (auto& fn : batch) {
            if (!CanCallJS()) {
                return;
            }
            fn();
        }
    }

    if (!CanCallJS()) {
        return;
    }
    in_process_events_ = true;
    wgpuInstanceProcessEvents(instance_.Get());
    in_process_events_ = false;
}

void AsyncRunner::Defer(Napi::Env env, std::function<void()> fn) {
    if (!CanCallJS()) {
        return;
    }
    deferred_.push_back(std::move(fn));
    last_change_ = std::chrono::steady_clock::now();
    if (immediate_queued_ || env.IsExceptionPending()) {
        return;
    }
    Napi::HandleScope scope(env);
    auto weak_self = weak_this_;
    auto run = Napi::Function::New(env, [weak_self, env](const Napi::CallbackInfo&) {
        auto self = weak_self.lock();
        if (self == nullptr) {
            return;
        }
        self->immediate_queued_ = false;
        self->Drain(env);
        self->ScheduleProcessEvents(env);
    });
    auto res = env.Global().Get("setImmediate").As<Napi::Function>().Call({run});
    if (!env.IsExceptionPending() && !res.IsEmpty()) {
        immediate_queued_ = true;
    }
}

void AsyncRunner::ScheduleProcessEvents(Napi::Env env) {
    if (!CanCallJS() || process_events_queued_ || immediate_queued_ ||
        (tasks_waiting_ == 0 && deferred_.empty()) || env.IsExceptionPending()) {
        return;
    }

    Napi::HandleScope scope(env);
    auto weak_self = weak_this_;
    auto poll = Napi::Function::New(env, [weak_self, env](const Napi::CallbackInfo&) {
        auto self = weak_self.lock();
        if (self == nullptr) {
            return;
        }
        self->process_events_queued_ = false;
        self->Drain(env);
        self->ScheduleProcessEvents(env);
    });
    Napi::Value res;
    if (std::chrono::steady_clock::now() - last_change_ < std::chrono::milliseconds(1)) {
        res = env.Global().Get("setImmediate").As<Napi::Function>().Call({poll});
    } else {
        res = env.Global().Get("setTimeout").As<Napi::Function>().Call(
            {poll, Napi::Number::New(env, 1)});
    }
    if (!env.IsExceptionPending() && !res.IsEmpty()) {
        process_events_queued_ = true;
    }
}

void AsyncRunner::Reject(Napi::Env env, interop::Promise<void> promise, Napi::Error error) {
    if (!CanCallJS() || env.IsExceptionPending()) {
        promise.Discard();
        return;
    }
    Napi::HandleScope scope(env);
    auto weak_self = weak_this_;
    env.Global()
        .Get("setImmediate")
        .As<Napi::Function>()
        .Call({Napi::Function::New(env, [weak_self, promise, error](const Napi::CallbackInfo&) {
            auto self = weak_self.lock();
            if (self == nullptr || !self->CanCallJS()) {
                return;
            }
            promise.Reject(error);
        })});
}

}  // namespace wgpu::binding
