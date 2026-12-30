# Sound with a sense of space: direction, distance, walls, rooms, Doppler

Marks: **[read]** code or document opened, **[page]** a fetched page (digest), **[search]** seen only in a search result, **[ran]** own experiment, **[proposal]**, **[unverified]**.
Paths are relative to `IcicleEngine/` in the checkout (`main` 55e46f5e). `% of a core` is time of one core of the build machine (Ryzen 9 9950X), which others used at the same time: the best of several runs, still easily off by half.

## 1. What to decide

**Recommendation.** The engine works out, once and in C#, what each voice sounds like: how loud in the left and the right ear, how dull, how much of it goes into the echo, how fast. The two backends only carry that out, with parts that exist on both sides by the same formula: a downmix, a low-pass filter, two gains, and one convolution for the echo of a room. In detail:

1. **Direction**: equal-power panning by default, the same two gains on both sides. A switch `AudioMixer.Headphones` turns on HRTF: the browser's own `PannerNode`, and on the desktop 64 filter taps per ear from **the very table the browsers use, which its file says is in the public domain** (24 KB).
2. **Distance**: today's curve, but it reaches silence at `MaxDistance`, plus the dullness that air adds.
3. **Rooms**: the existing `AudioVolume` gets `Echo` and `Walls`. `Echo` is a convolution with noise that dies away, made by the engine from the room's size; two rooms can sound at once, so walking from one into the other is a cross-fade. `Walls` muffles what is on the other side of the Volume's surface. It needs no physics and no rays.
4. **Rays** (`SoundOcclusionPlugin`, optional, in `Icicle.Physics`) add walls that are Colliders.
5. **Doppler**: a factor on `AudioSource`, 0 by default.
6. **No mixer of our own in an AudioWorklet.** Two thin executors give the same samples already.

Why: I built the desktop half as a prototype on miniaudio and the browser half from standard nodes, and the whole chain (downmix, low-pass, two gains, room) differs between them by **−129 dB** in Chromium and in Firefox [ran, one voice that stands still, at its own pitch]. That is rounding error. So the reason to run one mixer on both sides is gone, and what is left is about 300 lines of C++ and 120 lines of JavaScript.

What a person has to decide: whether the browser may lose HRTF as its default (it has it now, for everybody, also on loudspeakers). I recommend yes, because Unreal's documentation says that binaural panning "does not translate well over loudspeakers" [page], and no browser or desktop tells us which of the two the player has.

## 2. What the engine has now

### Components and mixing

- `AudioSource`: clip, bus, state, time, gain, pitch, flags (Loop, Spatial, Autoplay, Muted), `RefDistance` 1, `MaxDistance` 50, `Rolloff` 1 (`Src/Icicle.Audio/AudioSchema.cs:112-148`). `AudioListener`: gain, active, priority (`:153`); without one the ears are at the world origin. `AudioVolume`: five bus factors only (`:167`). `AudioMixer`: five bus gains and a mute mask (`:202`). `PlaySound`: one-shot, no place (`:274`) [read].
- "Bus" is a number multiplied into the gain of each voice in C# (`AudioRuntime.ComputeEffectiveBusGain`, `AudioRuntime.cs:513`). No backend knows buses, so there is nowhere to hang an effect [read].
- One System does the work: `icicle.audio.step`, PostUpdate, after the Transforms, pinned to the App Thread, `EditPolicy.Skip` (`AudioPlugin.cs:27-33`). It advances `Time` by `dt * pitch` and writes `State`, `Time` and the Message `AudioFinished`: nothing else that sound does reaches the World Hash. `AudioRuntime` is a resource with `state: false` (`AudioSchema.cs:254`), so anything kept there stays out of the hash [read].
- `AudioVolumes.EvaluateMultipliers` (`AudioVolumes.cs:37-55`) blends the Volumes around the listener with `VolumeMath.Collect` and `Blend` (`Src/Icicle.Core/Spatial/Volume.cs:387`, `:418`); `EvaluateVolumeWeight` (`:331`) gives a smooth 0 to 1 for any point, not only for the listener [read].
- `IHostAudio` (`Src/Icicle.Core/App/Host.cs:57`) hands the backend position, distances and rolloff and leaves attenuation and panning to it. The note at `AudioMath.ComputeInverseAttenuation` says so: "Backends apply this themselves" (`AudioSchema.cs:314`) [read].

### Who mixes, and on which thread

| | Mixes the samples | Told by | Direction today |
| --- | --- | --- | --- |
| Desktop | miniaudio 0.11.26 `ma_engine`, 48 kHz stereo, on the sound card's thread (`Native/Desktop/Src/audio_miniaudio.cpp:87-101`) | App Thread, through a blocking hop onto the window thread **for every call** (`DesktopAudio.RunOnThread`, `DesktopWindowThread.Invoke`) | two gains: (1 + cosine to the ear) / 2, never under 0.2 |
| Browser | the browser's audio thread | the page; a game in a worker sends one message per voice (`icicle-browser.js:2438`) | `PannerNode`, always `"HRTF"` (`:2257`) |
| Android, iOS | the same C++ file as `icicle_mobile_audio` | App Thread, directly (`Src/Icicle.Host.Native/Mobile/MobileAudio.cs`) | as desktop |
| Headless | nobody (`NullAudioBackend`) | | |

All [read]. Clips are decoded whole into memory, on both sides (`audio_miniaudio.cpp:153-184`, `decodeAudioData`).

### What is missing or not as the question assumes

- **The two sides do not sound alike today.** A source straight ahead arrives at −6.0 dB per ear on the desktop [read, `ma_spatializer_process_pcm_frames`] and at −1.1 dB per ear in the browser [ran, pink-weighted]: 5 dB apart. From the side the far ear is at −14 dB on the desktop and −3.6 dB in the browser.
- **`MaxDistance` does not end a sound.** It only stops getting quieter there (the field's own description says so). A thousand torches in a large world are a thousand voices that are mixed for ever. There is no limit on voices on either side [read].
- **A one-shot has no place.** `PlaySound` is "heard at the same loudness everywhere". Footsteps, hits and shots, which are most sounds of a game, need an Entity of their own to come from somewhere.
- **No Example or Template uses the `Spatial` flag** [read, grep], and no Template turns `icicle.audio` on. `Examples/TidalStation/Src/Soundscape.cs` works out indoors, outdoors and distance by hand, in about 20 lines. Turning that into Volumes is the test of whether this design is good.
- **The Editor makes no sound.** Nothing in `Icicle.Editor` calls an `audio.*` method, a source has no gizmo (an `AudioVolume` has, through `VolumeGizmo`), and `audio.play` on a clip that is not loaded yet stays silent in Edit Mode, because the transient waits for a Step that Edit Mode skips (`AudioRuntime.PlayTransient`, `startNow`) [read, not run].
- **The scene distance field cannot serve sound.** `GlobalSdf` is a texture on the GPU, rebuilt each frame around the camera, only with GI on (`Src/Icicle.Render/Gi/GlobalSdf.cs`) [read]. Reading it back costs frames of delay, and `Icicle.Audio` knows nothing of `Icicle.Render`.
- **None of the HRTF sets named in the question is needed**, and **HRTF needs no partitioned convolution**: 64 taps are cheaper as a plain sum. Partitioned convolution is for the echo.
- Changed gains jump. The browser half writes `.value` once a Step (`icicle-browser.js:2249`), which the standard defines as a step, not a ramp. miniaudio glides gains of spatial voices, but not `ma_sound_set_volume` on flat ones by default (`defaultVolumeSmoothTimeInPCMFrames` is 0) [read]. How audible that is: [unverified].

## 3. How others do it

| | Direction | Walls | Rooms | Doppler |
| --- | --- | --- | --- | --- |
| Unreal | Panning by default; Binaural needs a plugin and headphones [page] | one trace on a channel, off by default; low-pass, volume and interpolation time per attenuation setting [page]. **Ambient Zones** without a trace: a sound on the other side of an Audio Volume is quieter and duller [page] | reverb effect per Audio Volume, fade time, priority [search] | per sound [unverified] |
| Unity | pans; HRTF only with a spatializer SDK [page] | none built in [unverified] | Reverb Zone, inner and outer radius, mixed where they overlap [page] | `Doppler Level`, 0 for none [page] |
| Godot | pans, no HRTF [page] | none; a low-pass by distance, 5000 Hz and −24 dB by default [page] | send to a reverb bus per `Area3D` [read `audio_stream_player_3d.cpp`] | off by default [page]; from velocity, 343 m/s, held within 1/8 to 8 [read] |
| FMOD | own panner [unverified] | the engine integration casts rays and sets a parameter "Occlusion", which the sound designer connects to a filter; a separate Geometry API [search] | reverb spheres [unverified] | yes [unverified] |
| Wwise | plugin [unverified] | Rooms and Portals: through the wall with a loss, or round the corner through the opening [search; their site refuses fetching] | one auxiliary bus per Room [search] | yes [unverified] |
| Steam Audio | HRTF, nearest or blended from four directions [page] | one ray, or many rays to points in a ball around the source and the share that is free [read `direct_simulator.cpp`]; a wall lets 0.1 through in every band by default, which is −20 dB [read `SteamAudioMaterial.cs`] | traced or baked [unverified] | left to the engine [unverified] |

Facts that decide:

- **Two of the engines treat a room as a box that also muffles** (Unreal's Ambient Zones, Wwise's Rooms). That is exactly what an `AudioVolume` already is, and it is the only way that also works in a game without physics.
- **Echo as decaying noise.** Moorer 1979 found that the responses of the finest concert halls "sounded remarkably similar to white noise with an exponential amplitude envelope", convolved music with such noise, and calls it "the most natural-sounding of all the techniques we have tried, outside of using the measured impulse response of a concert hall". For stereo he takes two separate noises [read, Computer Music Journal 3(2)].
- **Distance is heard mostly in the ratio of direct sound to echo.** The echo of a room hardly gets quieter with distance, about 1 dB per doubling in a small auditorium [search, Zahorik]. So the echo must fall off more slowly than the direct sound.
- **A ball for a head** (Brown and Duda 1998: one delay and one shelf filter per ear) knows left from right only. Such sound is weakly externalised and has no height [search, Algazi, Duda and Thompson].

### Licences of measured heads

| Set | Terms | Verdict |
| --- | --- | --- |
| **The browsers' own table**, `IRC_Composite_C_R0195`: 187 directions, 256 taps, 44.1 kHz | Header of Mozilla's `IRC_Composite_C_R0195-incl.cpp`: derived by Chris Rogers by averaging the IRCAM Listen database; "This sample data has been granted to the Public Domain" [read]. The file around the data is MPL 2.0, so take the numbers, not the code | **use this** |
| MIT KEMAR | "free with no restrictions on use, provided the authors are cited" [read, README of the set] | the fallback, should anyone doubt the statement above |
| SADIE II | Apache 2.0, the set must be referenced [page] | allowed; 8802 directions, far more than needed |
| CIPIC | any purpose, also commercial, with the copyright notice [read, quoted in Steam Audio's `core/THIRDPARTY.md`] | allowed |
| ARI | [unverified] | not needed |

That this is the table the browsers play: I measured the response of `PannerNode` in Chromium 161 and Firefox 162 at 24 directions. At directions that lie on the grid the best match in the table is nearly always the right entry, at best within 0.05 dB (Firefox) and 0.15 dB (Chromium), at most within 3 dB, which is their own trimming [ran]. Safari: [unverified].

## 4. Measurements

**In the browser**, 32 voices, offline rendering [ran]:

| | Chromium 161 | Firefox 162 |
| --- | --- | --- |
| source and gain | 0.3 % | 0.07 % |
| source, gain and low-pass | 0.9 % | 0.4 % |
| `PannerNode` HRTF, still / moving | 1.8 % / 4.2 to 7.0 % | 3.0 % / 4.2 % |
| `PannerNode` equalpower, moving | **5.7 to 16.3 %** | 7.2 % |
| **two gains worked out by the engine, moving** | **0.9 to 1.2 %** | not run (Firefox has no `OfflineAudioContext.suspend`) |
| ball for a head: 2 delays, 2 shelves, 2 gains | 2.8 % | 2.4 % |
| `ConvolverNode`, stereo room of 1 / 2 / 4 s | 0.6 / 1.0 / 1.9 % | 0.4 / 0.6 / 1.1 % |
| feedback delay network, 8 lines, of nodes | 0.4 % | 0.3 % |
| the same in an AudioWorklet in JavaScript | 0.2 % | 0.1 % |
| an idle AudioWorklet | 0.05 % | 0.02 % |

- In Chromium the cheap-looking "equalpower" panner costs more than HRTF once it moves. Two `GainNode`s give the same samples for a sixth to a fourteenth.
- Giving a `ConvolverNode` a new room holds the page for 2.5, 5 and 10 ms (1, 2, 4 s) [ran]. So a room is set when it changes, not while it blends.
- One turn round a loop of nodes takes 128 samples longer than asked in Chromium, and exactly as asked in Firefox [ran]. A feedback network of nodes would decay differently in each browser.

**On the desktop**, 32 voices in miniaudio with my node, `-O3` without AVX, as the library is built [ran]:

| | still | moving |
| --- | --- | --- |
| as today | 0.39 % | 0.40 % |
| downmix, low-pass, two gains | 0.62 % | 0.62 % |
| downmix, low-pass, HRTF with 64 taps | 1.6 % | 2.4 % |
| added by a room of 1 / 2 / 4 s | 0.25 / 0.4 / 0.65 % | |

**Shorter filters** (minimum phase, delay between the ears kept apart), against the full table, in thirds of an octave from 250 Hz [ran]:

| Taps at 48 kHz | Table | rms error | worst third |
| --- | --- | --- | --- |
| 128 | 47 KB | 0.4 dB | 2.3 dB |
| **64** | **24 KB** | **0.8 dB** | **3.4 dB** |
| 32 | 12 KB | 1.1 dB | 5.6 dB |
| 16 | 6 KB | 2.0 dB | 8.8 dB |

The prototype with 64 taps against the browsers' HRTF, 24 directions: mean difference below 0.1 dB, rms 1.2 dB, worst third 5.3 dB (Chromium) and 6.7 dB (Firefox), time between the ears within 21 µs [ran].

**The ball** gets the time between the ears right (rms 29 µs), misses the level between them by 2.7 dB rms up to 4 kHz and 4.7 dB above, and is deaf to front against back, where the table differs by 4.6 dB rms [ran]. It costs more nodes in the browser than the panner has. Rejected.

**Managed code** (.NET 11, vectors of 8 floats) [ran]: 32 voices with 64 taps per ear 0.5 %, with 128 taps 1.0 to 1.1 %; partitioned convolution of a stereo room, blocks of 512: 0.2 to 0.3 % for 1 s, 0.4 to 0.5 % for 2 s, 0.7 to 1.0 % for 4 s; 8-line network 0.07 %. Managed code is fast enough. **What rules it out is the deadline.** A callback every 10 ms from a native thread into managed code, with a live heap of 375 MB: never late with 100 MB of garbage a second (longest 0.4 ms), up to 4.4 ms while a level loads, and 59 of 703 calls over 10 ms (longest 36 ms) with a heap in which many old objects get new links. In an earlier run that also threw 20 MB buffers into such a heap, one call took 1.5 s. Those last two are built to be the worst case, not a typical game. A card asks again after 10 ms. In the browser it is out altogether: the .NET runtime does not run inside an AudioWorklet [unverified], and without `--wasm-threads` there is no second thread to mix ahead on. So the samples stay in C++, in the file that mixes them today, and everything decided per Step is C#.

**Quality of the two kinds of echo** [ran]: echo density (1 = as dense as noise) of the 8-line network is 0.05 after 60 ms, 0.5 after 200 ms and 0.86 after 500 ms: single echoes for the first half second, which on a clap sounds like a rattle. The noise is at 1 from the start.

**Air**: the formula of ISO 9613-1 (written from memory, not checked against the text) gives 105 dB/km at 8 kHz, 20 °C and 50 % humidity; the frequency that has lost 3 dB is within 10 % of `8000 * sqrt(30 / d)` Hz from 10 to 100 m [ran].

**The hop to the window thread**: 32 single calls the way `DesktopWindowThread.Invoke` does it take 108 µs a frame at the median, 222 µs at the 95th percentile [ran, a copy of the mechanism]. One call per Step removes that.

**Rays**: the engine's own baseline has 812 000 mixed queries a second with 12 000 bodies (`docs/benchmarks/baseline-2026-12-05.md:51`) [read], so 32 rays are about 40 µs. In the browser: [unverified].

## 5. Proposed design

### 5.1 What an author sets

```csharp
// a fire that burns in one place
world.Spawn(new Transform(new Vector3(4, 1, 0)), new AudioSource { Clip = fire, Flags = AudioSourceFlags.Spatial | AudioSourceFlags.Loop | AudioSourceFlags.Autoplay });
// a hit where it happened
sounds.Write(new PlaySound(hit, contact.Point));
// a hall: its echo comes from its size, and its walls keep the street out
world.Spawn(new Transform(new Vector3(0, 4, 0)), new Volume { HalfExtents = new Vector3(10, 4, 20), BlendRadius = 1.5f }, new AudioVolume { Echo = 0.3f, Walls = 0.8f });
```

No listener is needed: without an active `AudioListener` the ears are at the window's Camera, found by name as `WorldStreaming.cs:419-446` finds it. Take that search out into one helper in `Icicle.Core` that both use.

### 5.2 Components

| Where | Field | Default | Meaning |
| --- | --- | --- | --- |
| `AudioSource` | `MaxDistance` (changed) | 50 | Silent from here on, and then no voice is played: `Time` goes on alone. |
| | `Doppler` (new) | 0 | How far movement bends the pitch: 1 as in air, 0 not at all. |
| `PlaySound` | `Spatial`, `Position`, `RefDistance`, `MaxDistance` (new) | false, 0, 1, 50 | `new PlaySound(clip, position)` sets the first two. It stays where it was sent. |
| `AudioVolume` | `Echo` (new) | 0 | Loudness of the room's echo: at 1, as loud as the source from `RefDistance`. |
| | `EchoTime` (new) | 0 | Seconds until the echo has lost 60 dB. 0 takes it from the size of the Volume. |
| | `EchoBrightness` (new) | 0.5 | How long high tones last compared with low ones. |
| | `Walls` (new) | 0 | How much the surface keeps out: 1 is −12 dB and dull. |
| `AudioMixer` | `Headphones` (new) | false | HRTF instead of panning. The game's settings screen sets it, like the gains; `audio.headphones` in the console comes for free from `ConsoleOverrides`. |

`EchoTime` from the size is Sabine's formula, `0.161 * V / (0.15 * S)` with volume V and surface S of the shape, held within 0.2 to 4 s; an Unbound Volume takes 1.5 s. A room of 10 × 10 × 3 m comes to 1.0 s. The 0.15 is a guess for plain walls [proposal].

`AudioMixer.Headphones` is World state, as the gains are. That is a player's wish and not part of the game, but so are the gains, and a second place for such wishes would be new policy.

### 5.3 What the engine computes: `Src/Icicle.Audio/AudioSpace.cs`, plain functions

With `to` = source − ears, `d` = its length, `x` = `to` along the listener's right (normalised forward × up), divided by `max(d, RefDistance)`:

- **Attenuation**: `a(d) = (inv(d) − inv(max)) / (1 − inv(max))` where `inv(d) = ref / (ref + rolloff * (d − ref))`, 1 below `ref`, 0 beyond `max`. With `Rolloff` 0 (no fading) it is 1 up to `max`. If `max <= ref`, 1 up to `max`.
- **Panning**: `q = (asin(x) + π/2) / 2`, `left = cos q`, `right = sin q`. At ear height that is the standard's "equalpower" formula [read, Web Audio 1.1]. Overhead it passes through the middle instead of jumping, and closer than `RefDistance` it closes in on the middle, so a source does not flip sides as the ears walk through it.
- **Blocked** `b`, 0 to 1: `1 − Π(1 − Walls_v * |w_v(ears) − w_v(source)|)` over all AudioVolumes with `Walls`, `w_v` from `EvaluateVolumeWeight`; then `1 − (1 − b)(1 − rays)`. Both inside or both outside gives 0, and `BlendRadius` makes the doorway soft.
- **Loudness**: `g = Gain * bus * 10^(−12 * b / 20)`. Direct sound `g * a`, into the echo `g * sqrt(a)`: the echo loses half as many decibels, so far sources drown in it.
- **Cutoff** of the low-pass (second order, Q = 1/√2): the lower of `20000 * (1000 / 20000)^b` and, for the air, `8000 * sqrt(30 / d)`. Both values for a wall need a person's ears.
- **Doppler**: `rate = 1 − Doppler * (d − d_before) / (343 * dt)`, held within 0.5 to 2, multiplied into the backend's pitch only. A change faster than 170 m/s is a jump (a cut of the camera, a teleport) and gives 1. Because it is made from the change of distance, the sound gets out of step with `Time` by at most (change of distance) / 343 s, however long it plays: 0.15 s for 50 m. No resynchronising is needed. At the end of a clip the runtime waits that long before it stops the voice.
- **Rooms**: over the enabled Volumes with `Echo` or `Walls` in blend order, `c_i = Echo_i * w_i * Π_{j after i}(1 − w_j)`. The two largest are heard. A Volume that sets neither (one that only lowers the music) takes no part.
- **The sound of a room** (`HallShape`): for each ear, uniform noise from a fixed seed, split at 2 kHz by a one-pole low-pass; the low part times `10^(−3t / T)`, the high part times `10^(−3t / (T * brightness))`; scaled so the squares sum to 1, which makes `Echo` mean the same for every length. Asked for 1.5 s it measures 1.46 to 1.59 s from 125 Hz to 2 kHz, 1.06 s at 8 kHz [ran]. Kept by (T, brightness) rounded to 0.05.

Only Spatial voices are filtered and sent to the echo. Flat ones (music, UI) pass through in stereo as they are. A Spatial clip in stereo is mixed down to mono first; today each side treats it differently.

**World Hash**: all of this reads the World and writes only `AudioRuntime`. `State` and `Time` go on as now, from `dt` and `Pitch` alone. A test plays the same Scene and input on `NullAudioBackend`, on miniaudio without a device, on a backend that is not `Heard`, and with and without the ray plugin, and compares the hash of every Step.

### 5.4 The contract with the backends (`Host.cs`)

```csharp
/// What a voice sounds like from now on. Left and Right are loudness; a Spatial voice is mixed down to mono, dulled above Cutoff Hz and sent into the rooms by Echo.
public readonly record struct AudioVoiceMix(float Left, float Right, float Echo, float Cutoff, float Pitch, bool Loop, bool Spatial, Vector3 Direction);
public readonly record struct AudioVoiceChange(int VoiceId, AudioVoiceMix Mix);

void PlayVoice(int voiceId, int clipId, float offset, in AudioVoiceMix mix);
void UpdateVoices(ReadOnlySpan<AudioVoiceChange> changes);   // once a Step, only what changed
void StopVoice(int voiceId);
void SetOutput(float gain, bool headphones, float roomA, float roomB);   // in place of SetListener
void SetRoom(int room, ReadOnlySpan<float> left, ReadOnlySpan<float> right);   // 48 kHz; heard 512 samples after the sound
```

`Direction` is a unit vector as the ears see it (right, up, back) and is used only with `headphones`, where the loudness is `sqrt(Left² + Right²) * 0.8`, because the table is about 2 dB louder than panning straight ahead. Changes glide over one Step on both sides.

**Desktop and mobile** (`audio_miniaudio.cpp`). Each `ma_sound` keeps resampling, looping and seeking, made with `MA_SOUND_FLAG_NO_SPATIALIZATION`. A Spatial one feeds a `VoiceNode` of ours (one stereo input; outputs: dry stereo, echo mono), which feeds the endpoint and two `RoomNode`s. The prototype has both nodes in 45 dense lines. To be added there:
- a safe handover of `AudioVoiceMix` from the App Thread to the sound card's thread (two copies and an atomic index; the prototype has none);
- `icicle_desktop_audio_read(handle, float* out, uint32_t frames)`, for engines without a device only. No test hears a single sample today; with this one they can.
- `RoomNode`: equal parts of 512 samples. Its unavoidable delay of one block is the 512 samples in the contract. A room of 2 s takes 3 MB. It stops working once its input has been silent for its length.
- the table as a header, 187 rows of one delay and 64 taps as `int16`. The library is 1.67 MB [read], so 24 KB are 1.4 %, also for a game without sound, as with miniaudio itself. Kept in `Icicle.Audio` instead, the Web would carry it for nothing.

**Browser** (`createAudioOutput`). Per Spatial voice: source → `BiquadFilterNode` (`channelCount` 1, `channelCountMode` "explicit", `Q` = −3.01, for the standard gives Q of a low-pass in decibels) → two `GainNode`s → `ChannelMergerNode`; and → `GainNode` → the echo bus → per room `GainNode` → `ConvolverNode` (`normalize = false`, the room after 512 zeros). With headphones, one gain and a `PannerNode` ("HRTF", `rolloffFactor` 0, position = `Direction`, listener never moved) in place of the two. Ramps by `setTargetAtTime(value, now, 0.015)`. Make the context with `{ sampleRate: 48000 }`, so that a room made at 48 kHz fits: a `ConvolverNode` refuses another rate. One message per Step to the page in place of one per voice.

### 5.5 Rays: `Src/Icicle.Physics/SoundOcclusionPlugin.cs`, optional

`Icicle.Audio` gets one seam, `AudioRuntime.Obstacles` of type `ISoundObstacles { bool Blocks(Vector3 ears, Vector3 source, Entity listener, Entity from, int turn); }`, empty by default. The plugin `icicle.soundOcclusion` (requires `icicle.audio` and `icicle.physics`) fills it with `PhysicsQueries.Raycast`, without sensors, leaving out the listener, the source and their ancestors as `FootIk` does. `Icicle.Physics` then refers to `Icicle.Audio`, as it does to `Icicle.Animation` for `FootIk`.

- One ray per Spatial voice and Step, in turn to the source and to three points half a metre around it, smoothed over 0.15 s: over a few Steps that is Steam Audio's share of free rays for the price of one. A new voice casts all four at once, so its first moment is right.
- Colliders on all layers block; a Resource `SoundOcclusion { LayerMask }` narrows it. 2D Colliders are left out.
- A direct call rather than a System, so that it also works in the first Step of a sound and while the Editor listens.

### 5.6 The Editor

1. **Spheres**: for a selected Spatial `AudioSource`, a sphere at `RefDistance` and a fainter one at `MaxDistance`, in the way of `PhysicsGizmo`. `VolumeGizmo` draws the AudioVolume already.
2. **Listen**, a button in the Viewport's toolbar, off by default. While it is on, the Editor sends its camera's pose with a new method `audio.listen` when the view or the World has changed, at most 30 times a second. The handler works out the mix from the World as it is now and plays every source that is playing or has `Autoplay`; without a pose it falls silent. It runs between Steps, keeps its own clock and writes no Component, so the Scene does not become unsaved.
3. **Play and stop** on an audio Asset and at the `Clip` field, over `audio.play` and `audio.stop`. `audio.play` has to wait for the clip to load, and transients have to age in Edit Mode.
4. `audio.status` reports per voice left, right, echo, cutoff and blocked, and the rooms with their weights. An agent cannot hear, so these numbers are how it checks a level.

### 5.7 Rejected

| | Why |
| --- | --- |
| Our own mixer in an AudioWorklet | Would need a resampler, a clip store in WASM memory (each clip twice), another WASM file and its build. It buys equal sound, which we have at −129 dB. Worth another look only for an effect that no standard node has. |
| A feedback delay network | Five times cheaper than a convolution, but both are under 1 %. Thin for the first half second, needs tuning by ear, and Chromium's loops are 128 samples too long. |
| `PannerNode` "equalpower" | Dearer than HRTF in Chromium when it moves, and we need the same numbers for the desktop anyway. |
| A managed mixer | Fast enough, but a collection can hold it past its deadline (section 4). |
| Rays as the only walls | Nothing in a game without physics, and nothing for a room whose door is open. |
| The scene distance field | On the GPU only. |

**Left out, because nobody asked**: Portals and sound that bends round corners, early reflections, recorded rooms (easy later: `SetRoom` takes any samples), an echo of the room the source is in when the ears are elsewhere, cones, sources with a size, surround sound, a head per player, limits on the number of voices, effects on buses, 2D rays, an echo amount per source.

## 6. Risks and what stays open

- **Nobody has listened.** Every number here is measured or calculated. −12 dB and 1 kHz for a wall, `Echo` 0.3, the 0.15 in Sabine's formula and the square root for the echo are guesses for a person to correct. Plan an hour with headphones and one with loudspeakers.
- The browser gives up HRTF as its default. Whoever wants it back sets one field.
- Stopping a voice still cuts it off at once on both sides, which can click. A glide to 0 over 10 ms before the stop would cure it; that was not asked for.
- The −129 dB hold for a voice that stands still. While values glide, the two sides differ slightly (a ramp per block against `setTargetAtTime`), and so may a changed pitch, which each side resamples in its own way, as today. Neither was compared.
- Three rooms in a row: the quieter of the two slots is replaced at once and its echo is cut off.
- Setting a new room costs the page about 5 ms for 2 s, plus the noise itself, which I did not time in C#. Do it when a room is first near, not on entry.
- Phones: nothing measured. HRTF on 32 voices may be too dear there.
- Unverified: Safari's table and its `sampleRate` option; rays in the browser; the terms of the IRCAM Listen database behind Mozilla's statement.

## 7. Pieces, in order

Each can be merged alone. Lines are rough, without generated references.

| | Piece | Done when | Code | Tests |
| --- | --- | --- | --- | --- |
| 1 | **One mix for both sides**: `AudioSpace` with attenuation and panning, the new contract, `VoiceNode`, the browser graph, one call per Step, `audio_read` | a rendered voice has the calculated loudness in each ear; the desktop and `out/chain-*.json` agree below −100 dB | 400 | 250 |
| 2 | **Distance and place**: silence and no voice beyond `MaxDistance`, air, `PlaySound` with a position, ears at the Camera, Doppler | a source beyond `MaxDistance` starts no voice and `AudioFinished` still comes on time; equal World Hash | 200 | 200 |
| 3 | **Echo**: fields, `HallShape`, two rooms, `RoomNode`, `ConvolverNode` | the measured decay is within 10 % of `EchoTime` at 1 kHz; halfway through a doorway both rooms sound | 350 | 200 |
| 4 | **Walls** by Volume | same side: unchanged; other side: −12 dB and dull; smooth across `BlendRadius` | 60 | 100 |
| 5 | **Headphones**: table, a program that makes it, ears in `VoiceNode`, `PannerNode` | within 1.5 dB rms of the browsers' table in thirds of an octave; same loudness as panning straight ahead within 1 dB | 220 | 100 |
| 6 | **Rays**: `ISoundObstacles`, the plugin, its row in `CliEnginePlugins` and in `PackageGraphTests` | a wall between them muffles, its own Collider does not; the World Hash is that of a run without the plugin | 150 | 120 |
| 7 | **Editor**: spheres, Listen, play and stop, status, Chinese texts | Listen leaves the Scene unchanged | 350 | 200 |
| 8 | **Show it**: `TidalStation` on Volumes in place of its own formulas, sound switched on in the first- and third-person Templates, the guide | the hand-made mixing in `Soundscape.cs` is gone | 150 | — |

Pieces 1 to 4 give the sense of space. 5, 6 and 7 do not depend on each other.

**To start from**: the scratch folder `sound/`. `proto/proto.cpp`: both nodes, the ears and the measurements. `py/table.py`: the table from Mozilla's file; `py/fit.py`: shorter filters and the ball; `py/chain.py`: desktop against browsers; `py/room.py`: decay and density. `web/run.mjs chrome|firefox <page>`: opens a page without a window and prints what it reports; `web/chain.html` is the browser graph of 5.4. `cs/`: managed costs and collections. A trap in the table: Mozilla's file calls the azimuths clockwise, but the left ear hears a source on the right in the rows around 270°. With the sign the other way round the ears are swapped and the error against the browsers is 11.5 dB in place of 1.2.

**Sources**: Web Audio API 1.1 (`index.bs` in WebAudio/web-audio-api); Chromium `hrtf_panner.cc`, `hrtf_elevation.cc`; Mozilla `IRC_Composite_C_R0195-incl.cpp`, `HRTFElevation.cpp`; miniaudio 0.11.26 (public domain or MIT-0); Moorer, "About This Reverberation Business", 1979; MIT KEMAR `README`, `hrtfdoc.txt`; SADIE II database page; Steam Audio `core/THIRDPARTY.md`, `direct_simulator.cpp`, `SteamAudioMaterial.cs`, Unity guide; Godot `audio_stream_player_3d.cpp` and class reference; Unreal "Sound Attenuation", "Ambient Zones"; Unity "Audio Source", "Audio Reverb Zone".
