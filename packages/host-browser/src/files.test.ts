import {
  type AddressedPlugin,
  type AssetStore,
  AssetsResource,
  createApp,
  NotFoundError,
} from "@icicle-engine/core";
import { expect, onTestFinished, test, vi } from "vitest";
import {
  bakedAssets,
  openAssets,
  projectAssets,
  type WorkerMessageScope,
  workerFiles,
} from "./files.ts";
import type { FileRequest, PageToWorker, WorkerToPage } from "./worker-protocol.ts";

/** Stands in for the Worker's message scope: answers each file-request with `reply`. */
function fakeScope(
  reply: (
    id: number,
    request: FileRequest,
  ) => Omit<Extract<PageToWorker, { kind: "file-reply" }>, "kind">,
): WorkerMessageScope {
  const listeners = new Set<(event: MessageEvent) => void>();
  return {
    addEventListener(_type, listener) {
      listeners.add(listener);
    },
    removeEventListener(_type, listener) {
      listeners.delete(listener);
    },
    postMessage(message: unknown) {
      const msg = message as WorkerToPage;
      if (msg.kind !== "file-request") return;
      queueMicrotask(() => {
        const event = {
          data: { kind: "file-reply", ...reply(msg.id, msg.request) },
        } as MessageEvent;
        for (const listener of listeners) listener(event);
      });
    },
  };
}

test("a move or delete of a missing file rejects with NotFoundError; other failures keep their message", async () => {
  const scope = fakeScope((id, request) =>
    request.op === "remove"
      ? { id, error: "ENOENT: no such file", name: "NotFoundError" }
      : { id, error: "EACCES: permission denied" },
  );
  const files = workerFiles("http://localhost/", scope);
  await expect(files.remove("assets/a.png")).rejects.toBeInstanceOf(NotFoundError);
  const failed = await files.move("assets/a.png", "assets/b.png").catch((e: Error) => e);
  expect(failed).toMatchObject({ name: "Error", message: "EACCES: permission denied" });
});

test("a read asks the dev server for the file itself, whatever its name", async () => {
  const fetched: string[] = [];
  const { fetch } = globalThis;
  onTestFinished(() => void (globalThis.fetch = fetch));
  globalThis.fetch = async (url) => {
    fetched.push(String(url));
    return new Response("text");
  };
  const { read } = workerFiles(
    "http://localhost/game/",
    fakeScope((id) => ({ id })),
  );
  await read("src/game.ts");
  await read("assets/50% off?.png");
  await expect(read("src/../a.ts")).rejects.toThrow(RangeError);
  expect(fetched).toEqual([
    "http://localhost/game/src/game.ts?icicle-file",
    "http://localhost/game/assets/50%25%20off%3F.png?icicle-file",
  ]);
});

test("two workerFiles instances on separate scopes do not share request state or listeners", async () => {
  const seenA: FileRequest[] = [];
  const seenB: FileRequest[] = [];
  const a = workerFiles(
    "http://localhost/",
    fakeScope((id, request) => {
      seenA.push(request);
      return { id, paths: ["a.png"] };
    }),
  );
  const b = workerFiles(
    "http://localhost/",
    fakeScope((id, request) => {
      seenB.push(request);
      return { id, paths: ["b.png"] };
    }),
  );
  const [listA, listB] = await Promise.all([a.list("assets"), b.list("assets")]);
  expect(listA).toEqual(["a.png"]);
  expect(listB).toEqual(["b.png"]);
  expect(seenA).toEqual([{ op: "list", path: "assets" }]);
  expect(seenB).toEqual([{ op: "list", path: "assets" }]);
});

/** The Asset Store of an App with the Asset Source `plugin` adds, on this thread. */
async function storeWith(plugin: AddressedPlugin) {
  const app = createApp({ plugins: [plugin] });
  onTestFinished(() => app.dispose());
  return app.world.resource(AssetsResource) as AssetStore;
}

test("an App takes the Project's Asset Ids from one answer of the dev server, which tells whether it may give files some", async () => {
  vi.stubGlobal("addEventListener", () => {});
  vi.stubGlobal("removeEventListener", () => {});
  onTestFinished(() => void vi.unstubAllGlobals());
  const asked: FileRequest[] = [];
  const scope = fakeScope((id, request) => {
    asked.push(request);
    return {
      id,
      ids: [
        ["assets/m/hero.glb", "hera1aaaaa"],
        ["src/game.ts", "gaama1aaaa"],
      ],
    };
  });
  const root = "http://localhost/ids/";
  expect(await openAssets(root, [".scene", ".note"], false, scope)).toBe(true);
  expect(asked).toEqual([{ op: "ids", authored: [".scene", ".note"] }]);
  const store = await storeWith(projectAssets(root, ["assets", "src"]));
  expect(store.ids.pathOf("hera1aaaaa")).toBe("assets/m/hero.glb");
  expect(store.ids.pathOf("gaama1aaaa")).toBe("src/game.ts");
  expect(asked).toHaveLength(1);

  const readOnly = fakeScope((id) => ({ id, ids: [], readOnly: true }));
  expect(await openAssets("http://localhost/read/", [], false, readOnly)).toBe(false);
});

test("an App of Baked Data takes the Asset Ids of its Asset Manifest and may give none", async () => {
  vi.stubGlobal("fetch", async () =>
    Response.json({
      format: "icicle.assetManifest@1",
      assets: { "assets/m/hero.glb#scene": "00.bin" },
      ids: { "assets/m/hero.glb": "hera1aaaaa" },
    }),
  );
  onTestFinished(() => void vi.unstubAllGlobals());
  const root = "http://localhost/baked-ids/";
  expect(
    await openAssets(
      root,
      [],
      true,
      fakeScope(() => {
        throw new Error("A page of Baked Data asks no dev server.");
      }),
    ),
  ).toBe(false);
  const store = await storeWith(bakedAssets(root, ["assets", "src"]));
  expect(store.ids.pathOf("hera1aaaaa")).toBe("assets/m/hero.glb");
});
