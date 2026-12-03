import { GamepadButton } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { FakeBridgeWorker, FakeCanvas } from "./fake-page.fixture.ts";
import type { WorkerMessageScope } from "./files.ts";
import { attachCanvasInput, type BrowserGamepadLike } from "./input-bridge.ts";
import type { BridgeWorker } from "./page-bridge.ts";
import { serveStorage, workerStorage } from "./storage-bridge.ts";
import type { PageToWorker, WorkerToPage } from "./worker-protocol.ts";

describe("host-browser gamepad, touch, and localStorage bridge", () => {
  test("polls W3C gamepads into normalized GamepadButton bitmask and trigger axes", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    let active: BrowserGamepadLike | null = {
      index: 0,
      connected: true,
      buttons: Array.from({ length: 17 }, (_, i) => ({
        pressed: i === 0 || i === 12, // A + DpadUp
        value: i === 6 ? 0.4 : i === 7 ? 0.9 : i === 0 ? 1 : 0,
      })),
      axes: [0.5, -0.25, 0, 0],
    };
    const handle = attachCanvasInput(worker, "main", canvas, {
      scheduleFlush: () => {},
      getGamepads: () => [active],
    });

    handle.flush();
    const events1 = worker.sent
      .filter(
        (m): m is Extract<PageToWorker, { kind: "input-events" }> => m.kind === "input-events",
      )
      .flatMap((m) => m.events);
    expect(events1).toHaveLength(1);
    expect(events1[0]).toEqual({
      kind: "gamepad",
      window: "main",
      gamepadId: 0,
      connected: true,
      buttons: GamepadButton.A | GamepadButton.DpadUp,
      axes: [0.5, -0.25, 0, 0, 0.4, 0.9],
    });

    // Disconnecting emits connected: false
    active = null;
    handle.flush();
    const events2 = worker.sent
      .filter(
        (m): m is Extract<PageToWorker, { kind: "input-events" }> => m.kind === "input-events",
      )
      .flatMap((m) => m.events);
    expect(events2[1]).toMatchObject({ kind: "gamepad", gamepadId: 0, connected: false });
    handle.dispose();
  });

  test("continues polling connected gamepads on scheduled frames without mouse or keyboard events", () => {
    const worker = new FakeBridgeWorker();
    const viewListeners = new Map<string, Set<(e: unknown) => void>>();
    const view = {
      addEventListener(type: string, fn: (e: unknown) => void) {
        let set = viewListeners.get(type);
        if (!set) {
          set = new Set();
          viewListeners.set(type, set);
        }
        set.add(fn);
      },
      removeEventListener(type: string, fn: (e: unknown) => void) {
        viewListeners.get(type)?.delete(fn);
      },
    };
    const canvas = Object.assign(new FakeCanvas(), {
      ownerDocument: { defaultView: view },
    });
    const scheduled: (() => void)[] = [];
    let pressedA = false;
    let connected = true;
    const handle = attachCanvasInput(worker, "main", canvas, {
      scheduleFlush: (fn) => {
        scheduled.push(fn);
      },
      getGamepads: () =>
        connected
          ? [
              {
                index: 0,
                connected: true,
                buttons: Array.from({ length: 17 }, (_, i) => ({
                  pressed: i === 0 && pressedA,
                  value: i === 0 && pressedA ? 1 : 0,
                })),
                axes: [0, 0, 0, 0],
              },
            ]
          : [],
    });

    // Browser fires gamepadconnected once; subsequent frames must reschedule automatically.
    for (const fn of viewListeners.get("gamepadconnected") ?? []) fn({});
    expect(scheduled.length).toBe(1);
    scheduled.shift()?.();

    // Next frame: button A pressed with zero DOM mouse/key events.
    expect(scheduled.length).toBe(1);
    pressedA = true;
    scheduled.shift()?.();

    const gamepadEvents = worker.sent
      .filter(
        (m): m is Extract<PageToWorker, { kind: "input-events" }> => m.kind === "input-events",
      )
      .flatMap((m) => m.events)
      .filter((e) => e.kind === "gamepad");
    expect(gamepadEvents).toHaveLength(2);
    expect(gamepadEvents[0]?.buttons).toBe(0);
    expect(gamepadEvents[1]?.buttons).toBe(GamepadButton.A);

    // Once disconnected, polling stops rescheduling.
    connected = false;
    expect(scheduled.length).toBe(1);
    scheduled.shift()?.();
    expect(scheduled.length).toBe(0);
    handle.dispose();
  });

  test("bridges HostStorage between App Worker and page localStorage", async () => {
    const pageListeners = new Set<(e: MessageEvent<WorkerToPage>) => void>();
    const pageWorker: BridgeWorker = {
      postMessage() {},
      addEventListener(type, l) {
        if (type === "message") pageListeners.add(l as (e: MessageEvent<WorkerToPage>) => void);
      },
      removeEventListener(type, l) {
        if (type === "message") pageListeners.delete(l as (e: MessageEvent<WorkerToPage>) => void);
      },
      terminate() {},
    };
    const workerScope: WorkerMessageScope = {
      postMessage(msg, transfer) {
        const ports = (transfer ?? []) as MessagePort[];
        for (const l of pageListeners) {
          l({ data: msg as WorkerToPage, ports } as unknown as MessageEvent<WorkerToPage>);
        }
      },
      addEventListener() {},
      removeEventListener() {},
    };

    const backing = new Map<string, string>();
    const fakeLocalStorage = {
      get length() {
        return backing.size;
      },
      key: (i: number) => [...backing.keys()][i] ?? null,
      getItem: (k: string) => backing.get(k) ?? null,
      setItem: (k: string, v: string) => void backing.set(k, v),
      removeItem: (k: string) => void backing.delete(k),
    };

    const stop = serveStorage(pageWorker, fakeLocalStorage);
    const store = workerStorage(workerScope);
    await store.set("slot:1", '{"hp":99}');
    expect(await store.get("slot:1")).toBe('{"hp":99}');
    expect(await store.keys("slot:")).toEqual(["slot:1"]);
    await store.remove("slot:1");
    expect(await store.get("slot:1")).toBeUndefined();
    stop();
  });
});
