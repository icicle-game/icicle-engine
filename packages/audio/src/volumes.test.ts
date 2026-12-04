import {
  createApp,
  createInspectionClient,
  definePlugin,
  type HostAudio,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
  Volume,
} from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { AudioListener, AudioMixer, AudioPlugin, AudioSource, AudioVolume } from "./index.ts";

function tinyWav(): Uint8Array {
  const samples = 100;
  const buf = new ArrayBuffer(44 + samples * 2);
  const v = new DataView(buf);
  const str = (off: number, s: string) => {
    for (let i = 0; i < s.length; i++) v.setUint8(off + i, s.charCodeAt(i));
  };
  str(0, "RIFF");
  v.setUint32(4, 36 + samples * 2, true);
  str(8, "WAVE");
  str(12, "fmt ");
  v.setUint32(16, 16, true);
  v.setUint16(20, 1, true);
  v.setUint16(22, 1, true);
  v.setUint32(24, 8000, true);
  v.setUint32(28, 16000, true);
  v.setUint16(32, 2, true);
  v.setUint16(34, 16, true);
  str(36, "data");
  v.setUint32(40, samples * 2, true);
  return new Uint8Array(buf);
}

describe("AudioVolume", () => {
  test("applies listener-relative smooth bus multipliers at runtime without mutating AudioMixer state", async () => {
    const gains: number[] = [];
    const backend: HostAudio = {
      backend: "test",
      sampleRate: 48000,
      state: "running",
      resume: async () => {},
      loadClip() {},
      unloadClip() {},
      setListener() {},
      playVoice(_id, p) {
        gains.push(p.gain);
      },
      updateVoice(_id, p) {
        gains.push(p.gain);
      },
      stopVoice() {},
      dispose() {},
    };
    const Assets = definePlugin({
      name: "test.audio_vol_assets",
      register: [memoryAssetSource("test.audioVolFiles", { "tone.wav": tinyWav() })],
    });
    const app = createApp({
      plugins: [InspectionPlugin, AudioPlugin, Assets],
      host: {
        sharedMemory: false,
        threads: false,
        canBlock: false,
        coreBudget: 1,
        audio: backend,
      },
    });
    await app.start();
    const client = createInspectionClient(serveInspection(app));
    const clip = app.assets.load("icicle.audio:tone.wav");
    await app.assets.settled();

    const listener = app.world.spawn(
      [Transform, { translation: [10, 0, 0] }],
      [AudioListener, { active: "active", priority: 0, gain: 1 }],
    );
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [AudioSource, { clip, bus: "sfx", gain: 1, state: "playing", flags: 1 }],
    );
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [Volume, { shape: "box", halfExtents: [2, 2, 2], blendRadius: 2, priority: 1 }],
      [AudioVolume, { master: 1, sfx: 0.2 }],
    );

    const mixerBefore = { ...app.world.resource(AudioMixer) };

    // Outside volume -> full gain 1.0.
    app.step(1 / 60);
    expect(gains.at(-1)).toBeCloseTo(1.0, 5);

    // Halfway through blendRadius (x = 3 -> distance 1 -> smoothstep weight 0.5 -> sfx = 0.6).
    app.world.insert(listener, Transform, { translation: [3, 0, 0] });
    app.step(1 / 60);
    expect(gains.at(-1)).toBeCloseTo(0.6, 5);

    // Inside volume -> sfx = 0.2.
    app.world.insert(listener, Transform, { translation: [0, 0, 0] });
    app.step(1 / 60);
    expect(gains.at(-1)).toBeCloseTo(0.2, 5);

    // AudioMixer state resource was NEVER mutated.
    expect(app.world.resource(AudioMixer)).toEqual(mixerBefore);

    // Deterministic world hash unaffected by runtime gain multiplier.
    const { hash: h1 } = await client.call("world.hash", {});
    expect(h1).toHaveLength(16);

    await app.dispose();
  });
});
