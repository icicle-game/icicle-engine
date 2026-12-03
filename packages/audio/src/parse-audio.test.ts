import { expect, test } from "vitest";
import { parseAudioHeader } from "./parse-audio.ts";

/** Builds a valid minimal 16-bit PCM WAV buffer of `frames` samples. */
export function makeWav(sampleRate: number, channels: number, frames: number): Uint8Array {
  const bytesPerSample = 2;
  const blockAlign = channels * bytesPerSample;
  const dataSize = frames * blockAlign;
  const buf = new ArrayBuffer(44 + dataSize);
  const view = new DataView(buf);
  const bytes = new Uint8Array(buf);
  const putStr = (at: number, s: string) => {
    for (let i = 0; i < s.length; i++) bytes[at + i] = s.charCodeAt(i);
  };
  putStr(0, "RIFF");
  view.setUint32(4, 36 + dataSize, true);
  putStr(8, "WAVE");
  putStr(12, "fmt ");
  view.setUint32(16, 16, true);
  view.setUint16(20, 1, true);
  view.setUint16(22, channels, true);
  view.setUint32(24, sampleRate, true);
  view.setUint32(28, sampleRate * blockAlign, true);
  view.setUint16(32, blockAlign, true);
  view.setUint16(34, 16, true);
  putStr(36, "data");
  view.setUint32(40, dataSize, true);
  return bytes;
}

/** Builds a minimal Ogg Opus container with a final page granule position. */
function makeOggOpus(channels: number, preSkip: number, totalGranule: number): Uint8Array {
  const page1 = new Uint8Array(27 + 1 + 19);
  const v1 = new DataView(page1.buffer);
  page1.set([0x4f, 0x67, 0x67, 0x53, 0, 2], 0);
  page1[26] = 1;
  page1[27] = 19;
  const opus = [0x4f, 0x70, 0x75, 0x73, 0x48, 0x65, 0x61, 0x64];
  page1.set(opus, 28);
  page1[28 + 8] = 1;
  page1[28 + 9] = channels;
  v1.setUint16(28 + 10, preSkip, true);

  const page2 = new Uint8Array(27 + 1 + 4);
  const v2 = new DataView(page2.buffer);
  page2.set([0x4f, 0x67, 0x67, 0x53, 0, 4], 0);
  v2.setUint32(6, totalGranule >>> 0, true);
  v2.setInt32(10, Math.floor(totalGranule / 4_294_967_296), true);
  page2[26] = 1;
  page2[27] = 4;

  const combined = new Uint8Array(page1.length + page2.length);
  combined.set(page1, 0);
  combined.set(page2, page1.length);
  return combined;
}

/** Builds a minimal CBR MPEG-1 Layer III (128 kbps, 44.1 kHz stereo) stream. */
function makeMp3Cbr(audioBytes: number): Uint8Array {
  const buf = new Uint8Array(audioBytes);
  // Sync 0xFFE + MPEG1 (3) + Layer3 (1) + no CRC (1) => 0xFF 0xFB
  // Bitrate idx 9 (128 kbps) + SR idx 0 (44100 Hz) => 0x90
  // Stereo (0) => 0x00
  buf[0] = 0xff;
  buf[1] = 0xfb;
  buf[2] = 0x90;
  buf[3] = 0x00;
  return buf;
}

test("parseAudioHeader parses WAV, OGG Opus and MP3 CBR metadata deterministically", () => {
  const wav = parseAudioHeader(makeWav(48_000, 2, 24_000));
  expect(wav).toMatchObject({ format: "wav", sampleRate: 48_000, channels: 2 });
  expect(wav.duration).toBeCloseTo(0.5, 6);

  const ogg = parseAudioHeader(makeOggOpus(2, 312, 48_312));
  expect(ogg).toMatchObject({ format: "ogg", sampleRate: 48_000, channels: 2 });
  expect(ogg.duration).toBeCloseTo(1.0, 6);

  const mp3 = parseAudioHeader(makeMp3Cbr(16_000));
  expect(mp3).toMatchObject({ format: "mp3", sampleRate: 44_100, channels: 2 });
  expect(mp3.duration).toBeCloseTo(1.0, 6);
});

test("parseAudioHeader rejects malformed audio bytes", () => {
  expect(() => parseAudioHeader(new Uint8Array([1, 2, 3, 4]))).toThrow();
  expect(() => parseAudioHeader(new TextEncoder().encode("RIFF0000WAVEbad"))).toThrow();
});
