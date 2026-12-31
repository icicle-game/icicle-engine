# Icicle.Audio

The types of `Icicle.Audio` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [AudioAssets](#audioassets): Asset Kind (`icicle.audio`) and source file Importer (`.wav`, `.ogg`, `.mp3`).
- [AudioBus](#audiobus): The group a sound belongs to; `AudioMixer` sets how loud each group is.
- [AudioClip](#audioclip): Decoded audio asset metadata paired with its raw container bytes for Host decoding.
- [AudioMixer](#audiomixer): How loud each audio bus is, for the whole game.
- [AudioPlayState](#audioplaystate): What an `AudioSource` does now.
- [AudioPlugin](#audioplugin): Registers `icicle.audio` asset kind/importer, ECS components, mixer, runtime step system, and `audio.*` RPCs.
- [AudioRuntime](#audioruntime): Decides which clips and voices the `IHostAudio` has, and works out what each voice sounds like to the ears.
- [AudioSource](#audiosource): Plays one audio clip, either the same everywhere or from the position of its Entity.
- [AudioSourceFlags](#audiosourceflags): How an `AudioSource` plays; several can be combined.
- [PlaySound](#playsound): Send it to play a sound once: a click, a coin, a hit.
- [TransientPlayOptions](#transientplayoptions): What `AudioRuntime.PlayTransient` plays: a sound without an Entity.

## AudioAssets

`static class AudioAssets`

Asset Kind (`icicle.audio`) and source file Importer (`.wav`, `.ogg`, `.mp3`).

Used in: FirstPerson, PhysicsPile, ThirdPerson, TidalStation.

- `string AssetKindId = "icicle.audio"`: The kind of audio clips, for `IcicleFieldAttribute.AssetKind` on a field that names one.
- `string ImporterId = "icicle.audio"`
- `int ImporterVersion = 2`
- `AudioClip ParseClip(byte[] bytes)`: Makes a clip of the bytes of a WAV, Ogg Vorbis or MP3 file, as for a sound that the game computes; throws a `FormatException` for anything else.
- `AssetKindDefinition AssetKind`
- `ImporterDefinition Importer`: Validates binary audio source files and passes raw container bytes through unchanged.

## AudioBus

`enum AudioBus`

The group a sound belongs to; `AudioMixer` sets how loud each group is.

Used in: TidalStation.

- `Master`: The bus all others pass through: a source on it takes the Master gain alone.
- `Music`
- `Sfx`
- `Voice`
- `Ui`

## AudioClip

`record AudioClip : IEquatable<AudioClip>`

Decoded audio asset metadata paired with its raw container bytes for Host decoding.

Used in: PhysicsPile.

- `AudioClip(AudioFormat Format, int SampleRate, int Channels, double Duration, int ByteLength, byte[] Bytes)`: Decoded audio asset metadata paired with its raw container bytes for Host decoding.
- `AudioFormat Format`
- `int SampleRate`
- `int Channels`
- `double Duration`
- `int ByteLength`
- `byte[] Bytes`

## AudioMixer

`struct AudioMixer`

How loud each audio bus is, for the whole game.

Used in: TidalStation.

- `float Master`: Gain of all sound, multiplied into every other bus: 0 is silent, 1 changes nothing.
- `float Music`: Gain of the sources on the Music bus, multiplied by Master.
- `float Sfx`: Gain of the sources on the Sfx bus, multiplied by Master.
- `float Voice`: Gain of the sources on the Voice bus, multiplied by Master.
- `float Ui`: Gain of the sources on the Ui bus, multiplied by Master.
- `AudioBusMask Muted`: The buses that are silent whatever their gain; Master silences all of them.
- `bool Headphones`: Whether the player wears headphones: Spatial sounds then come from ahead, behind, above and below as well, as the shape of a head tells. On loudspeakers that sounds wrong.
- `readonly float GainOf(AudioBus bus)`
- `readonly AudioMixer WithBusGain(AudioBus bus, float gain)`

## AudioPlayState

`enum AudioPlayState`

What an `AudioSource` does now.

Used in: TidalStation.

- `Stopped`: Silent, and Time goes back to 0: the clip starts over the next time it plays.
- `Playing`: Heard, and Time advances.
- `Paused`: Silent, and Time stays where it is: the clip goes on from there.

## AudioPlugin

`static class AudioPlugin`

Registers `icicle.audio` asset kind/importer, ECS components, mixer, runtime step system, and `audio.*` RPCs.

Used in: PhysicsPile.

- `string PluginName = "icicle.audio"`
- `string AudioSetId = "icicle.audio"`
- `string StepSystemId = "icicle.audio.step"`: The System of `CoreSchedules.PostUpdate` that moves every `AudioSource` on: a `PlaySound` sent before it is heard in the same Step.
- `SystemSetDefinition AudioSet`
- `SystemDefinition StepSystem`
- `PluginDefinition Instance`: Plays every `AudioSource` and `PlaySound`; a Project turns it on with `[plugins."icicle.audio"]` in `project.icicle`.

## AudioRuntime

`class AudioRuntime : IDisposable, IResource<AudioRuntime>`

Decides which clips and voices the `IHostAudio` has, and works out what each voice sounds like to the ears.

Used in: TidalStation.

- `AudioRuntime(IHostAudio? backend = null)`
- `IHostAudio Backend`
- `ISoundObstacles? Obstacles`: Asked for each Spatial voice in every Step; without any, only the walls of Volumes muffle.
- `int VoiceIdForEntity(Entity entity)`: Allocates or returns the backend voice id associated with `entity`.
- `TransientPlayResult PlayTransient(in TransientPlayOptions options)`: Starts a sound without an Entity: at once when its clip is loaded, and otherwise in the Step that finds it loaded.
- `int StopMatching(World world, in AudioStopFilter filter)`: Stops Entity AudioSources and/or transient voices matching `filter` (Entity 0 never matches transients).
- `AudioBackendState ResumeBackend()`: Resumes the underlying Host audio backend and returns its current state.
- `void PauseEntityVoice(Entity entity)`: Stops the backend voice for `entity` immediately when paused via Inspection Protocol.
- `AudioStatusResult Status(World world, AssetStore store, in AudioMixer mixer)`: Produces the deterministic `audio.status` snapshot for Inspection Protocol clients.
- `void Dispose()`

## AudioSource

`struct AudioSource`

Plays one audio clip, either the same everywhere or from the position of its Entity.

Used in: TidalStation.

- `AssetHandle Clip`: The audio clip to play. Without one nothing plays.
- `AudioBus Bus`: The bus whose gain in `AudioMixer` and `AudioVolume` applies to this source.
- `AudioPlayState State`: Set Playing to start the sound, and Paused or Stopped to silence it. The engine sets Stopped at the end of a clip that does not loop.
- `float Time`: Position in the clip. The engine advances it while the source plays and sets it to 0 when it stops; write it while the source plays to move the sound there.
- `float Gain`: Loudness factor, multiplied by the gain of the bus: 0 is silent, 1 leaves the clip as it is.
- `float Pitch`: Playback rate: 2 plays twice as fast and an octave higher, 0.5 half as fast and an octave lower.
- `AudioSourceFlags Flags`: `AudioSourceFlags.Loop` starts over at the end, `AudioSourceFlags.Spatial` is heard from the position of the Entity, `AudioSourceFlags.Autoplay` starts by itself, and `AudioSourceFlags.Muted` goes on in silence.
- `float RefDistance`: Up to this distance from the listener a Spatial source is at full gain; beyond it, the source fades by Rolloff.
- `float MaxDistance`: From this distance on a Spatial source is silent.
- `float Rolloff`: How fast a Spatial source fades beyond RefDistance: at 1 it is about half as loud at twice the distance, and 0 keeps full gain up to MaxDistance.
- `float Doppler`: How far movement bends the pitch of a Spatial source, higher as it comes closer and lower as it goes away: 1 as in air, 0 not at all.

## AudioSourceFlags

`enum AudioSourceFlags`

How an `AudioSource` plays; several can be combined.

Used in: TidalStation.

- `None`
- `Loop`: Starts over at the end of the clip, so it never sends AudioFinished.
- `Spatial`: Heard from the position of its Entity: panned, and quieter with distance. Without it the source sounds the same everywhere.
- `Autoplay`: Starts to play when the Component is added, if State is Stopped and Clip is set.
- `Muted`: Silent, but Time advances and the clip ends as usual.

## PlaySound

`struct PlaySound`

Send it to play a sound once: a click, a coin, a hit. With a Position it is heard from there, and without one it is as loud everywhere. Nothing is left to stop. An Entity with an `AudioSource` plays a sound that moves with it, in a loop, or until it is told to stop.

Used in: FirstPerson, LakeLights, PhysicsPile, StarCatch, ThirdPerson.

- `AssetHandle Clip`: The sound.
- `AudioBus Bus`: The bus of the mixer it goes through.
- `float Gain`: How loud: 1 is as recorded.
- `float Pitch`: How fast and how high: 2 is an octave up.
- `bool Spatial`: Whether it is heard from Position: panned, and quieter with distance.
- `Vector3 Position`: Where a Spatial sound is. It stays there.
- `float RefDistance`: Up to this distance from the ears a Spatial sound is at full loudness.
- `float MaxDistance`: From this distance on a Spatial sound is silent.
- `PlaySound(AssetHandle clip)`: The same loudness everywhere.
- `PlaySound(AssetHandle clip, Vector3 position)`: Heard from `position`, where it stays.

## TransientPlayOptions

`record struct TransientPlayOptions : IEquatable<TransientPlayOptions>`

What `AudioRuntime.PlayTransient` plays: a sound without an Entity.

Used in: TidalStation.

- `TransientPlayOptions(AssetStore Store, AudioMixer Mixer, AssetHandle ClipHandle, AudioBus Bus, float Gain, float Pitch, bool Loop, float Offset, Vector3? Position = null, float RefDistance = 1, float MaxDistance = 50)`: What `AudioRuntime.PlayTransient` plays: a sound without an Entity.
- `AssetStore Store`: The Assets of the game, which hold the clip.
- `AudioMixer Mixer`: How loud the groups of sounds are when it starts.
- `AssetHandle ClipHandle`: The clip.
- `AudioBus Bus`: The group it belongs to.
- `float Gain`: How loud it is: 1 as recorded, 0 silent.
- `float Pitch`: How fast it plays, and with that how high: 1 as recorded.
- `bool Loop`: Whether it starts over at its end.
- `float Offset`: Seconds of the clip that are skipped.
- `Vector3? Position`: Where it is heard from, or null for the same loudness everywhere.
- `float RefDistance`: Meters up to which it is at full loudness.
- `float MaxDistance`: Meters from which on it is silent.
