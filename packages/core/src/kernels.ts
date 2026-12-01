import { ecsWasm } from "./ecs-wasm.ts";

/** The functions of native/ecs.cpp over one World's Pages, on one thread. */
export interface Kernels {
  readonly memory: WebAssembly.Memory;
  /** Words of this thread's own for anything, and their address. */
  readonly scratch: Uint32Array;
  readonly scratchAt: number;
  /** The first byte of this thread's stack for traversals, and how many nodes deep it goes. */
  readonly stack: number;
  readonly depth: number;
  /** Places all the pieces; 0 when the stack is too short. */
  place(pieces: number, count: number, runs: number, stack: number, depth: number): number;
  replay(code: number, end: number, tick: number): number;
  learnList(list: number, code: number, count: number, archetype: number): void;
  /** Gives an Archetype another Chunk, its last; its id + 1, or 0 when there is no room for it. */
  addChunk(archetype: number): number;
  /** Takes an Archetype's last Chunk, which is empty. */
  dropChunk(archetype: number): void;
}

/** Words of the Header in native/ecs.cpp. */
export const H: Readonly<
  Record<
    | "locations"
    | "shift"
    | "mask"
    | "chunks"
    | "archetypes"
    | "masks"
    | "firstRoot"
    | "lastRoot"
    | "indices"
    | "freeHead"
    | "freeTail"
    | "free"
    | "freeMask"
    | "rows"
    | "strides"
    | "lists"
    | "transitions"
    | "position"
    | "argument"
    | "listKey"
    | "reals"
    | "realCount"
    | "heap"
    | "pageBytes"
    | "sizes"
    | "chunkLimit"
    | "realBase"
    | "events"
    | "eventCount"
    | "eventRoom"
    | "words",
    number
  >
> = {
  locations: 0,
  shift: 1,
  mask: 2,
  chunks: 3,
  archetypes: 4,
  masks: 5,
  firstRoot: 9,
  lastRoot: 10,
  indices: 11,
  freeHead: 12,
  freeTail: 13,
  free: 14,
  freeMask: 15,
  rows: 16,
  strides: 17,
  lists: 18,
  transitions: 19,
  position: 20,
  argument: 21,
  listKey: 22,
  reals: 23,
  realCount: 24,
  heap: 25,
  pageBytes: 28,
  sizes: 29,
  chunkLimit: 31,
  realBase: 33,
  events: 34,
  eventCount: 35,
  eventRoom: 36,
  words: 64,
};
/** Words of an Archetype in native/ecs.cpp, how many, and of how many there is room for. */
export const A: Readonly<
  Record<"slots" | "version" | "chunks" | "chunkCount" | "bytes" | "childOf" | "tracked", number>
> = { slots: 8, version: 10, chunks: 11, chunkCount: 12, bytes: 15, childOf: 19, tracked: 20 };
export const ARCHETYPE = 32;
export const ARCHETYPES: number = 2 ** 16;
/** Of how many Chunks there is room for. */
export const CHUNKS: number = 2 ** 18;
/** Words of a SpawnList in native/ecs.cpp, and how many of them there are. */
export const LIST = 96;
export const LISTS = 1024;
/** Words of a Transition in native/ecs.cpp, and how many of them there are. */
export const TRANSITION = 8;
export const TRANSITIONS = 4096;
/** What a free index's Location has for an Archetype. */
export const NONE = 0xffffffff;
/** What `replay` returns. */
export const DONE = 0;
export const SLOW = 1;
export const NEED_LIST = 2;
export const NEED_TRANSITION = 3;
export const NEED_LOCATION = 4;
export const NEED_FREE = 5;
export const FULL = 6;
export const EVENTS = 7;
/** Words of an Event in native/ecs.cpp, and how many it may leave before they are taken. */
export const EVENT = 3;
export const EVENT_ROOM = 256;
/** Commands as words: an operation and its count, then how many words it takes. */
export const SPAWN = 1;
export const DESPAWN = 2;
export const INSERT = 3;
export const REMOVE = 4;
export const SPAWN_WITH_OBJECTS = 5;
export const MARK = 6;
export const INSERT_OBJECT = 7;
/** Added to SPAWN and INSERT when a value has temporary Entities in it. */
export const TEMPORARIES = 64;
/** Set on a Component's dense id when its value follows. */
export const HAS: number = 2 ** 31;
/** The generation that marks a temporary Entity. */
export const TEMPORARY = 0xffffffff;

const MAX_PAGES = 2 ** 16;
/** Room for the tables. */
const FIRST_PAGES = 2 ** 8;
/** Bytes of each thread's own memory: 8 KiB for C++, as much for `scratch`, the rest for traversals. */
export const THREAD_BYTES: number = 2 ** 20;
const CPP_BYTES = 2 ** 13;
const SCRATCH = 2 ** 11;
/** Where native/ecs.cpp finds its tables, and the first byte after them. */
export const HEADER: number = 1024;
export const HEAP: number = 2 ** 16;

/**
 * Shared memory for a World's Pages; every thread's views stay as they are when it grows. Pages that
 * are not cross-origin isolated have it too, only not as a SharedArrayBuffer to make or to send.
 */
export function pageMemory(): WebAssembly.Memory {
  // Less where there is no room for as much, such as on a phone or beside many other Worlds.
  for (let maximum = MAX_PAGES; ; maximum /= 2) {
    try {
      return new WebAssembly.Memory({ initial: FIRST_PAGES, maximum, shared: true });
    } catch (cause) {
      if (maximum > 2 * FIRST_PAGES) continue;
      throw new RangeError(
        "There is no room for another World's memory; dispose Apps that are not needed.",
        { cause },
      );
    }
  }
}

let compiled: WebAssembly.Module | undefined;
function compile(): WebAssembly.Module {
  try {
    compiled ??= new WebAssembly.Module(Uint8Array.from(atob(ecsWasm), (c) => c.charCodeAt(0)));
  } catch (cause) {
    throw new Error(
      "The engine's WebAssembly cannot compile here; a Content Security Policy must have 'wasm-unsafe-eval' in its script-src.",
      { cause },
    );
  }
  return compiled;
}

export function createKernels(memory: WebAssembly.Memory, thread: number): Kernels {
  const { exports } = new WebAssembly.Instance(compile(), { env: { memory } });
  const stackPointer = exports.__stack_pointer as WebAssembly.Global;
  stackPointer.value = thread + CPP_BYTES;
  const scratchAt = thread + CPP_BYTES;
  const stack = scratchAt + SCRATCH * 4;
  return {
    memory,
    scratch: new Uint32Array(memory.buffer, scratchAt, SCRATCH),
    scratchAt,
    stack,
    depth: Math.floor((THREAD_BYTES - CPP_BYTES - SCRATCH * 4) / 12),
    place: exports.place as Kernels["place"],
    replay: exports.replay as Kernels["replay"],
    learnList: exports.learnList as Kernels["learnList"],
    addChunk: exports.addChunk as Kernels["addChunk"],
    dropChunk: exports.dropChunk as Kernels["dropChunk"],
  };
}
