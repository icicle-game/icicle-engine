/** Feeds bytes into a fixed 64-bit non-cryptographic hash (FNV-1a). */
export interface Hasher {
  bytes(bytes: Uint8Array): void;
  /** The hash of every byte fed so far, as 16 hex digits. */
  digest(): string;
}

export function createHasher(): Hasher {
  // The 64-bit state as two int32 halves.
  let high = 0xcbf29ce4 | 0;
  let low = 0x84222325 | 0;
  return {
    bytes(bytes) {
      let hi = high;
      let lo = low;
      for (let i = 0; i < bytes.length; i++) {
        lo ^= bytes[i] as number;
        // Times the prime 2^40 + 0x1b3, modulo 2^64; the low half by 16 bits, for its carry into the high one.
        const t0 = (lo & 0xffff) * 0x1b3;
        const t1 = (lo >>> 16) * 0x1b3 + (t0 >>> 16);
        hi = (Math.imul(hi, 0x1b3) + (lo << 8) + (t1 >>> 16)) | 0;
        lo = (t1 << 16) | (t0 & 0xffff);
      }
      high = hi;
      low = lo;
    },
    digest: () => [high, low].map((half) => (half >>> 0).toString(16).padStart(8, "0")).join(""),
  };
}

/** FNV-1a 64 of the UTF-8 text, as 16 hex digits. */
export function hash64(text: string): string {
  const h = createHasher();
  h.bytes(new TextEncoder().encode(text));
  return h.digest();
}
