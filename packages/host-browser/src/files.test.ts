import { NotFoundError } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { type WorkerMessageScope, workerFiles } from "./files.ts";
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
