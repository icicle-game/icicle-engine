import { createInspectionClient, type HostExecutor } from "@icicle-engine/core/protocol-client";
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
