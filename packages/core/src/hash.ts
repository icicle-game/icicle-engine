const PRIME = 0x100000001b3n;
const MASK = 2n ** 64n - 1n;

/** A fixed 64-bit non-cryptographic hash (FNV-1a over UTF-8) as 16 hex digits. */
export function hash64(text: string): string {
  let h = 0xcbf29ce484222325n;
  for (const byte of new TextEncoder().encode(text)) h = ((h ^ BigInt(byte)) * PRIME) & MASK;
  return h.toString(16).padStart(16, "0");
}
