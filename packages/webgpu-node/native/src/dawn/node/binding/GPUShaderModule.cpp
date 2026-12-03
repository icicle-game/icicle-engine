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

#include "src/dawn/node/binding/GPUShaderModule.h"

#include <cstdlib>
#include <memory>
#include <span>
#include <utility>
#include <vector>

#include "src/dawn/node/binding/Converter.h"
#include "src/utils/compiler.h"

#include <regex>

namespace wgpu::binding {

////////////////////////////////////////////////////////////////////////////////
// wgpu::bindings::GPUShaderModule
////////////////////////////////////////////////////////////////////////////////
GPUShaderModule::GPUShaderModule(const wgpu::ShaderModuleDescriptor& desc,
                                 wgpu::ShaderModule shader,
                                 std::shared_ptr<AsyncRunner> async,
                                 std::string error,
                                 std::string code)
    : shader_(std::move(shader)),
      async_(std::move(async)),
      label_(CopyLabel(desc.label)),
      error_(std::move(error)),
      code_(std::move(code)) {}

interop::Promise<interop::Interface<interop::GPUCompilationInfo>>
GPUShaderModule::getCompilationInfo(Napi::Env env) {
    struct GPUCompilationMessage : public interop::GPUCompilationMessage {
        interop::GPUCompilationMessageType type;
        uint64_t lineNum;
        uint64_t linePos;
        uint64_t offset;
        uint64_t length;
        std::string message;

        GPUCompilationMessage(std::string msg, const std::string& code)
            : type(interop::GPUCompilationMessageType::kError),
              lineNum(0),
              linePos(0),
              offset(0),
              length(0),
              message(std::move(msg)) {
            // naga reports the place as "┌─ wgsl:<line>:<column>" or "┌─ :<line>:<column>"
            // (1-based, columns in characters).
            static const std::regex kWhere("\xE2\x94\x8C\xE2\x94\x80 [^:\\s]*:(\\d+):(\\d+)");
            std::smatch m;
            if (!std::regex_search(message, m, kWhere)) {
                return;
            }
            lineNum = std::strtoull(m[1].str().c_str(), nullptr, 10);
            linePos = std::strtoull(m[2].str().c_str(), nullptr, 10);
            // Offsets and positions are in UTF-16 code units, as in the browser.
            uint64_t line = 1, col = 1, utf16 = 0;
            for (size_t i = 0; i < code.size(); i++) {
                unsigned char c = static_cast<unsigned char>(code[i]);
                if ((c & 0xC0) == 0x80) {
                    continue;
                }
                if (line == lineNum && col == linePos) {
                    break;
                }
                if (c == '\n') {
                    line++;
                    col = 1;
                } else {
                    col++;
                }
                utf16 += c >= 0xF0 ? 2 : 1;
            }
            offset = utf16;
        }

        std::string getMessage(Napi::Env) override { return message; }
        interop::GPUCompilationMessageType getType(Napi::Env) override { return type; }
        uint64_t getLineNum(Napi::Env) override { return lineNum; }
        uint64_t getLinePos(Napi::Env) override { return linePos; }
        uint64_t getOffset(Napi::Env) override { return offset; }
        uint64_t getLength(Napi::Env) override { return length; }
    };

    using Messages = std::vector<interop::Interface<interop::GPUCompilationMessage>>;

    struct GPUCompilationInfo : public interop::GPUCompilationInfo {
        std::vector<Napi::ObjectReference> messages;

        GPUCompilationInfo(Napi::Env env, Messages msgs) {
            messages.reserve(msgs.size());
            for (auto& msg : msgs) {
                messages.emplace_back(Napi::Persistent(Napi::Object(env, msg)));
            }
        }
        Messages getMessages(Napi::Env) override {
            Messages out;
            out.reserve(messages.size());
            for (auto& msg : messages) {
                out.emplace_back(msg.Value());
            }
            return out;
        }
    };

    // wgpu-native does not implement GetCompilationInfo: report the error kept at creation.
    interop::Promise<interop::Interface<interop::GPUCompilationInfo>> promise(env, PROMISE_INFO);
    Messages messages;
    if (!error_.empty()) {
        messages.push_back(
            interop::GPUCompilationMessage::Create<GPUCompilationMessage>(env, error_, code_));
    }
    promise.Resolve(
        interop::GPUCompilationInfo::Create<GPUCompilationInfo>(env, env, std::move(messages)));
    return promise;
}

std::string GPUShaderModule::getLabel(Napi::Env) {
    return label_;
}

void GPUShaderModule::setLabel(Napi::Env, std::string value) {
    shader_.SetLabel(std::string_view(value));
    label_ = value;
}

}  // namespace wgpu::binding
