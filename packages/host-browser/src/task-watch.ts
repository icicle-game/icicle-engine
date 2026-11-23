/**
 * Watches the Browser Host's Task Pool Workers. Each holds a Web Lock for as long as its thread
 * lives, and nothing else tells of a thread that ended without saying why (terminated, out of
 * memory). The App Thread is blocked while it waits for its Workers, so this thread, which never
 * blocks, writes the death once the lock is free.
 */
import { type TaskWorkerLifeline, taskWorkerDied } from "@icicle-engine/core";

addEventListener(
  "message",
  ({ data }: MessageEvent<{ lock: string; lifeline: TaskWorkerLifeline; port: MessagePort }>) => {
    void navigator.locks.request(data.lock, () =>
      taskWorkerDied(data.lifeline, "its thread ended without saying why"),
    );
    // Now the App may wait for the Worker.
    data.port.postMessage(null);
  },
);
