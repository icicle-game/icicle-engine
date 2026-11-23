import {
  createInspectionClient,
  type HostExecutor,
  type IcicleError,
} from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";

test("host.create_app builds Apps of the same Scene on single, parallel and a third-party Executor; 30 frames step them to the same World Hash", async () => {
  await openProject({ root: "/test/swarm-project/" });
  const host = createInspectionClient(connect());
  const scene = "assets/start.scene.json";
  const stepped = async (appId: string, executor: HostExecutor) => {
    const params = { appId, mode: "play", scene, paused: true, executor } as const;
    const created = await host.call("host.create_app", params);
    const client = createInspectionClient(connect(appId));
    expect((await client.call("app.info")).executor).toBe(created.executor);
    const { worldHash } = await client.call("app.step", { frames: 30, hash: true });
    if (executor === "parallel") {
      const profile = await client.call("perf.profile");
      const schedule = profile.schedules.find((s) => s.schedule === "icicle.fixedUpdate");
      const spans = profile.spans.filter((s) => s.schedule === "icicle.fixedUpdate");
      const task = spans.find((s) => typeof s.thread === "number");
      const first = profile.spans.find(
        (s) => s.system === "icicle.applyAssetLoads" && s.thread === "app",
      );
      expect(task).toBeDefined();
      expect(first).toBeDefined();
      expect(task?.startMs).toBeGreaterThanOrEqual(first?.endMs as number);
      expect(task?.endMs).toBeGreaterThanOrEqual(task?.startMs as number);
      expect(schedule?.criticalPathMs).toBeLessThanOrEqual((schedule?.wallMs ?? 0) + 0.1);
    }
    return { executor: created.executor, worldHash };
  };
  const single = await stepped("single", "single");
  expect(single.executor).toBe("single");
  expect(await stepped("parallel", "parallel")).toEqual({ ...single, executor: "parallel" });
  // The address's module is a Project path.
  const module = "../../packages/cli/src/test/executor-reversed.ts";
  const reversed = await stepped("reversed", { module, export: "Executor" });
  expect(reversed).toEqual({ ...single, executor: "test.reversed" });
});

test("host.create_app with an Executor address it cannot import fails with the address and why", async () => {
  await openProject({ root: "/test/swarm-project/" });
  const host = createInspectionClient(connect());
  const module = new URL("/test/swarm-project/no-such-executor.ts", location.href).href;
  const executor = { module: "no-such-executor.ts", export: "Executor" };
  const error = await host
    .call("host.create_app", { appId: "unexecuted", mode: "play", executor })
    .catch((e: IcicleError) => e);
  expect(error).toMatchObject({ kind: "icicle.method_failed" });
  expect((error as IcicleError).message).toBe(
    `Method "host.create_app" failed: executor/bad-address Cannot import the Executor "${module}#Executor": Failed to fetch dynamically imported module: ${module}. Export an ExecutorFactory, a function (ctx) => Executor, from the module under that name.`,
  );
});
