#define MINIAUDIO_IMPLEMENTATION
#define MA_NO_ENCODING
#define MA_NO_GENERATION
#define MA_NO_FLAC
#include "miniaudio.h"

#include "audio_miniaudio.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <vector>

namespace icicle::desktop {
namespace {

struct DecodedClip {
  std::vector<float> pcm;
  uint32_t channels = 0;
  uint32_t sampleRate = 0;
  uint64_t frameCount = 0;
};

struct ActiveVoice {
  std::shared_ptr<DecodedClip> clip;
  ma_audio_buffer buffer{};
  ma_sound sound{};
  bool bufferInit = false;
  bool soundInit = false;

  ~ActiveVoice() {
    if (soundInit) ma_sound_uninit(&sound);
    if (bufferInit) ma_audio_buffer_uninit(&buffer);
  }
};

struct NativeAudioInstance {
  ma_engine engine{};
  bool engineInit = false;
  bool isNull = false;
  uint32_t sampleRate = 48000;
  std::mutex mu;
  std::unordered_map<uint32_t, std::shared_ptr<DecodedClip>> clips;
  std::unordered_map<uint32_t, std::unique_ptr<ActiveVoice>> voices;

  ~NativeAudioInstance() {
    voices.clear();
    clips.clear();
    if (engineInit) ma_engine_uninit(&engine);
  }
};

std::mutex g_audioMutex;
uint64_t g_nextAudioHandle = 1;
std::unordered_map<uint64_t, std::shared_ptr<NativeAudioInstance>> g_audioInstances;

std::shared_ptr<NativeAudioInstance> findAudio(uint64_t handle) {
  std::lock_guard<std::mutex> lock(g_audioMutex);
  auto it = g_audioInstances.find(handle);
  return it == g_audioInstances.end() ? nullptr : it->second;
}

void applyVoiceParams(ma_sound* sound, const NativeAudioVoiceParams& p) {
  ma_sound_set_volume(sound, std::max(0.0f, p.gain));
  ma_sound_set_pitch(sound, std::clamp(p.pitch, 0.01f, 16.0f));
  ma_sound_set_looping(sound, p.loop != 0 ? MA_TRUE : MA_FALSE);
  ma_sound_set_spatialization_enabled(sound, p.spatial != 0 ? MA_TRUE : MA_FALSE);
  if (p.spatial != 0) {
    ma_sound_set_position(sound, p.posX, p.posY, p.posZ);
    ma_sound_set_min_distance(sound, std::max(0.001f, p.refDistance));
    ma_sound_set_max_distance(sound, std::max(p.refDistance, p.maxDistance));
    ma_sound_set_rolloff(sound, std::max(0.0f, p.rolloff));
  }
}

}  // namespace

uint64_t createNativeAudioEngine(int32_t headlessNull) {
  auto inst = std::make_shared<NativeAudioInstance>();
  ma_engine_config cfg = ma_engine_config_init();
  cfg.channels = 2;
  cfg.sampleRate = 48000;
  cfg.listenerCount = 1;
  if (headlessNull != 0) {
    cfg.noDevice = MA_TRUE;
  }

  ma_result res = ma_engine_init(&cfg, &inst->engine);
  if (res != MA_SUCCESS && headlessNull == 0) {
    // Graceful fallback when running without an active OS sound daemon.
    cfg.noDevice = MA_TRUE;
    res = ma_engine_init(&cfg, &inst->engine);
    inst->isNull = true;
  } else {
    inst->isNull = (headlessNull != 0);
  }
  if (res != MA_SUCCESS) {
    return 0;
  }
  inst->engineInit = true;
  inst->sampleRate = ma_engine_get_sample_rate(&inst->engine);

  std::lock_guard<std::mutex> lock(g_audioMutex);
  uint64_t id = g_nextAudioHandle++;
  g_audioInstances.emplace(id, std::move(inst));
  return id;
}

void destroyNativeAudioEngine(uint64_t handle) {
  std::shared_ptr<NativeAudioInstance> inst;
  {
    std::lock_guard<std::mutex> lock(g_audioMutex);
    auto it = g_audioInstances.find(handle);
    if (it == g_audioInstances.end()) return;
    inst = std::move(it->second);
    g_audioInstances.erase(it);
  }
  inst.reset();
}

int32_t nativeAudioGetState(uint64_t handle) {
  auto inst = findAudio(handle);
  if (!inst || !inst->engineInit) return 0;
  return inst->isNull ? 1 : 2;
}

uint32_t nativeAudioGetSampleRate(uint64_t handle) {
  auto inst = findAudio(handle);
  return inst ? inst->sampleRate : 0;
}

int32_t nativeAudioLoadClip(uint64_t handle, uint32_t clipId, const uint8_t* data, size_t size) {
  auto inst = findAudio(handle);
  if (!inst || !data || size == 0) return 0;

  ma_decoder_config decCfg = ma_decoder_config_init(ma_format_f32, 0, inst->sampleRate);
  ma_decoder decoder{};
  if (ma_decoder_init_memory(data, size, &decCfg, &decoder) != MA_SUCCESS) {
    return 0;
  }

  auto clip = std::make_shared<DecodedClip>();
  clip->channels = decoder.outputChannels;
  clip->sampleRate = decoder.outputSampleRate;

  constexpr size_t kMaxDecodedClipBytes = 256u * 1024u * 1024u;
  constexpr size_t kMaxDecodedClipSamples = kMaxDecodedClipBytes / sizeof(float);
  constexpr uint64_t kChunkFrames = 4096;
  if (clip->channels == 0 || clip->channels > 64 ||
      kChunkFrames > kMaxDecodedClipSamples / clip->channels) {
    ma_decoder_uninit(&decoder);
    return 0;
  }

  std::vector<float> tmp(static_cast<size_t>(kChunkFrames) * clip->channels);
  for (;;) {
    ma_uint64 readFrames = 0;
    ma_result r = ma_decoder_read_pcm_frames(&decoder, tmp.data(), kChunkFrames, &readFrames);
    if (readFrames > 0) {
      if (readFrames > kMaxDecodedClipSamples / clip->channels) {
        ma_decoder_uninit(&decoder);
        return 0;
      }
      const size_t newSamples = static_cast<size_t>(readFrames) * clip->channels;
      if (newSamples > kMaxDecodedClipSamples - clip->pcm.size()) {
        ma_decoder_uninit(&decoder);
        return 0;
      }
      clip->pcm.insert(clip->pcm.end(), tmp.begin(), tmp.begin() + static_cast<ptrdiff_t>(newSamples));
      clip->frameCount += readFrames;
    }
    if (r != MA_SUCCESS || readFrames < kChunkFrames) break;
  }
  ma_decoder_uninit(&decoder);

  if (clip->frameCount == 0 || clip->channels == 0) return 0;
  std::lock_guard<std::mutex> lock(inst->mu);
  inst->clips[clipId] = std::move(clip);
  return 1;
}

void nativeAudioUnloadClip(uint64_t handle, uint32_t clipId) {
  auto inst = findAudio(handle);
  if (!inst) return;
  std::lock_guard<std::mutex> lock(inst->mu);
  inst->clips.erase(clipId);
}

int32_t nativeAudioPlayVoice(uint64_t handle, uint32_t voiceId, const NativeAudioVoiceParams& p) {
  const double offset = static_cast<double>(p.offsetSeconds);
  if (!std::isfinite(offset) || offset < 0.0) return 0;
  auto inst = findAudio(handle);
  if (!inst) return 0;
  std::lock_guard<std::mutex> lock(inst->mu);
  auto it = inst->clips.find(p.clipId);
  if (it == inst->clips.end()) return 0;

  // Replace any existing voice with the same ID.
  inst->voices.erase(voiceId);

  auto voice = std::make_unique<ActiveVoice>();
  voice->clip = it->second;
  ma_audio_buffer_config bufCfg = ma_audio_buffer_config_init(
      ma_format_f32,
      voice->clip->channels,
      voice->clip->frameCount,
      voice->clip->pcm.data(),
      nullptr);
  bufCfg.sampleRate = voice->clip->sampleRate;
  if (ma_audio_buffer_init(&bufCfg, &voice->buffer) != MA_SUCCESS) return 0;
  voice->bufferInit = true;

  if (ma_sound_init_from_data_source(
          &inst->engine, &voice->buffer, 0, nullptr, &voice->sound) != MA_SUCCESS) {
    return 0;
  }
  voice->soundInit = true;
  applyVoiceParams(&voice->sound, p);
  if (offset > 0.0 && voice->clip->frameCount > 0 && voice->clip->sampleRate > 0) {
    const double maxFrame = static_cast<double>(voice->clip->frameCount);
    const double scaled = std::min(offset * static_cast<double>(voice->clip->sampleRate), maxFrame);
    if (scaled < maxFrame) {
      const auto frame = static_cast<ma_uint64>(scaled);
      if (frame < voice->clip->frameCount) {
        ma_sound_seek_to_pcm_frame(&voice->sound, frame);
      }
    }
  }
  ma_sound_start(&voice->sound);
  inst->voices[voiceId] = std::move(voice);
  return 1;
}

void nativeAudioUpdateVoice(uint64_t handle, uint32_t voiceId, const NativeAudioVoiceParams& p) {
  auto inst = findAudio(handle);
  if (!inst) return;
  std::lock_guard<std::mutex> lock(inst->mu);
  auto it = inst->voices.find(voiceId);
  if (it == inst->voices.end() || !it->second->soundInit) return;
  applyVoiceParams(&it->second->sound, p);
}

void nativeAudioStopVoice(uint64_t handle, uint32_t voiceId) {
  auto inst = findAudio(handle);
  if (!inst) return;
  std::lock_guard<std::mutex> lock(inst->mu);
  inst->voices.erase(voiceId);
}

void nativeAudioSetListener(
    uint64_t handle,
    float px, float py, float pz,
    float fx, float fy, float fz,
    float ux, float uy, float uz,
    float gain) {
  auto inst = findAudio(handle);
  if (!inst || !inst->engineInit) return;
  std::lock_guard<std::mutex> lock(inst->mu);
  ma_engine_listener_set_position(&inst->engine, 0, px, py, pz);
  ma_engine_listener_set_direction(&inst->engine, 0, fx, fy, fz);
  ma_engine_listener_set_world_up(&inst->engine, 0, ux, uy, uz);
  ma_engine_set_volume(&inst->engine, std::max(0.0f, gain));
}

}  // namespace icicle::desktop
