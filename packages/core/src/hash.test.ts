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
