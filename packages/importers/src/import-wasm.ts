import type { Optional } from "@icicle-engine/core";

/** The exports of icicle-import.wasm; sizes and counts are unsigned, pointers are offsets in `memory`. */
export interface ImportWasm {
  readonly memory: WebAssembly.Memory;
  alloc(size: number): number;
  release(pointer: number): void;
  image_decode(bytes: number, length: number): number;
  image_width(): number;
  image_height(): number;
  linear_of_srgb(): number;
  srgb_of_linear(): number;
  mip_chain(
    pixels: number,
    width: number,
    height: number,
    size: number,
    nearest: number,
    srgb: number,
  ): number;
  sdf_bake(
    positions: number,
    positionCount: number,
    indices: number,
    indexCount: number,
    uvs: number,
    uvCount: number,
    resolution: number,
  ): number;
  failed_message(): number;
  failed_value(): number;
}

/** The bytes a URL next to this code names, on every Host. */
export async function readBytes(url: URL): Promise<Uint8Array<ArrayBuffer>> {
  if (url.protocol === "file:") {
    const embedded = (
      globalThis as { Bun?: { embeddedFiles?: readonly (Blob & { name?: string })[] } }
    ).Bun?.embeddedFiles;
    const base = url.pathname.split("/").pop();
    const hit = base && embedded ? embedded.find((f) => f.name === base) : undefined;
    if (hit) return new Uint8Array(await hit.arrayBuffer());
    // biome-ignore lint/correctness/noNodejsModules: only a file: URL gets here, which means Node.
    const { readFile } = await import("node:fs/promises");
    return (await readFile(url)) as Uint8Array<ArrayBuffer>;
  }
  const response = await fetch(url);
  if (!response.ok) throw new Error(`Failed to load ${url.href}: HTTP ${response.status}.`);
  return new Uint8Array(await response.arrayBuffer());
}

/** An instance that grew past this is not kept: its memory never shrinks. */
const keptBytes = 64 * 1024 * 1024;

let compiled: Optional<Promise<WebAssembly.Module>>;
let idle: Optional<ImportWasm>;

async function instance(): Promise<ImportWasm> {
  compiled ??= readBytes(new URL("../wasm/icicle-import.wasm", import.meta.url)).then((bytes) =>
    WebAssembly.compile(bytes),
  );
  try {
    const { exports } = await WebAssembly.instantiate(await compiled, {});
    return exports as unknown as ImportWasm;
  } catch (error) {
    compiled = undefined;
    throw error;
  }
}

/** Why the call that trapped failed. */
function reason(wasm: ImportWasm, trap: unknown): string {
  const at = wasm.failed_message();
  if (!at) return `${trap}`;
  const text = new Uint8Array(wasm.memory.buffer, at);
  const message = new TextDecoder().decode(text.slice(0, text.indexOf(0)));
  return message.replace("%", `${wasm.failed_value() >>> 0}`);
}

/**
 * Runs `use` on an instance no one else uses meanwhile; what it allocates it also releases. A failed
 * call throws `what`, why, and the instance with it.
 */
export async function withImportWasm<T>(what: string, use: (wasm: ImportWasm) => T): Promise<T> {
  const wasm = idle ?? (await instance());
  idle = undefined;
  let result: T;
  try {
    result = use(wasm);
  } catch (error) {
    // A RangeError is JavaScript's own: no view, or no copy of one, that large.
    if (!(error instanceof WebAssembly.RuntimeError) && !(error instanceof RangeError)) throw error;
    throw new Error(`${what}: ${reason(wasm, error)}.`, { cause: error });
  }
  if (wasm.memory.buffer.byteLength <= keptBytes) idle = wasm;
  return result;
}

/** Copies an array in; 0 for none. */
export function copyIn(
  wasm: ImportWasm,
  array: Optional<Uint8Array | Float32Array | Uint32Array>,
): number {
  if (!array) return 0;
  const at = wasm.alloc(array.byteLength) >>> 0;
  const bytes = new Uint8Array(array.buffer, array.byteOffset, array.byteLength);
  new Uint8Array(wasm.memory.buffer, at, array.byteLength).set(bytes);
  return at;
}
