#pragma once

#include <cstddef>
#include <cstdint>

namespace icicle::desktop {

struct NativeAudioVoiceParams {
  uint32_t clipId;
  float gain;
  float pitch;
  int32_t loop;
  float offsetSeconds;
  int32_t spatial;
  float posX;
  float posY;
  float posZ;
  float refDistance;
  float maxDistance;
  float rolloff;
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
int32_t nativeAudioPlayVoice(uint64_t handle, uint32_t voiceId, const NativeAudioVoiceParams& p);
void nativeAudioUpdateVoice(uint64_t handle, uint32_t voiceId, const NativeAudioVoiceParams& p);
void nativeAudioStopVoice(uint64_t handle, uint32_t voiceId);
void nativeAudioSetListener(
    uint64_t handle,
    float px, float py, float pz,
    float fx, float fy, float fz,
    float ux, float uy, float uz,
    float gain);
#ifdef ICICLE_MOBILE_AUDIO
}
#endif

}  // namespace icicle::desktop
