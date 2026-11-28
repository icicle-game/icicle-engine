import type { Nullable, Optional } from "@icicle-engine/types";

/** Modifier bitmask shared across pointer, wheel and keyboard Host Input events. */
export const InputModifier = {
  Shift: 1,
  Control: 2,
  Alt: 4,
  Meta: 8,
} as const;

/** Active IME composition window rectangle in logical window pixels. */
export interface HostImeState {
  readonly rect: readonly [number, number, number, number];
  readonly text?: Optional<string>;
  readonly selection?: Optional<readonly [number, number]>;
}

export type HostFontFamily = "sans" | "mono";
export type HostFontWeight = "normal" | "semibold" | "bold";

/** Single-channel anti-aliased glyph bitmap and baseline metrics provided by a native Host. */
export interface HostRasterizedGlyph {
  readonly width: number;
  readonly height: number;
  readonly advance: number;
  readonly bearingX: number;
  readonly bearingY: number;
  readonly ascent?: Optional<number>;
  readonly descent?: Optional<number>;
  readonly alpha: Uint8Array;
}

/** Optional Host-provided TrueType/OpenType glyph rasterizer (e.g. native FreeType on desktop). */
export type HostGlyphRasterizer = (
  codePoint: number,
  fontSize: number,
  family?: HostFontFamily,
  weight?: HostFontWeight,
) => Optional<HostRasterizedGlyph>;

/** Normalized input event delivered from a Host (browser page bridge, SDL3 desktop or test). */
export type HostInputEvent =
  | {
      readonly kind: "pointer";
      readonly window: string;
      readonly phase: "down" | "move" | "up" | "cancel";
      readonly pointerId: number;
      readonly x: number;
      readonly y: number;
      readonly button: number;
      readonly buttons: number;
      readonly modifiers: number;
    }
  | {
      readonly kind: "wheel";
      readonly window: string;
      readonly x: number;
      readonly y: number;
      readonly dx: number;
      readonly dy: number;
      readonly modifiers: number;
    }
  | {
      readonly kind: "key";
      readonly window: string;
      readonly phase: "down" | "up";
      readonly code: string;
      readonly key: string;
      readonly repeat: boolean;
      readonly modifiers: number;
    }
  | {
      readonly kind: "text";
      readonly window: string;
      readonly text: string;
    }
  | {
      readonly kind: "ime";
      readonly window: string;
      readonly phase: "start" | "update" | "commit" | "cancel";
      readonly text: string;
      readonly cursor?: Optional<number>;
    }
  | {
      readonly kind: "focus";
      readonly window: string;
      readonly focused: boolean;
    };

/**
 * Host input and IME bridge consumed by the App Thread via pull-based draining so worker-hosted
 * and headless deterministic runs stay lock-free and reproducible.
 */
export interface HostInput {
  /** Drains all normalized input events queued since the previous call, in chronological order. */
  drain(): readonly HostInputEvent[];
  /** Activates, repositions or dismisses the Host's OS IME candidate window for `window`. */
  setImeState?(window: string, state: Nullable<HostImeState>): void;
  /** Requests a cursor shape (`default`, `pointer`, `text`, etc.) for `window`. */
  setCursor?(window: string, cursor: string): void;
  /** Reads plain text from the Host clipboard when supported. */
  readClipboard?(): Promise<string>;
  /** Writes plain text to the Host clipboard when supported. */
  writeClipboard?(text: string): Promise<void>;
}

/**
 * Deterministic in-memory `HostInput` queue for tests, replay and headless driving.
 */
export function createHostInputQueue(): HostInput & {
  push(...events: readonly HostInputEvent[]): void;
  readonly imeStates: ReadonlyMap<string, Nullable<HostImeState>>;
  readonly cursors: ReadonlyMap<string, string>;
} {
  const queue: HostInputEvent[] = [];
  const imeStates = new Map<string, Nullable<HostImeState>>();
  const cursors = new Map<string, string>();
  return {
    push(...events) {
      queue.push(...events);
    },
    drain() {
      if (queue.length === 0) return [];
      return queue.splice(0, queue.length);
    },
    setImeState(window, state) {
      imeStates.set(window, state);
    },
    setCursor(window, cursor) {
      cursors.set(window, cursor);
    },
    imeStates,
    cursors,
  };
}
