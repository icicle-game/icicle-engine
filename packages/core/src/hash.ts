/** Feeds bytes into a fixed 64-bit non-cryptographic hash (FNV-1a). */
export interface Hasher {
  bytes(bytes: Uint8Array): void;
  /** The hash of every byte fed so far, as 16 hex digits. */
  digest(): string;
}

export function createHasher(): Hasher {
  // The 64-bit state as four 16-bit limbs, low first, so every product stays an exact double.
  let h0 = 0x2325;
  let h1 = 0x8422;
  let h2 = 0x9ce4;
  let h3 = 0xcbf2;
  return {
    bytes(bytes) {
      for (const byte of bytes) {
        h0 ^= byte;
        // Times the prime 2^40 + 0x1b3, modulo 2^64.
        const t0 = h0 * 0x1b3;
        const t1 = h1 * 0x1b3 + (t0 >>> 16);
        const t2 = h2 * 0x1b3 + (h0 << 8) + (t1 >>> 16);
        const t3 = h3 * 0x1b3 + (h1 << 8) + (t2 >>> 16);
        h0 = t0 & 0xffff;
        h1 = t1 & 0xffff;
        h2 = t2 & 0xffff;
        h3 = t3 & 0xffff;
      }
    },
    digest: () => [h3, h2, h1, h0].map((limb) => limb.toString(16).padStart(4, "0")).join(""),
  };
}

/** FNV-1a 64 of the UTF-8 text, as 16 hex digits. */
export function hash64(text: string): string {
  const h = createHasher();
  h.bytes(new TextEncoder().encode(text));
  return h.digest();
}
