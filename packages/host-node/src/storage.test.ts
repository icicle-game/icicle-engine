import { mkdtemp } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { describe, expect, test } from "vitest";
import { createNodeStorage, defaultStorageDir } from "./storage.ts";

describe("createNodeStorage", () => {
  test("persists, reads, lists, and deletes keys atomically on disk", async () => {
    const dir = await mkdtemp(join(tmpdir(), "icicle-storage-"));
    const store = createNodeStorage({ dir });
    expect(store.backend).toBe("node-fs");
    expect(await store.get("missing")).toBeUndefined();
    expect(await store.keys()).toEqual([]);

    await store.set("game:slot/1", JSON.stringify({ level: 3 }));
    await store.set("game:slot/2", JSON.stringify({ level: 7 }));
    await store.set("other:key", "hi");

    expect(await store.get("game:slot/1")).toBe('{"level":3}');
    expect(await store.keys("game:")).toEqual(["game:slot/1", "game:slot/2"]);

    await store.remove("game:slot/1");
    expect(await store.get("game:slot/1")).toBeUndefined();
    expect(await store.keys("game:")).toEqual(["game:slot/2"]);
  });

  test("defaultStorageDir resolves platform user-data paths from injected env/platform/home", () => {
    expect(defaultStorageDir("my game", { XDG_DATA_HOME: "/xdg" }, "linux", "/home/u")).toBe(
      join("/xdg", "icicle", "my_game"),
    );
    expect(defaultStorageDir("my.game", {}, "linux", "/home/u")).toBe(
      join("/home/u", ".local", "share", "icicle", "my.game"),
    );
    expect(defaultStorageDir("my-game", {}, "darwin", "/Users/u")).toBe(
      join("/Users/u", "Library", "Application Support", "icicle", "my-game"),
    );
    expect(defaultStorageDir("my-game", { APPDATA: "C:\\Roaming" }, "win32", "C:\\Users\\u")).toBe(
      join("C:\\Roaming", "icicle", "my-game"),
    );
  });
});
