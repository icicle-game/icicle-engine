import { describe, expect, it } from "vitest";
import { loadDesktopNativeAddon } from "./native-addon.ts";
import { createNativeAudio } from "./native-audio.ts";

/** Builds a valid mono 16-bit PCM WAV with a short sine wave. */
function makeWav(sampleRate = 48000, frames = 2400): Uint8Array {
  const dataBytes = frames * 2;
  const buf = new ArrayBuffer(44 + dataBytes);
  const view = new DataView(buf);
  const writeStr = (off: number, s: string) => {
    for (let i = 0; i < s.length; i++) view.setUint8(off + i, s.charCodeAt(i));
  };
  writeStr(0, "RIFF");
  view.setUint32(4, 36 + dataBytes, true);
  writeStr(8, "WAVE");
  writeStr(12, "fmt ");
  view.setUint32(16, 16, true);
  view.setUint16(20, 1, true); // PCM
  view.setUint16(22, 1, true); // mono
  view.setUint32(24, sampleRate, true);
  view.setUint32(28, sampleRate * 2, true);
  view.setUint16(32, 2, true);
  view.setUint16(34, 16, true);
  writeStr(36, "data");
  view.setUint32(40, dataBytes, true);
  for (let i = 0; i < frames; i++) {
    const sample = Math.round(Math.sin((2 * Math.PI * 440 * i) / sampleRate) * 16000);
    view.setInt16(44 + i * 2, sample, true);
  }
  return new Uint8Array(buf);
}

describe("native miniaudio backend", () => {
  it("loads a WAV clip, plays and updates a spatial voice, sets listener, and disposes cleanly", () => {
    const addon = loadDesktopNativeAddon();
    const audio = createNativeAudio(addon, { headlessNull: true });
    expect(audio).toBeDefined();
    if (!audio) return;

    expect(audio.backend).toBe("miniaudio");
    expect(audio.state).toBe("headless");
    expect(audio.sampleRate).toBeGreaterThan(0);

    const wav = makeWav(48000, 1200);
    audio.loadClip(1, wav, "wav");
    audio.setListener({
      position: [0, 1.7, 0],
      forward: [0, 0, -1],
      up: [0, 1, 0],
      gain: 0.9,
    });
    audio.playVoice(10, {
      clipId: 1,
      gain: 0.75,
      pitch: 1.0,
      loop: false,
      offset: 0,
      spatial: true,
      position: [3, 1, -2],
      refDistance: 1,
      maxDistance: 50,
      rolloff: 1,
    });
    audio.updateVoice(10, {
      gain: 0.5,
      pitch: 1.2,
      loop: true,
      spatial: true,
      position: [5, 1, -4],
      refDistance: 1,
      maxDistance: 50,
      rolloff: 1,
    });
    audio.stopVoice(10);
    audio.unloadClip(1);
    audio.dispose();
    expect(audio.state).toBe("closed");
    // Double dispose is a safe no-op.
    audio.dispose();
  });

  it("rejects disabled FLAC input and safely handles WAV files with non-null-terminated BEXT chunks", () => {
    const addon = loadDesktopNativeAddon();
    const handle = addon.audioCreate?.(true) ?? 0n;
    expect(handle).not.toBe(0n);
    try {
      // Minimal valid 44.1 kHz mono 16-bit FLAC stream with 1 silent frame; must be rejected when MA_NO_FLAC is set.
      const flac = new Uint8Array([
        0x66,
        0x4c,
        0x61,
        0x43, // "fLaC"
        0x80,
        0x00,
        0x00,
        0x22, // last metadata block: STREAMINFO (34 bytes)
        0x00,
        0x10,
        0x00,
        0x10,
        0x00,
        0x00,
        0x00,
        0x00,
        0x00,
        0x00,
        0x0a,
        0xc4,
        0x40,
        0xf0,
        0x00,
        0x00,
        0x00,
        0x01,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
      ]);
      expect(addon.audioLoadClip?.(handle, 99, flac)).toBe(false);

      // Crafted WAV with a BEXT chunk whose codingHistory field has no trailing NUL byte.
      const baseWav = makeWav(48000, 128);
      const bextBodySize = 602 + 16; // fixed BEXT header (602 bytes) + 16 non-NUL codingHistory bytes
      const bextChunkSize = 8 + bextBodySize;
      const crafted = new Uint8Array(baseWav.byteLength + bextChunkSize);
      crafted.set(baseWav.subarray(0, 12), 0);
      const view = new DataView(crafted.buffer);
      view.setUint32(4, crafted.byteLength - 8, true);
      // Insert "bext" chunk right after "WAVE".
      crafted.set([0x62, 0x65, 0x78, 0x74], 12);
      view.setUint32(16, bextBodySize, true);
      crafted.fill(0x41, 20, 20 + bextBodySize); // all 'A', zero NUL terminators
      crafted.set(baseWav.subarray(12), 12 + bextChunkSize);
      expect(addon.audioLoadClip?.(handle, 100, crafted)).toBe(true);
      addon.audioUnloadClip?.(handle, 100);
    } finally {
      addon.audioDestroy?.(handle);
    }
  });

  it("polls gamepads without crashing when no controller is attached", () => {
    const addon = loadDesktopNativeAddon();
    expect(addon.pollGamepads).toBeDefined();
    const ids = new Int32Array(4);
    const buttons = new Uint32Array(4);
    const axes = new Float32Array(4 * 6);
    const count = addon.pollGamepads?.(ids, buttons, axes, 4) ?? 0;
    expect(count).toBeGreaterThanOrEqual(0);
    expect(count).toBeLessThanOrEqual(4);
  });
});
