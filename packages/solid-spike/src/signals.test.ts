import {
  createEffect,
  createMemo,
  createRoot,
  createSignal,
  flush,
  getOwner,
  onCleanup,
  untrack,
} from "solid-js";
import { expect, test } from "vitest";
import { counterState } from "./counter-state.ts";

test("the browser build of solid-js is loaded, not the server one", () => {
  const seen: number[] = [];
  const [n, setN] = createSignal(0);
  const dispose = createRoot((dispose) => {
    createEffect(n, (v) => {
      seen.push(v);
    });
    return dispose;
  });
  flush();
  setN(1);
  flush();
  expect(seen).toEqual([0, 1]);
  dispose();
});

test("a read right after a write sees the old value until the batch flushes", async () => {
  const [n, setN] = createSignal(0);
  setN(1);
  expect(n()).toBe(0);
  flush();
  expect(n()).toBe(1);
  setN(2);
  await Promise.resolve();
  expect(n()).toBe(2);
});

test("an effect runs its apply half after the flush, and only then", () => {
  const log: string[] = [];
  const [n, setN] = createSignal(0);
  const dispose = createRoot((dispose) => {
    createEffect(
      () => n(),
      (v) => {
        log.push(`apply ${v}`);
        return () => log.push(`cleanup ${v}`);
      },
    );
    return dispose;
  });
  expect(log).toEqual([]);
  flush();
  expect(log).toEqual(["apply 0"]);
  setN(1);
  expect(log).toEqual(["apply 0"]);
  flush();
  expect(log).toEqual(["apply 0", "cleanup 0", "apply 1"]);
  dispose();
  expect(log).toEqual(["apply 0", "cleanup 0", "apply 1", "cleanup 1"]);
});

test("a memo outside any owner still derives", () => {
  const [n, setN] = createSignal(1);
  const doubled = createMemo(() => n() * 2);
  expect(doubled()).toBe(2);
  setN(2);
  flush();
  expect(doubled()).toBe(4);
});

test("untrack keeps a read out of the effect's dependencies", () => {
  const [a, setA] = createSignal(0);
  const [b, setB] = createSignal(0);
  let runs = 0;
  const dispose = createRoot((dispose) => {
    createEffect(
      () => [a(), untrack(b)],
      () => {
        runs++;
      },
    );
    return dispose;
  });
  flush();
  setB(1);
  flush();
  expect(runs).toBe(1);
  setA(1);
  flush();
  expect(runs).toBe(2);
  dispose();
});

test("writing a signal inside an owned scope throws in dev, even in a root's body", () => {
  const [, setN] = createSignal(0);
  expect(() => createRoot(() => setN(1))).toThrow(/REACTIVE_WRITE_IN_OWNED_SCOPE/);
  const [, setM] = createSignal(0, { ownedWrite: true });
  expect(() => createRoot(() => setM(1))).not.toThrow();
});

test("a root made inside another owner is disposed with it", () => {
  const log: string[] = [];
  const outer = createRoot((dispose) => {
    createRoot(() => onCleanup(() => log.push("inner")));
    return dispose;
  });
  outer();
  expect(log).toEqual(["inner"]);
  expect(getOwner()).toBeNull();
});

test("an effect's apply half may write a signal", () => {
  const [n, setN] = createSignal(0);
  const [echo, setEcho] = createSignal(-1);
  const dispose = createRoot((dispose) => {
    createEffect(n, (v) => {
      setEcho(v);
    });
    return dispose;
  });
  flush();
  expect(echo()).toBe(0);
  setN(1);
  flush();
  expect(echo()).toBe(1);
  dispose();
});

test("a write after an await is visible once the test awaits a microtask", async () => {
  const [n, setN] = createSignal(0);
  const load = async () => {
    await Promise.resolve();
    setN(1);
  };
  await load();
  expect(n()).toBe(1);
});

test("making an effect in another effect's apply half throws", () => {
  const [build] = createSignal(0);
  let thrown: unknown;
  const dispose = createRoot((dispose) => {
    createEffect(build, {
      effect: () => {
        try {
          createRoot(() => createEffect(build, () => {}));
        } catch (e) {
          thrown = e;
        }
      },
      error: () => {},
    });
    return dispose;
  });
  flush();
  expect(String(thrown)).toContain("PRIMITIVE_IN_EFFECT_CALLBACK");
  dispose();
});

test("effects made in a memo's compute are disposed when it re-runs", () => {
  const log: string[] = [];
  const [build, setBuild] = createSignal(0);
  const [axes] = createSignal("world");
  const dispose = createRoot((dispose) => {
    createMemo(() => {
      const b = build();
      createEffect(axes, () => {
        log.push(`set up ${b}`);
        return () => log.push(`tear down ${b}`);
      });
    });
    return dispose;
  });
  flush();
  setBuild(1);
  flush();
  dispose();
  expect(log).toEqual(["set up 0", "tear down 0", "set up 1", "tear down 1"]);
});

test("a function value needs wrapping, since createSignal(fn) derives and set(fn) updates", () => {
  const [derived] = createSignal(() => "a");
  expect(derived()).toBe("a");
  const [fn, setFn] = createSignal<() => string>(() => () => "a");
  expect(fn()()).toBe("a");
  setFn(() => () => "b");
  flush();
  expect(fn()()).toBe("b");
});

test("long-lived state from a root keeps deriving until disposed", () => {
  const state = counterState();
  state.increment();
  flush();
  expect(state.doubled()).toBe(2);
  state.dispose();
});
