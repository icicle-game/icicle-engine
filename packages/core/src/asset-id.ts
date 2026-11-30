import type { Optional } from "@icicle-engine/types";
import { createHasher } from "./hash.ts";
import { assetIdSuffix } from "./protocol-client.ts";

const ALPHABET = "0123456789abcdefghjkmnpqrstvwxyz";
const LETTERS = ALPHABET.slice(10);
const LENGTH = 10;
const idForm = new RegExp(`^[${LETTERS}](?=.*[0-9])[${ALPHABET}]{${LENGTH - 1}}$`);

/**
 * Whether `text` is an Asset Id: 10 lowercase Crockford base32 characters, a letter first and a
 * digit among the rest. An id has this one spelling, and no file an Asset Kind or Importer claims
 * has a path that is one, as a claimed path has a `.`.
 */
export const isAssetId = (text: string): boolean => text.length === LENGTH && idForm.test(text);

/** A random Asset Id that is not `taken`; `random` fills its argument with random bytes. */
export function newAssetId(
  taken: (id: string) => boolean,
  random: (bytes: Uint8Array<ArrayBuffer>) => Uint8Array = (bytes) =>
    globalThis.crypto.getRandomValues(bytes),
): string {
  for (;;) {
    const bytes = random(new Uint8Array(LENGTH));
    const first = bytes[0] as number;
    // A multiple of the letters, so each is as likely.
    if (first >= LETTERS.length * 11) continue;
    const rest = [...bytes.subarray(1)].map((b) => ALPHABET[b & 31]).join("");
    const id = `${LETTERS[first % LETTERS.length]}${rest}`;
    if (isAssetId(id) && !taken(id)) return id;
  }
}

/** `bytes` with CRLF line ends as LF, when it is text. */
function withLf(bytes: Uint8Array): Uint8Array {
  if (bytes.includes(0) || !bytes.includes(13)) return bytes;
  return bytes.filter((b, i) => !(b === 13 && bytes[i + 1] === 10));
}

/**
 * The Asset Id a file without one gets: the same for the same path, in any letter case, and the
 * same contents, with any line ends, so every checkout gives a file the same id. Not `taken`.
 */
export function derivedAssetId(
  path: string,
  bytes: Uint8Array,
  taken: (id: string) => boolean,
): string {
  const content = createHasher();
  content.bytes(withLf(bytes));
  const seed = `${path.toLowerCase()}\0${content.digest()}`;
  for (let salt = 0; ; salt++) {
    const h = createHasher();
    h.bytes(new TextEncoder().encode(`${seed}\0${salt}`));
    let n = BigInt(`0x${h.digest()}`);
    let id = LETTERS[Number(n % BigInt(LETTERS.length))] as string;
    n /= BigInt(LETTERS.length);
    for (let i = 1; i < LENGTH; i++, n /= 32n) id += ALPHABET[Number(n % 32n)];
    if (isAssetId(id) && !taken(id)) return id;
  }
}

/** The line an Asset Id stands on, the first of its file but for comments and blank lines. */
const idLine =
  /^(﻿?(?:[ \t]*(?:#[^\n]*)?\r?\n)*)[ \t]*id[ \t]*=[ \t]*(?:"([^"\n]*)"|'([^'\n]*)')[ \t]*(?:#[^\r\n]*)?(?=\r?\n|$)/;

/** How many bytes of a file's start its Asset Id is looked for in. */
export const ASSET_ID_HEAD = 4096;

/** Whether the file at `path` may hold an Asset Id in its text: its own, or that of the file it belongs to. */
export const mayHoldAssetId = (path: string): boolean =>
  path.endsWith(assetIdSuffix) || path.toLowerCase().endsWith(".toml");

/** Whether a directory of this name is passed over as Asset Ids are looked for and given. */
export const isPassedOver = (name: string): boolean =>
  name.startsWith(".") || name === "node_modules";

/** The Asset Id at the start of a TOML file's text; undefined without a valid one. */
export function assetIdOf(text: string): Optional<string> {
  const found = idLine.exec(text);
  const id = found?.[2] ?? found?.[3];
  return id !== undefined && isAssetId(id) ? id : undefined;
}

/** The text with its Asset Id's line left blank, so every other line keeps its number. */
export const withoutAssetId = (text: string): string =>
  assetIdOf(text) === undefined ? text : text.replace(idLine, "$1");

/**
 * The text with `id` as its Asset Id: in place of the one it has or of a blank first line, else on
 * a new first line.
 */
export function withAssetId(text: string, id: string): string {
  const line = `id = "${id}"`;
  if (assetIdOf(text) !== undefined) return text.replace(idLine, `$1${line}`);
  const bom = text.startsWith("﻿") ? "﻿" : "";
  const rest = text.slice(bom.length);
  if (/^\r?\n/.test(rest)) return `${bom}${line}${rest}`;
  return `${bom}${line}${/^[^\n]*\r\n/.test(rest) ? "\r\n" : "\n"}${rest}`;
}
