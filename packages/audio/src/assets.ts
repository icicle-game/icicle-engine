import {
  type AudioFormat,
  type DefinedAssetKind,
  type DefinedImporter,
  defineAssetKind,
  defineImporter,
  schema,
} from "@icicle-engine/core";
import { parseAudioHeader } from "./parse-audio.ts";

/** Decoded audio asset metadata paired with its raw container bytes for Host decoding. */
export interface AudioClip {
  readonly format: AudioFormat;
  readonly sampleRate: number;
  readonly channels: number;
  readonly duration: number;
  readonly byteLength: number;
  readonly bytes: Uint8Array;
}

export function parseAudioClip(bytes: Uint8Array): AudioClip {
  const header = parseAudioHeader(bytes);
  return { ...header, bytes };
}

export const AudioAssetKind: DefinedAssetKind<AudioClip> = defineAssetKind<AudioClip>({
  id: "icicle.audio",
  look: { label: "Audio", icon: "audio", hue: "audio" },
  decode: (bytes) => parseAudioClip(bytes),
  describe: ({ format, sampleRate, channels, duration, byteLength }) => ({
    format,
    sampleRate,
    channels,
    duration,
    byteLength,
  }),
});

/** Validates binary audio source files and stores Asset Ids in `.import` sidecars. */
export const audioImporter: DefinedImporter = defineImporter({
  id: "icicle.audio",
  version: 1,
  extensions: [".wav", ".ogg", ".mp3"],
  produces: ["icicle.audio"],
  settings: schema.object({}),
  defaults: {},
  async import(ctx) {
    const bytes = await ctx.read(ctx.path);
    parseAudioHeader(bytes);
    return { "": bytes };
  },
});
