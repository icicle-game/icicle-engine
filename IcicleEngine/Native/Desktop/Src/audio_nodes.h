// The parts of the mix that miniaudio has no nodes for. The engine has worked out how loud, how dull and from where; these
// nodes only carry it out, by the formulas of the Web Audio standard, so that a browser plays the same samples.
#pragma once

#include "audio_heads.h"
#include "miniaudio.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <utility>
#include <vector>

namespace icicle::desktop {

constexpr float kMixRate = 48000.0f;

// A low-pass filter of second order without resonance: the BiquadFilterNode of a browser with a Q of -3.01 dB.
class LowPass {
 public:
  void tune(float cutoff) {
    if (cutoff == cutoff_) return;
    cutoff_ = cutoff;
    const float w = 6.28318531f * std::min(cutoff, kMixRate * 0.499f) / kMixRate;
    const float c = std::cos(w), a = std::sin(w) * 0.707106781f, k = 1.0f / (1.0f + a);
    b0_ = (1.0f - c) * 0.5f * k;
    b1_ = (1.0f - c) * k;
    a1_ = -2.0f * c * k;
    a2_ = (1.0f - a) * k;
  }

  float run(float x) {
    const float y = b0_ * (x + x2_) + b1_ * x1_ - a1_ * y1_ - a2_ * y2_;
    x2_ = x1_;
    x1_ = x;
    y2_ = y1_;
    y1_ = y;
    return y;
  }

 private:
  float cutoff_ = 0, b0_ = 0, b1_ = 0, a1_ = 0, a2_ = 0, x1_ = 0, x2_ = 0, y1_ = 0, y2_ = 0;
};

// Both ears of a listener with headphones. By the measured heads each of them hears a sound late and through a filter.
class Head {
 public:
  void takeOff() { on_ = false; }

  // The first of the two channels is the sound, and both become what the ears hear of it from `direction`.
  void run(float* both, ma_uint32 frames, const float* direction) {
    if (!on_) std::fill_n(past_, kHeadDelay + 1, 0.0f);
    for (ma_uint32 at = 0; at < frames; at += kChunk) turn(both + 2 * at, static_cast<int>(std::min(kChunk, frames - at)), direction);
  }

 private:
  static constexpr ma_uint32 kChunk = 256;

  struct Ear {
    float late, taps[kHeadTaps];
    float line[kHeadTaps - 1 + kChunk];  // The sound as it arrives here, with what the filter still needs of the past in front.
  };

  // A direction lies between two rings of the table, and in each between two of its rows.
  static void add(int ring, float around, float weight, Ear& to) {
    int first = 0;
    for (int r = 0; r < ring; r++) first += kHeadRing[r];
    const float at = around * static_cast<float>(kHeadRing[ring]);
    const int row = static_cast<int>(at);
    for (int side = 0; side < 2; side++) {
      const int16_t* from = kHeads[first + (row + side) % kHeadRing[ring]];
      const float share = weight * (side == 0 ? 1.0f - (at - static_cast<float>(row)) : at - static_cast<float>(row));
      to.late += share * kHeadStep * static_cast<float>(from[0]);
      for (int i = 0; i < kHeadTaps; i++) to.taps[i] += share * kHeadUnit * static_cast<float>(from[1 + i]);
    }
  }

  static void hear(const float* direction, float ownSide, Ear& to) {
    // Of these the versions for a float make the library need the newest glibc.
    constexpr double kTurn = 6.283185307179586, kRings = 24.0;  // Rings in a whole turn: they are 15 degrees apart, from -45 to 90.
    double around = std::atan2(double{ownSide * direction[0]}, double{-direction[2]}) / kTurn;
    if (around < 0.0) around += 1.0;
    const double up = std::clamp((std::asin(double{std::clamp(direction[1], -1.0f, 1.0f)}) / kTurn + 0.125) * kRings, 0.0, 9.0);
    const int ring = std::min(static_cast<int>(up), 8);
    to.late = 0.0f;
    std::fill_n(to.taps, kHeadTaps, 0.0f);
    const float above = static_cast<float>(up - ring);
    add(ring, static_cast<float>(around), 1.0f - above, to);
    add(ring + 1, static_cast<float>(around), above, to);
    to.late = std::round(to.late);  // Between two samples it would be dull, and nobody hears 10 microseconds.
  }

  static void filter(const float* line, const float* taps, float* out, int frames) {
    std::fill_n(out, frames, 0.0f);
    for (int k = 0; k < kHeadTaps; k += 4) {
      const float a = taps[k], b = taps[k + 1], c = taps[k + 2], d = taps[k + 3];
      const float* from = line + kHeadTaps - 1 - k;
      for (int i = 0; i < frames; i++) out[i] += a * from[i] + b * from[i - 1] + c * from[i - 2] + d * from[i - 3];
    }
  }

  // Glides within these frames to the new direction: from one delay to the other, and from one filter to the other.
  void turn(float* both, int frames, const float* direction) {
    constexpr int kKept = kHeadDelay + 1;
    for (int i = 0; i < frames; i++) past_[kKept + i] = both[2 * i];
    const bool turned = !on_ || !std::equal(direction, direction + 3, direction_);
    const float step = 1.0f / static_cast<float>(frames);
    for (int e = 0; e < 2; e++) {
      Ear& ear = ears_[e];
      if (!on_) {
        hear(direction, e == 0 ? -1.0f : 1.0f, ear);
        std::fill_n(ear.line, kHeadTaps - 1, 0.0f);
      }
      if (turned) hear(direction, e == 0 ? -1.0f : 1.0f, next_);
      const float later = turned ? (next_.late - ear.late) * step : 0.0f;
      float* arrived = ear.line + kHeadTaps - 1;
      for (int i = 0; i < frames; i++) {
        const float late = ear.late + later * static_cast<float>(i + 1);
        const int whole = static_cast<int>(late);
        const float* from = past_ + kKept + i - whole;
        arrived[i] = from[0] + (late - static_cast<float>(whole)) * (from[-1] - from[0]);
      }

      float before[kChunk], after[kChunk];
      filter(ear.line, ear.taps, before, frames);
      if (turned) {
        filter(ear.line, next_.taps, after, frames);
        for (int i = 0; i < frames; i++) before[i] += (after[i] - before[i]) * step * static_cast<float>(i + 1);
        ear.late = next_.late;
        std::copy_n(next_.taps, kHeadTaps, ear.taps);
      }
      for (int i = 0; i < frames; i++) both[2 * i + e] = before[i];
      std::copy_n(ear.line + frames, kHeadTaps - 1, ear.line);
    }
    std::copy_n(past_ + frames, kKept, past_);
    std::copy_n(direction, 3, direction_);
    on_ = true;
  }

  bool on_ = false;
  float direction_[3];
  float past_[kHeadDelay + 1 + kChunk];
  Ear ears_[2], next_;
};

// What the App Thread wants a voice to sound like. A block that is mixed while it writes may see only some of it, and glides to
// the rest in the next one.
struct VoiceTarget {
  std::atomic<float> left{0}, right{0}, echo{0}, cutoff{0};
  std::atomic<bool> spatial{false}, headphones{false};
  std::atomic<float> direction[3] = {0.0f, 0.0f, 0.0f};
};

struct VoiceNode {
  ma_node_base base{};  // First: miniaudio takes the one for the other.
  VoiceTarget target;
  // Where the glides have got to.
  float left = 0, right = 0, echo = 0, cutoff = 0;
  bool started = false;
  LowPass dull;
  Head head;
};

// One input, the two channels of the clip; two outputs, the two ears and what goes into the rooms.
inline void mixVoice(ma_node* node, const float** in, ma_uint32* framesIn, float** out, ma_uint32* framesOut) {
  constexpr ma_uint32 kTuned = 48;  // How many frames keep one cutoff while it glides.
  auto& voice = *static_cast<VoiceNode*>(node);
  const ma_uint32 frames = std::min(*framesIn, *framesOut);
  *framesIn = *framesOut = frames;
  if (frames == 0) return;

  const float left = voice.target.left.load(std::memory_order_relaxed);
  const bool spatial = voice.target.spatial.load(std::memory_order_relaxed);
  const float right = spatial ? voice.target.right.load(std::memory_order_relaxed) : left;
  const float echo = spatial ? voice.target.echo.load(std::memory_order_relaxed) : 0.0f;
  const float cutoff = voice.target.cutoff.load(std::memory_order_relaxed);
  if (!voice.started) {
    voice.left = left;
    voice.right = right;
    voice.echo = echo;
    voice.cutoff = cutoff;
    voice.started = true;
  }

  const float step = 1.0f / static_cast<float>(frames);
  const float leftStep = (left - voice.left) * step, rightStep = (right - voice.right) * step, echoStep = (echo - voice.echo) * step;
  for (ma_uint32 at = 0; at < frames;) {
    const ma_uint32 end = std::min(at + kTuned, frames);
    if (spatial) voice.dull.tune(end == frames ? cutoff : voice.cutoff + (cutoff - voice.cutoff) * static_cast<float>(end) * step);
    for (; at < end; at++) {
      float l = in[0][2 * at], r = in[0][2 * at + 1];
      if (spatial) l = r = voice.dull.run((l + r) * 0.5f);
      out[0][2 * at] = l * (voice.left + leftStep * static_cast<float>(at));
      out[0][2 * at + 1] = r * (voice.right + rightStep * static_cast<float>(at));
      out[1][at] = l * (voice.echo + echoStep * static_cast<float>(at));
    }
  }
  voice.left = left;
  voice.right = right;
  voice.echo = echo;
  voice.cutoff = cutoff;

  if (!spatial || !voice.target.headphones.load(std::memory_order_relaxed)) {
    voice.head.takeOff();
    return;
  }
  float direction[3];
  for (int axis = 0; axis < 3; axis++) direction[axis] = voice.target.direction[axis].load(std::memory_order_relaxed);
  voice.head.run(out[0], frames, direction);
}

// The complex Fourier transform of kSpan numbers.
constexpr int kBlock = 512, kSpan = 2 * kBlock;

class Fourier {
 public:
  Fourier() {
    for (int i = 0; i < kSpan; i++) {
      int r = 0;
      for (int bit = 1; bit < kSpan; bit <<= 1) r = r << 1 | ((i & bit) != 0);
      reversed_[i] = r;
    }
    for (int half = 1; half < kSpan; half <<= 1) {
      for (int k = 0; k < half; k++) {
        const double angle = 3.14159265358979323846 * k / half;
        cos_[half + k] = static_cast<float>(std::cos(angle));
        sin_[half + k] = static_cast<float>(-std::sin(angle));
      }
    }
  }

  // With the two parts exchanged it is the inverse, times kSpan.
  void run(float* re, float* im) const {
    for (int i = 0; i < kSpan; i++) {
      if (reversed_[i] <= i) continue;
      std::swap(re[i], re[reversed_[i]]);
      std::swap(im[i], im[reversed_[i]]);
    }
    for (int half = 1; half < kSpan; half <<= 1) {
      for (int from = 0; from < kSpan; from += 2 * half) {
        float *r0 = re + from, *i0 = im + from, *r1 = r0 + half, *i1 = i0 + half;
        for (int k = 0; k < half; k++) {
          const float tr = r1[k] * cos_[half + k] - i1[k] * sin_[half + k];
          const float ti = r1[k] * sin_[half + k] + i1[k] * cos_[half + k];
          r1[k] = r0[k] - tr;
          i1[k] = i0[k] - ti;
          r0[k] += tr;
          i0[k] += ti;
        }
      }
    }
  }

 private:
  int reversed_[kSpan];
  float cos_[kSpan], sin_[kSpan];
};

inline const Fourier& fourier() {
  static const Fourier instance;
  return instance;
}

// The echo of one room: the convolution of what goes in with what each ear hears of a click there, in equal parts of kBlock
// samples. It comes out one block late.
class Room {
 public:
  // On the App Thread. Both ears go through one transform, as the two parts of a complex number.
  Room(const float* left, const float* right, uint32_t samples) : click_((samples + kBlock - 1) / kBlock), heard_(click_.size()) {
    for (uint32_t i = 0; i < samples; i++) {
      click_[i / kBlock].re[i % kBlock] = left[i] / kSpan;
      click_[i / kBlock].im[i % kBlock] = right[i] / kSpan;
    }
    for (auto& part : click_) fourier().run(part.re, part.im);
  }

  // One sample in, one out for each ear; every kBlock samples the caller turns the block.
  void exchange(int at, float in, float* out) {
    out[0] += left_[at];
    out[1] += right_[at];
    in_[at] = in;
  }

  void turn() {
    const size_t parts = click_.size();
    const bool silent = std::all_of(in_, in_ + kBlock, [](float x) { return x == 0.0f; });
    quiet_ = silent ? quiet_ + 1 : 0;
    if (quiet_ > parts + 1) return;  // Nothing rings any more, and what is left in the blocks is silence.

    at_ = (at_ + parts - 1) % parts;
    Part& now = heard_[at_];
    std::memcpy(now.re, last_, sizeof last_);
    std::memcpy(now.re + kBlock, in_, sizeof in_);
    std::memset(now.im, 0, sizeof now.im);
    std::memcpy(last_, in_, sizeof in_);
    fourier().run(now.re, now.im);

    float re[kSpan] = {}, im[kSpan] = {};
    for (size_t p = 0; p < parts; p++) {
      const Part &x = heard_[(at_ + p) % parts], &h = click_[p];
      for (int i = 0; i < kSpan; i++) {
        re[i] += x.re[i] * h.re[i] - x.im[i] * h.im[i];
        im[i] += x.re[i] * h.im[i] + x.im[i] * h.re[i];
      }
    }
    fourier().run(im, re);
    std::memcpy(left_, re + kBlock, sizeof left_);
    std::memcpy(right_, im + kBlock, sizeof right_);
  }

 private:
  struct Part {
    float re[kSpan] = {}, im[kSpan] = {};
  };
  std::vector<Part> click_, heard_;
  size_t at_ = 0, quiet_ = 0;
  float in_[kBlock] = {}, last_[kBlock] = {}, left_[kBlock] = {}, right_[kBlock] = {};
};

// Both rooms: one input, what the voices send, and one output, the two ears.
struct RoomsNode {
  ma_node_base base{};  // First, as in VoiceNode.
  std::atomic<float> targets[2] = {0.0f, 0.0f};
  float gains[2] = {0, 0};
  std::unique_ptr<Room> rooms[2];
  int at = 0;

  // The App Thread leaves a new room here and later takes away the one it replaced, so that the thread that mixes neither waits
  // nor frees memory.
  std::mutex gate;
  std::unique_ptr<Room> waiting[2];
  std::atomic<bool> arrived[2] = {false, false};

  void set(int room, std::unique_ptr<Room> next) {
    std::lock_guard<std::mutex> lock(gate);
    waiting[room] = std::move(next);
    arrived[room] = true;
  }
};

inline void mixRooms(ma_node* node, const float** in, ma_uint32* framesIn, float** out, ma_uint32* framesOut) {
  auto& all = *static_cast<RoomsNode*>(node);
  const ma_uint32 frames = std::min(*framesIn, *framesOut);
  *framesIn = *framesOut = frames;
  std::fill_n(out[0], 2 * frames, 0.0f);
  if (frames == 0) return;

  for (int r = 0; r < 2; r++) {
    if (!all.arrived[r] || !all.gate.try_lock()) continue;
    std::swap(all.rooms[r], all.waiting[r]);
    all.arrived[r] = false;
    all.gate.unlock();
  }

  const int start = all.at;
  for (int r = 0; r < 2; r++) {
    const float gain = all.targets[r].load(std::memory_order_relaxed), step = (gain - all.gains[r]) / static_cast<float>(frames);
    int at = start;
    if (Room* room = all.rooms[r].get()) {
      for (ma_uint32 i = 0; i < frames; i++) {
        room->exchange(at, in[0][i] * (all.gains[r] + step * static_cast<float>(i)), out[0] + 2 * i);
        if (++at == kBlock) {
          at = 0;
          room->turn();
        }
      }
    }
    all.gains[r] = gain;
  }
  all.at = static_cast<int>((start + frames) % kBlock);
}

}  // namespace icicle::desktop
