import { describe, expect, test } from "vitest";
import { type EmbeddedByteFile, readBundledBytes } from "./bundled-bytes.ts";

const bytesOf = (...values: number[]): Uint8Array<ArrayBuffer> => new Uint8Array(values);

const fakeEmbedded = (name: string, bytes: Uint8Array<ArrayBuffer>): EmbeddedByteFile => ({
  name,
  arrayBuffer: async () =>
    bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength),
});

describe("readBundledBytes", () => {
  test("reads from embeddedFiles directly when file URL is inside /$bunfs/", async () => {
    let diskCalled = false;
    const out = await readBundledBytes(new URL("file:///$bunfs/root/icicle-import.wasm"), {
      embeddedFiles: [fakeEmbedded("icicle-import.wasm", bytesOf(1, 2, 3))],
      readFile: async () => {
        diskCalled = true;
        return bytesOf(9);
      },
    });
    expect(diskCalled).toBe(false);
    expect([...out]).toEqual([1, 2, 3]);
  });

  test("prefers real disk files over colliding embeddedFiles basenames", async () => {
    const out = await readBundledBytes(new URL("file:///tmp/custom/Inter.ttf"), {
      embeddedFiles: [fakeEmbedded("Inter.ttf", bytesOf(9, 9))],
      readFile: async () => bytesOf(4, 5, 6),
    });
    expect([...out]).toEqual([4, 5, 6]);
  });

  test("falls back to embeddedFiles on ENOENT with URI-decoded basename, but propagates other errors", async () => {
    const enoent = Object.assign(new Error("missing"), { code: "ENOENT" });
    const out = await readBundledBytes(new URL("file:///virtual/my%20font.ttf"), {
      embeddedFiles: [fakeEmbedded("my font.ttf", bytesOf(7, 8))],
      readFile: async () => {
        throw enoent;
      },
    });
    expect([...out]).toEqual([7, 8]);

    const eacces = Object.assign(new Error("denied"), { code: "EACCES" });
    await expect(
      readBundledBytes(new URL("file:///secret/my%20font.ttf"), {
        embeddedFiles: [fakeEmbedded("my font.ttf", bytesOf(7, 8))],
        readFile: async () => {
          throw eacces;
        },
      }),
    ).rejects.toThrow("denied");
  });

  test("fetches non-file URLs and reports HTTP status failures", async () => {
    const okOut = await readBundledBytes(new URL("https://example.test/a.wasm"), {
      fetch: (async () => new Response(bytesOf(10, 20), { status: 200 })) as typeof fetch,
    });
    expect([...okOut]).toEqual([10, 20]);

    await expect(
      readBundledBytes(new URL("https://example.test/missing.wasm"), {
        fetch: (async () => new Response("", { status: 404 })) as typeof fetch,
      }),
    ).rejects.toThrow(/HTTP 404/);
  });
});
