#pragma once

#include <cstddef>
#include <cstdint>

namespace icicle::desktop {

// The memory layout of AudioVoiceMix, AudioVoiceChange and AudioOutput in C#.
struct NativeVoiceMix {
  float left;
  float right;
  float echo;
  float cutoff;  // Hz
  float pitch;
  uint8_t loop;
  uint8_t spatial;
  uint8_t headphones;
  float direction[3];  // Right, up and back.
};

struct NativeVoiceChange {
  uint32_t voiceId;
  NativeVoiceMix mix;
};

struct NativeAudioOutput {
  float roomA;
  float roomB;
};

#ifdef ICICLE_MOBILE_AUDIO
extern "C" {
int32_t nativeAudioSetPlaying(uint64_t handle, int32_t active);
#endif
uint64_t createNativeAudioEngine(int32_t headlessNull);
void destroyNativeAudioEngine(uint64_t handle);
int32_t nativeAudioGetState(uint64_t handle);  // 0=closed, 1=headless, 2=running
uint32_t nativeAudioGetSampleRate(uint64_t handle);
int32_t nativeAudioLoadClip(uint64_t handle, uint32_t clipId, const uint8_t* data, size_t size);
void nativeAudioUnloadClip(uint64_t handle, uint32_t clipId);
int32_t nativeAudioPlayVoice(uint64_t handle, uint32_t voiceId, uint32_t clipId, float offsetSeconds, const NativeVoiceMix* mix);
void nativeAudioUpdateVoices(uint64_t handle, const NativeVoiceChange* changes, uint32_t count);
void nativeAudioStopVoice(uint64_t handle, uint32_t voiceId);
int32_t nativeAudioSetRoom(uint64_t handle, uint32_t room, const float* left, const float* right, uint32_t samples);
void nativeAudioSetOutput(uint64_t handle, const NativeAudioOutput* output);
// Mixes the next frames of an engine without a sound card, in stereo; 0 for any other engine.
int32_t nativeAudioRead(uint64_t handle, float* out, uint32_t frames);
#ifdef ICICLE_MOBILE_AUDIO
}
#endif

}  // namespace icicle::desktop
