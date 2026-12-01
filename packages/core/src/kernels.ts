import { ecsWasm } from "./ecs-wasm.ts";

/** The functions of native/ecs.cpp over one World's Pages, on one thread. */
export interface Kernels {
  readonly memory: WebAssembly.Memory;
  /** The first byte of this thread's stack for traversals, and how many nodes deep it goes. */
  readonly stack: number;
  readonly depth: number;
  propagate(
    chunk: number,
    archetype: number,
    from: number,
    to: number,
    dirty: number,
    tick: number,
    movedRan: number,
    movedLast: number,
    reparentedRan: number,
    reparentedLast: number,
    stack: number,
    depth: number,
  ): number;
}

const MAX_PAGES = 2 ** 14;
/** Bytes of each thread's own memory: 8 KiB for C++, the rest for traversals. */
export const THREAD_BYTES: number = 2 ** 16;
const CPP_BYTES = 2 ** 13;
/** Where native/ecs.cpp finds its tables, and the first byte after them. */
export const HEADER = 1024;
export const HEAP: number = 2 ** 16;

/** Shared memory for a World's Pages; undefined where there is none. */
export function pageMemory(): WebAssembly.Memory | undefined {
  if (typeof SharedArrayBuffer === "undefined" || typeof WebAssembly === "undefined") return;
  if ((globalThis as { ICICLE_NO_WASM?: boolean }).ICICLE_NO_WASM) return;
  return new WebAssembly.Memory({ initial: 1, maximum: MAX_PAGES, shared: true });
}

let compiled: WebAssembly.Module | undefined;

export function createKernels(memory: WebAssembly.Memory, thread: number): Kernels {
  compiled ??= new WebAssembly.Module(Uint8Array.from(atob(ecsWasm), (c) => c.charCodeAt(0)));
  const { exports } = new WebAssembly.Instance(compiled, { env: { memory } });
  const stackPointer = exports.__stack_pointer as WebAssembly.Global;
  stackPointer.value = thread + CPP_BYTES;
  return {
    memory,
    stack: thread + CPP_BYTES,
    depth: Math.floor((THREAD_BYTES - CPP_BYTES) / 12),
    propagate: exports.propagate as Kernels["propagate"],
  };
}
