import { expect, test } from "vitest";
import { createHasher, hash64 } from "./hash.ts";

test("hash64 is FNV-1a 64 over UTF-8", () => {
  expect(hash64("")).toBe("cbf29ce484222325");
  expect(hash64("a")).toBe("af63dc4c8601ec8c");
  expect(hash64("foobar")).toBe("85944171f73967e8");
});

test("a Hasher fed bytes in pieces gives the hash of all of them", () => {
  const h = createHasher();
  h.bytes(new TextEncoder().encode("foo"));
  h.bytes(new TextEncoder().encode("bar"));
  expect(h.digest()).toBe("85944171f73967e8");
});

test("the hash of any bytes is what 64-bit arithmetic gives", () => {
  let seed = 1;
  const bytes = Uint8Array.from({ length: 5000 }, () => {
    seed = (Math.imul(seed, 1103515245) + 12345) >>> 0;
    return seed >>> 24;
  });
  let expected = 0xcbf29ce484222325n;
  for (const byte of bytes)
    expected = BigInt.asUintN(64, (expected ^ BigInt(byte)) * 0x100000001b3n);
  const h = createHasher();
  h.bytes(bytes.subarray(0, 1234));
  h.bytes(new Uint8Array());
  h.bytes(bytes.subarray(1234));
  expect(h.digest()).toBe(expected.toString(16).padStart(16, "0"));
});
