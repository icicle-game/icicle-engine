// Ogg Vorbis decoding: miniaudio enables its Vorbis decoder when the stb_vorbis header precedes it.
#define STB_VORBIS_HEADER_ONLY
#include "extras/stb_vorbis.c"

#define MINIAUDIO_IMPLEMENTATION
#define MA_NO_ENCODING
#define MA_NO_GENERATION
#define MA_NO_FLAC
#include "miniaudio.h"

#undef STB_VORBIS_HEADER_ONLY
#include "extras/stb_vorbis.c"

#include "audio_miniaudio.h"
#include "audio_nodes.h"

#include <algorithm>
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
  ma_sound sound{};  // Reads the clip, at its pitch and in a loop, and feeds the node.
  VoiceNode node;
  bool bufferInit = false;
  bool soundInit = false;
  bool nodeInit = false;

  ~ActiveVoice() {
    if (soundInit) ma_sound_uninit(&sound);
    if (nodeInit) ma_node_uninit(&node, nullptr);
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
  std::unique_ptr<RoomsNode> rooms;  // Made with the first room: a game without any mixes nothing for them.
  NativeAudioOutput output{};

  ~NativeAudioInstance() {
    voices.clear();
    if (rooms) ma_node_uninit(rooms.get(), nullptr);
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

const ma_node_vtable kVoiceTable = {mixVoice, nullptr, 1, 2, 0};
const ma_node_vtable kRoomsTable = {mixRooms, nullptr, 1, 1, MA_NODE_FLAG_CONTINUOUS_PROCESSING};  // A room rings on without voices.

ma_result initNode(ma_engine* engine, const ma_node_vtable* table, const ma_uint32* channelsIn, const ma_uint32* channelsOut, ma_node_base* node) {
  ma_node_config config = ma_node_config_init();
  config.vtable = table;
  config.pInputChannels = channelsIn;
  config.pOutputChannels = channelsOut;
  return ma_node_init(ma_engine_get_node_graph(engine), &config, nullptr, node);
}

void applyMix(ActiveVoice& voice, const NativeVoiceMix& mix) {
  voice.node.target.left.store(mix.left, std::memory_order_relaxed);
  voice.node.target.right.store(mix.right, std::memory_order_relaxed);
  voice.node.target.echo.store(mix.echo, std::memory_order_relaxed);
  voice.node.target.cutoff.store(mix.cutoff, std::memory_order_relaxed);
  voice.node.target.spatial.store(mix.spatial != 0, std::memory_order_relaxed);
  voice.node.target.headphones.store(mix.headphones != 0, std::memory_order_relaxed);
  for (int axis = 0; axis < 3; axis++) voice.node.target.direction[axis].store(mix.direction[axis], std::memory_order_relaxed);
  ma_sound_set_pitch(&voice.sound, mix.pitch);
  ma_sound_set_looping(&voice.sound, mix.loop != 0 ? MA_TRUE : MA_FALSE);
}

void applyOutput(NativeAudioInstance& inst) {
  if (!inst.rooms) return;
  inst.rooms->targets[0].store(inst.output.roomA, std::memory_order_relaxed);
  inst.rooms->targets[1].store(inst.output.roomB, std::memory_order_relaxed);
}

}  // namespace

uint64_t createNativeAudioEngine(int32_t headlessNull) {
  auto inst = std::make_shared<NativeAudioInstance>();
  ma_engine_config cfg = ma_engine_config_init();
  cfg.channels = 2;
  cfg.sampleRate = static_cast<ma_uint32>(kMixRate);
  cfg.listenerCount = 1;
#ifdef ICICLE_MOBILE_AUDIO
  cfg.noAutoStart = MA_TRUE;
#endif
  // Without a card nothing says how many frames to mix at once, and miniaudio then reads one output of a node to the end before
  // the other.
  const auto withoutDevice = [&cfg] {
    cfg.noDevice = MA_TRUE;
    cfg.periodSizeInFrames = 480;
  };
  if (headlessNull != 0) withoutDevice();

  ma_result res = ma_engine_init(&cfg, &inst->engine);
  if (res != MA_SUCCESS && headlessNull == 0) {
    // Graceful fallback when running without an active OS sound daemon.
    withoutDevice();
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

#ifdef ICICLE_MOBILE_AUDIO
int32_t nativeAudioSetPlaying(uint64_t handle, int32_t active) {
  auto inst = findAudio(handle);
  if (!inst || inst->isNull) return 0;
  std::lock_guard<std::mutex> lock(inst->mu);
  return (active ? ma_engine_start(&inst->engine) : ma_engine_stop(&inst->engine)) == MA_SUCCESS;
}
#endif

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

  constexpr uint64_t kChunkFrames = 4096;
  std::vector<float> tmp(kChunkFrames * clip->channels);
  for (;;) {
    ma_uint64 readFrames = 0;
    ma_result r = ma_decoder_read_pcm_frames(&decoder, tmp.data(), kChunkFrames, &readFrames);
    if (readFrames > 0) {
      clip->pcm.insert(clip->pcm.end(), tmp.begin(), tmp.begin() + static_cast<size_t>(readFrames * clip->channels));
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

int32_t nativeAudioPlayVoice(uint64_t handle, uint32_t voiceId, uint32_t clipId, float offsetSeconds, const NativeVoiceMix* mix) {
  auto inst = findAudio(handle);
  if (!inst || !mix) return 0;
  std::lock_guard<std::mutex> lock(inst->mu);
  auto it = inst->clips.find(clipId);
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

  const ma_uint32 clip = 2, heard[2] = {2, 1};
  if (initNode(&inst->engine, &kVoiceTable, &clip, heard, &voice->node.base) != MA_SUCCESS) return 0;
  voice->nodeInit = true;
  if (ma_sound_init_from_data_source(
          &inst->engine, &voice->buffer, MA_SOUND_FLAG_NO_SPATIALIZATION | MA_SOUND_FLAG_NO_DEFAULT_ATTACHMENT, nullptr, &voice->sound) != MA_SUCCESS) {
    return 0;
  }
  voice->soundInit = true;
  // Before it is attached: the thread that mixes may come by at once, and would let the sound fade in from silence.
  applyMix(*voice, *mix);
  ma_node_attach_output_bus(&voice->sound, 0, &voice->node, 0);
  ma_node_attach_output_bus(&voice->node, 0, ma_engine_get_endpoint(&inst->engine), 0);
  if (inst->rooms) ma_node_attach_output_bus(&voice->node, 1, inst->rooms.get(), 0);
  if (offsetSeconds > 0.0f) {
    auto frame = static_cast<ma_uint64>(offsetSeconds * static_cast<float>(voice->clip->sampleRate));
    if (frame < voice->clip->frameCount) {
      ma_sound_seek_to_pcm_frame(&voice->sound, frame);
    }
  }
  ma_sound_start(&voice->sound);
  inst->voices[voiceId] = std::move(voice);
  return 1;
}

void nativeAudioUpdateVoices(uint64_t handle, const NativeVoiceChange* changes, uint32_t count) {
  auto inst = findAudio(handle);
  if (!inst || !changes) return;
  std::lock_guard<std::mutex> lock(inst->mu);
  for (uint32_t i = 0; i < count; i++) {
    auto it = inst->voices.find(changes[i].voiceId);
    if (it != inst->voices.end()) applyMix(*it->second, changes[i].mix);
  }
}

void nativeAudioStopVoice(uint64_t handle, uint32_t voiceId) {
  auto inst = findAudio(handle);
  if (!inst) return;
  std::lock_guard<std::mutex> lock(inst->mu);
  inst->voices.erase(voiceId);
}

int32_t nativeAudioSetRoom(uint64_t handle, uint32_t room, const float* left, const float* right, uint32_t samples) {
  auto inst = findAudio(handle);
  if (!inst || room > 1 || !left || !right || samples == 0) return 0;
  auto next = std::make_unique<Room>(left, right, samples);
  std::lock_guard<std::mutex> lock(inst->mu);
  if (!inst->rooms) {
    const ma_uint32 sent = 1, heard = 2;
    auto rooms = std::make_unique<RoomsNode>();
    if (initNode(&inst->engine, &kRoomsTable, &sent, &heard, &rooms->base) != MA_SUCCESS) return 0;
    inst->rooms = std::move(rooms);
    ma_node_attach_output_bus(inst->rooms.get(), 0, ma_engine_get_endpoint(&inst->engine), 0);
    for (auto& voice : inst->voices) ma_node_attach_output_bus(&voice.second->node, 1, inst->rooms.get(), 0);
    applyOutput(*inst);
  }
  inst->rooms->set(static_cast<int>(room), std::move(next));
  return 1;
}

void nativeAudioSetOutput(uint64_t handle, const NativeAudioOutput* output) {
  auto inst = findAudio(handle);
  if (!inst || !output) return;
  std::lock_guard<std::mutex> lock(inst->mu);
  inst->output = *output;
  applyOutput(*inst);
}

int32_t nativeAudioRead(uint64_t handle, float* out, uint32_t frames) {
  auto inst = findAudio(handle);
  if (!inst || !inst->isNull || !out) return 0;
  return ma_engine_read_pcm_frames(&inst->engine, out, frames, nullptr) == MA_SUCCESS;
}

}  // namespace icicle::desktop
