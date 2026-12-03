import type { AudioFormat } from "@icicle-engine/core";

export interface AudioClipHeader {
  readonly format: AudioFormat;
  readonly sampleRate: number;
  readonly channels: number;
  readonly duration: number;
  readonly byteLength: number;
}

const ascii = (bytes: Uint8Array, offset: number, length: number): string => {
  let out = "";
  for (let i = 0; i < length; i++) out += String.fromCharCode(bytes[offset + i] ?? 0);
  return out;
};

/** Parses a RIFF WAVE header to determine sample rate, channels and exact duration. */
function parseWav(bytes: Uint8Array): AudioClipHeader {
  if (bytes.byteLength < 44 || ascii(bytes, 0, 4) !== "RIFF" || ascii(bytes, 8, 4) !== "WAVE") {
    throw new Error("Invalid WAV header.");
  }
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  let channels = 0;
  let sampleRate = 0;
  let blockAlign = 0;
  let byteRate = 0;
  let dataSize = -1;
  let offset = 12;
  while (offset + 8 <= bytes.byteLength) {
    const id = ascii(bytes, offset, 4);
    const size = view.getUint32(offset + 4, true);
    const body = offset + 8;
    if (id === "fmt " && size >= 16 && body + 16 <= bytes.byteLength) {
      channels = view.getUint16(body + 2, true);
      sampleRate = view.getUint32(body + 4, true);
      byteRate = view.getUint32(body + 8, true);
      blockAlign = view.getUint16(body + 12, true);
    } else if (id === "data") {
      dataSize = Math.min(size, Math.max(0, bytes.byteLength - body));
      break;
    }
    offset = body + size + (size & 1);
  }
  if (channels <= 0 || sampleRate <= 0 || dataSize < 0) {
    throw new Error("WAV file is missing fmt or data chunk.");
  }
  const denom = blockAlign > 0 ? sampleRate * blockAlign : byteRate;
  const duration = denom > 0 ? dataSize / denom : 0;
  return { format: "wav", sampleRate, channels, duration, byteLength: bytes.byteLength };
}

/** Parses an Ogg Vorbis or Opus container for channels, sample rate and granule-based duration. */
function parseOgg(bytes: Uint8Array): AudioClipHeader {
  if (bytes.byteLength < 36 || ascii(bytes, 0, 4) !== "OggS") {
    throw new Error("Invalid OGG header.");
  }
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const segCount = bytes[26] ?? 0;
  const payload = 27 + segCount;
  if (payload + 16 > bytes.byteLength) throw new Error("Truncated OGG identification header.");
  let channels = 0;
  let sampleRate = 0;
  let preSkip = 0;
  if (ascii(bytes, payload, 8) === "OpusHead" && payload + 19 <= bytes.byteLength) {
    channels = bytes[payload + 9] ?? 0;
    preSkip = view.getUint16(payload + 10, true);
    sampleRate = 48_000;
  } else if (
    bytes[payload] === 1 &&
    ascii(bytes, payload + 1, 6) === "vorbis" &&
    payload + 16 <= bytes.byteLength
  ) {
    channels = bytes[payload + 11] ?? 0;
    sampleRate = view.getUint32(payload + 12, true);
  } else {
    throw new Error("Unsupported OGG stream: expected Vorbis or Opus.");
  }
  if (channels <= 0 || sampleRate <= 0) throw new Error("Invalid OGG audio parameters.");
  // Walk backwards from EOF for the last OggS page with a valid non-negative granule position.
  let granule = 0;
  for (let i = bytes.byteLength - 14; i >= 0; i--) {
    if (
      bytes[i] === 0x4f &&
      bytes[i + 1] === 0x67 &&
      bytes[i + 2] === 0x67 &&
      bytes[i + 3] === 0x53 &&
      bytes[i + 4] === 0
    ) {
      const lo = view.getUint32(i + 6, true);
      const hi = view.getInt32(i + 10, true);
      if (hi >= 0) {
        granule = hi * 4_294_967_296 + lo;
        break;
      }
    }
  }
  const duration = Math.max(0, granule - preSkip) / sampleRate;
  return { format: "ogg", sampleRate, channels, duration, byteLength: bytes.byteLength };
}

const MPEG1_L3_BITRATES = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
const MPEG2_L3_BITRATES = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
const MPEG1_RATES = [44_100, 48_000, 32_000, 0];
const MPEG2_RATES = [22_050, 24_000, 16_000, 0];
const MPEG25_RATES = [11_025, 12_000, 8_000, 0];

/** Parses an MP3 stream (ID3v2 + first MPEG frame + optional Xing/Info VBR header or CBR length). */
function parseMp3(bytes: Uint8Array): AudioClipHeader {
  let offset = 0;
  if (bytes.byteLength >= 10 && ascii(bytes, 0, 3) === "ID3") {
    const tagSize =
      (((bytes[6] ?? 0) & 0x7f) << 21) |
      (((bytes[7] ?? 0) & 0x7f) << 14) |
      (((bytes[8] ?? 0) & 0x7f) << 7) |
      ((bytes[9] ?? 0) & 0x7f);
    offset = 10 + tagSize;
  }
  const limit = Math.min(bytes.byteLength - 4, offset + 4096);
  let headerOffset = -1;
  let version = 0;
  let bitrateKbps = 0;
  let sampleRate = 0;
  let channels = 0;
  for (let i = offset; i <= limit; i++) {
    const b0 = bytes[i] ?? 0;
    const b1 = bytes[i + 1] ?? 0;
    const b2 = bytes[i + 2] ?? 0;
    const b3 = bytes[i + 3] ?? 0;
    if (b0 !== 0xff || (b1 & 0xe0) !== 0xe0) continue;
    const verBits = (b1 >> 3) & 0x03;
    const layerBits = (b1 >> 1) & 0x03;
    const brIdx = (b2 >> 4) & 0x0f;
    const srIdx = (b2 >> 2) & 0x03;
    if (verBits === 1 || layerBits !== 1 || brIdx === 0 || brIdx === 15 || srIdx === 3) continue;
    version = verBits;
    bitrateKbps = (verBits === 3 ? MPEG1_L3_BITRATES[brIdx] : MPEG2_L3_BITRATES[brIdx]) ?? 0;
    sampleRate =
      (verBits === 3
        ? MPEG1_RATES[srIdx]
        : verBits === 2
          ? MPEG2_RATES[srIdx]
          : MPEG25_RATES[srIdx]) ?? 0;
    channels = ((b3 >> 6) & 0x03) === 3 ? 1 : 2;
    headerOffset = i;
    break;
  }
  if (headerOffset < 0 || bitrateKbps <= 0 || sampleRate <= 0) {
    throw new Error("Invalid MP3 frame header.");
  }
  const samplesPerFrame = version === 3 ? 1152 : 576;
  const sideInfo = version === 3 ? (channels === 1 ? 17 : 32) : channels === 1 ? 9 : 17;
  const xingAt = headerOffset + 4 + sideInfo;
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  let duration: number;
  if (
    xingAt + 12 <= bytes.byteLength &&
    (ascii(bytes, xingAt, 4) === "Xing" || ascii(bytes, xingAt, 4) === "Info") &&
    (view.getUint32(xingAt + 4, false) & 1) !== 0
  ) {
    const frames = view.getUint32(xingAt + 8, false);
    duration = (frames * samplesPerFrame) / sampleRate;
  } else {
    let audioEnd = bytes.byteLength;
    if (audioEnd - headerOffset > 128 && ascii(bytes, audioEnd - 128, 3) === "TAG") {
      audioEnd -= 128;
    }
    const audioBytes = Math.max(0, audioEnd - headerOffset);
    duration = (audioBytes * 8) / (bitrateKbps * 1000);
  }
  return { format: "mp3", sampleRate, channels, duration, byteLength: bytes.byteLength };
}

/** Detects format (WAV, OGG Vorbis/Opus, MP3) and parses deterministic header metadata. */
export function parseAudioHeader(bytes: Uint8Array): AudioClipHeader {
  if (bytes.byteLength >= 12 && ascii(bytes, 0, 4) === "RIFF" && ascii(bytes, 8, 4) === "WAVE") {
    return parseWav(bytes);
  }
  if (bytes.byteLength >= 4 && ascii(bytes, 0, 4) === "OggS") {
    return parseOgg(bytes);
  }
  return parseMp3(bytes);
}
