import { NotFoundError } from "@icicle-engine/core";
import { afterEach, expect, test, vi } from "vitest";
import { workerFiles } from "./files.ts";

afterEach(() => void vi.unstubAllGlobals());

/** Stands in for the page: answers each file request with `reply`. */
function page(reply: (request: { id: number; op: string }) => object) {
  const listeners: ((event: { data: unknown }) => void)[] = [];
  vi.stubGlobal("addEventListener", (_: string, l: (typeof listeners)[number]) =>
    listeners.push(l),
  );
  vi.stubGlobal("postMessage", ({ fileRequest }: { fileRequest: { id: number; op: string } }) =>
    queueMicrotask(() => {
      for (const l of listeners) l({ data: { fileReply: reply(fileRequest) } });
    }),
  );
}

test("a move or delete of a missing file rejects with NotFoundError; other failures keep their message", async () => {
  page(({ id, op }) =>
    op === "remove"
      ? { id, error: "ENOENT: no such file", name: "NotFoundError" }
      : { id, error: "EACCES: permission denied" },
  );
  const files = workerFiles("http://localhost/");
  await expect(files.remove("assets/a.png")).rejects.toBeInstanceOf(NotFoundError);
  const failed = await files.move("assets/a.png", "assets/b.png").catch((e: Error) => e);
  expect(failed).toMatchObject({ name: "Error", message: "EACCES: permission denied" });
});
