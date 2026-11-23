import { expect, test } from "vitest";

test("when an App Worker terminates its Task Pool Worker, the next Step that needs it pauses the App with an error naming the System and the Worker instead of hanging", async () => {
  const worker = new Worker(new URL("./task-pool-page/terminate.ts", import.meta.url), {
    type: "module",
  });
  try {
    const paused = await new Promise((resolve, reject) => {
      worker.addEventListener("message", ({ data }) => resolve(data), { once: true });
      worker.addEventListener("error", (e) => reject(new Error(e.message)), { once: true });
    });
    expect(paused).toEqual({
      paused: true,
      lastError:
        'The Driver paused: a Step failed: System "faults.task" failed: Task Pool Worker 1 died: its thread ended without saying why',
    });
  } finally {
    worker.terminate();
  }
});
