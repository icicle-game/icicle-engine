import type { Nullable as TypesNullable, Optional as TypesOptional } from "@icicle-engine/types";
import { afterEach, expect, expectTypeOf, test, vi } from "vitest";
import type { Nullable as CoreNullable, Optional as CoreOptional } from "./index.ts";
import {
  createInspectionClient,
  IcicleError,
  type Nullable,
  type Optional,
} from "./protocol-client.ts";

afterEach(() => {
  vi.useRealTimers();
});

/** An App that never answers; it records the abort signal of each request. */
function stuck() {
  const signals: (AbortSignal | undefined)[] = [];
  const send = (_: string, signal?: AbortSignal) => {
    signals.push(signal);
    return new Promise<string | undefined>(() => {});
  };
  return { send, signals };
}

test("a call the App does not answer fails with icicle.timeout after the timeout, and its request is aborted", async () => {
  const { send, signals } = stuck();
  const call = createInspectionClient(send, { timeout: 20 }).call("app.info");
  await expect(call).rejects.toThrow(IcicleError);
  await expect(call).rejects.toMatchObject({
    kind: "icicle.timeout",
    message: expect.stringContaining("app.info"),
  });
  expect(signals[0]?.aborted).toBe(true);
});

test("the timeout is 60 s by default", async () => {
  vi.useFakeTimers();
  const call = createInspectionClient(stuck().send).call("app.info");
  const outcome = call.then(
    () => "answered",
    (e: IcicleError) => e.kind,
  );
  await vi.advanceTimersByTimeAsync(59_999);
  expect(await Promise.race([outcome, "pending"])).toBe("pending");
  await vi.advanceTimersByTimeAsync(1);
  expect(await outcome).toBe("icicle.timeout");
});

test("a timeout given by method name lets a long call wait longer than the others", async () => {
  vi.useFakeTimers();
  // An App that answers every call 90 s later.
  const slow = (message: string) =>
    new Promise<string>((answer) => {
      const { id } = JSON.parse(message);
      setTimeout(() => answer(JSON.stringify({ jsonrpc: "2.0", id, result: {} })), 90_000);
    });
  const client = createInspectionClient(slow, {
    timeout: (method) => (method === "render.ready" ? 120_000 : 60_000),
  });
  const ready = client.call("render.ready");
  const info = client.call("app.info").catch((e: IcicleError) => e.kind);
  await vi.advanceTimersByTimeAsync(90_000);
  expect(await ready).toEqual({});
  expect(await info).toBe("icicle.timeout");
});

test("re-exports Optional and Nullable from @icicle-engine/types", () => {
  expectTypeOf<Optional<number>>().toEqualTypeOf<TypesOptional<number>>();
  expectTypeOf<Nullable<string>>().toEqualTypeOf<TypesNullable<string>>();
  expectTypeOf<CoreOptional<number>>().toEqualTypeOf<TypesOptional<number>>();
  expectTypeOf<CoreNullable<string>>().toEqualTypeOf<TypesNullable<string>>();
});
