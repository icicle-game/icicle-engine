import { NotFoundError } from "@icicle-engine/core";
import { expect, test, vi } from "vitest";
import { fetchFile } from "./fetch-file.ts";

// The dev server rewrites a file's `new URL(…, import.meta.url)` to where it serves the file, not a directory's.
const fixtures = new URL(".", new URL("./fixtures/pixel.png", import.meta.url));
const read = (path: string) => fetchFile(new URL(path, fixtures), path);

test("a file the server has is read whole", async () => {
  const bytes = await read("pixel.png");
  expect(String.fromCharCode(...bytes.subarray(1, 4))).toBe("PNG");
  expect(bytes.length).toBe(70);
});

test("a missing file, or an HTML page in its place, fails to read with a NotFoundError; a server error does not", async () => {
  const missing = await read("missing.png").catch((e) => e);
  expect(missing).toBeInstanceOf(NotFoundError);
  expect(missing.message).toMatch('"missing.png" could not be fetched: 404');
  const answer = (response: Response) => vi.spyOn(globalThis, "fetch").mockResolvedValue(response);
  const page = answer(
    new Response("<!doctype html>", { headers: { "content-type": "text/html" } }),
  );
  try {
    const failed = await read("a.png.import.toml").catch((e) => e);
    expect(failed).toBeInstanceOf(NotFoundError);
    expect(failed.message).toBe(
      '"a.png.import.toml" could not be fetched: the server sent an HTML page',
    );
  } finally {
    page.mockRestore();
  }
  const broken = answer(new Response("", { status: 500, statusText: "Internal Server Error" }));
  try {
    const failed = await read("a.png.import.toml").catch((e) => e);
    expect(failed).toMatchObject({
      message: '"a.png.import.toml" could not be fetched: 500 Internal Server Error',
    });
    expect(failed).not.toBeInstanceOf(NotFoundError);
  } finally {
    broken.mockRestore();
  }
});
