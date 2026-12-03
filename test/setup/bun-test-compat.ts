/**
 * Augments `bun:test` with the small set of Vitest helpers not yet built into Bun
 * (`expect.poll`, `toMatchFileSnapshot`, `vi.waitFor`, `vi.stubGlobal`, `vi.stubEnv`,
 * `vi.advanceTimersByTimeAsync`, `vi.mocked`, `vi.doMock`, `vi.doUnmock`) and bridges
 * `"vitest"` imports for shared fixtures.
 */
import * as bunTest from "bun:test";
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, isAbsolute, resolve } from "node:path";

const realNow = performance.now.bind(performance);
const yieldMacrotask = (): Promise<void> =>
  new Promise((resolve) => {
    const ch = new MessageChannel();
    ch.port1.onmessage = () => {
      ch.port1.close();
      ch.port2.close();
      resolve();
    };
    ch.port2.postMessage(0);
  });
const req = createRequire(import.meta.url);
const stubbedGlobals = new Map<
  string,
  { existed: boolean; descriptor: PropertyDescriptor | undefined }
>();
const stubbedEnvs = new Map<string, string | undefined>();
const originalModules = new Map<string, Record<string, unknown>>();

const viObj = bunTest.vi as Record<string, unknown>;
const expectFn = bunTest.expect as unknown as Record<string, unknown> & typeof bunTest.expect;

const flushMicrotasks = async (rounds = 12): Promise<void> => {
  for (let i = 0; i < rounds; i++) {
    await Promise.resolve();
  }
};

function callerFileDir(): string {
  const err = new Error();
  const lines = (err.stack ?? "").split("\n");
  for (const line of lines) {
    if (line.includes("bun-test-compat") || !line.includes(".test.ts")) continue;
    const m = /\(([^():]+):\d+:\d+\)|at\s+([^():]+):\d+:\d+/.exec(line);
    const file = m?.[1] ?? m?.[2];
    if (file && existsSync(file)) return dirname(file);
  }
  return process.cwd();
}

bunTest.expect.extend({
  toMatchFileSnapshot(received: unknown, filePath: string) {
    const abs = isAbsolute(filePath) ? filePath : resolve(callerFileDir(), filePath);
    const actual = String(received);
    if (!existsSync(abs)) {
      if (process.env.BUN_UPDATE_SNAPSHOTS === "1") {
        mkdirSync(dirname(abs), { recursive: true });
        writeFileSync(abs, actual, "utf8");
        return { pass: true, message: () => "" };
      }
      return {
        pass: false,
        message: () => `Snapshot file does not exist: ${abs}`,
      };
    }
    const expected = readFileSync(abs, "utf8");
    if (actual === expected) {
      return { pass: true, message: () => "" };
    }
    return {
      pass: false,
      message: () =>
        `Expected value to match file snapshot ${abs} (actual length ${actual.length}, expected ${expected.length})`,
    };
  },
});

if (typeof expectFn.poll !== "function") {
  expectFn.poll = (
    fn: () => unknown,
    options?: { timeout?: number; interval?: number; message?: string },
  ) => {
    const timeout = options?.timeout ?? 5000;
    const makeProxy = (negated: boolean): unknown =>
      new Proxy(
        {},
        {
          get(_target, prop) {
            if (prop === "not") return makeProxy(!negated);
            if (prop === "then") return undefined;
            return async (...args: unknown[]) => {
              const deadline = realNow() + timeout;
              let lastErr: unknown;
              while (true) {
                try {
                  const val = await fn();
                  const matcherTarget = negated
                    ? (bunTest.expect(val).not as unknown as Record<
                        string | symbol,
                        (...a: unknown[]) => unknown
                      >)
                    : (bunTest.expect(val) as unknown as Record<
                        string | symbol,
                        (...a: unknown[]) => unknown
                      >);
                  const matcher = matcherTarget[prop];
                  if (typeof matcher !== "function") {
                    throw new Error(`expect.poll: unknown matcher ${String(prop)}`);
                  }
                  await matcher.apply(matcherTarget, args);
                  return;
                } catch (err) {
                  lastErr = err;
                  if (realNow() >= deadline) throw lastErr;
                  await yieldMacrotask();
                }
              }
            };
          },
        },
      );
    return makeProxy(false);
  };
}

if (typeof viObj.waitFor !== "function") {
  viObj.waitFor = async <T>(
    callback: () => T | Promise<T>,
    options: number | { timeout?: number; interval?: number } = {},
  ): Promise<T> => {
    const timeout = typeof options === "number" ? options : (options.timeout ?? 5000);
    const deadline = realNow() + timeout;
    let lastError: unknown;
    while (true) {
      try {
        return await callback();
      } catch (err) {
        lastError = err;
        if (realNow() >= deadline) throw lastError;
        await yieldMacrotask();
      }
    }
  };
}

if (typeof viObj.stubGlobal !== "function") {
  viObj.stubGlobal = (name: string, value: unknown) => {
    if (!stubbedGlobals.has(name)) {
      const descriptor = Object.getOwnPropertyDescriptor(globalThis, name);
      stubbedGlobals.set(name, { existed: descriptor !== undefined, descriptor });
    }
    Object.defineProperty(globalThis, name, {
      value,
      configurable: true,
      writable: true,
      enumerable: true,
    });
    return viObj;
  };
}

if (typeof viObj.unstubAllGlobals !== "function") {
  viObj.unstubAllGlobals = () => {
    for (const [name, saved] of stubbedGlobals) {
      if (saved.existed && saved.descriptor) {
        Object.defineProperty(globalThis, name, saved.descriptor);
      } else {
        delete (globalThis as Record<string, unknown>)[name];
      }
    }
    stubbedGlobals.clear();
    return viObj;
  };
}

if (typeof viObj.stubEnv !== "function") {
  viObj.stubEnv = (name: string, value: string | undefined) => {
    if (!stubbedEnvs.has(name)) {
      stubbedEnvs.set(name, process.env[name]);
    }
    if (value === undefined) {
      delete process.env[name];
    } else {
      process.env[name] = value;
    }
    return viObj;
  };
}

if (typeof viObj.unstubAllEnvs !== "function") {
  viObj.unstubAllEnvs = () => {
    for (const [name, prev] of stubbedEnvs) {
      if (prev === undefined) {
        delete process.env[name];
      } else {
        process.env[name] = prev;
      }
    }
    stubbedEnvs.clear();
    return viObj;
  };
}

if (typeof viObj.advanceTimersByTimeAsync !== "function") {
  viObj.advanceTimersByTimeAsync = async (ms: number) => {
    const step = Math.max(1, Math.min(50, ms));
    let remaining = ms;
    await flushMicrotasks();
    while (remaining > 0) {
      const chunk = Math.min(step, remaining);
      (bunTest.vi as { advanceTimersByTime: (t: number) => void }).advanceTimersByTime(chunk);
      remaining -= chunk;
      await flushMicrotasks();
    }
    if (ms === 0) {
      (bunTest.vi as { advanceTimersByTime: (t: number) => void }).advanceTimersByTime(0);
      await flushMicrotasks();
    }
  };
}

if (typeof viObj.mocked !== "function") {
  viObj.mocked = <T>(item: T): T => item;
}

if (typeof viObj.doMock !== "function") {
  viObj.doMock = (specifier: string, factory: () => Record<string, unknown>) => {
    if (!originalModules.has(specifier)) {
      try {
        originalModules.set(specifier, { ...req(specifier) });
      } catch {
        // Leave uncached if ESM-only.
      }
    }
    (bunTest.mock as { module: (id: string, fn: () => unknown) => void }).module(
      specifier,
      factory,
    );
  };
}

if (typeof viObj.doUnmock !== "function") {
  viObj.doUnmock = (specifier: string) => {
    const saved = originalModules.get(specifier);
    if (saved) {
      (bunTest.mock as { module: (id: string, fn: () => unknown) => void }).module(
        specifier,
        () => ({ ...saved }),
      );
      originalModules.delete(specifier);
    }
  };
}

// Bridge `import ... from "vitest"` to `bun:test` for shared fixtures during bun test runs.
if (typeof Bun !== "undefined" && typeof Bun.plugin === "function") {
  const compatExports = { ...bunTest, expect: expectFn, vi: viObj };
  Bun.plugin({
    name: "icicle-bun-vitest-compat",
    setup(build) {
      build.module("vitest", () => ({
        exports: compatExports,
        loader: "object",
      }));
    },
  });
}
