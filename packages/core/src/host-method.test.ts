import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { hostMethods, serveHost } from "./host-method.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { createInspectionClient, type HostApp, IcicleError } from "./protocol-client.ts";

const created: HostApp[] = [];
const askedExecutors: unknown[] = [];
const methods = hostMethods({
  apps: () => created,
  project: () => {
    throw new IcicleError("icicle.bad_state", "No Project.");
  },
  createApp: ({ appId, mode, executor }) => {
    askedExecutors.push(executor);
    const app = {
      appId,
      mode,
      role: "game",
      game: "game.ts",
      executor: "single",
      generation: 0,
      instance: appId,
    } as const;
    created.push({ ...app, status: "running" });
    return { ...app, status: "running" };
  },
});

async function appSend() {
  const app = createApp({ plugins: [InspectionPlugin] });
  await app.start();
  return serveInspection(app);
}

test("a client's endpoint answers Host Methods itself and passes every other method to its App", async () => {
  const client = createInspectionClient(serveHost(methods, await appSend()));
  expect(await client.call("host.create_app", { appId: "edit", mode: "edit" })).toMatchObject({
    appId: "edit",
  });
  expect(await client.call("host.apps")).toContainEqual(expect.objectContaining({ appId: "edit" }));
  expect(await client.call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    executor: "single",
    threads: 1,
    frame: expect.any(Number),
    time: expect.any(Number),
  });
});

test("rpc.discover lists the Host Methods among the App's", async () => {
  const client = createInspectionClient(serveHost(methods, await appSend()));
  const names = (await client.call("rpc.discover")).methods.map((m) => m.name);
  expect(names).toEqual(
    expect.arrayContaining(["app.info", "host.apps", "host.create_app", "host.project"]),
  );
  expect(names).toEqual(names.toSorted());
  const apps = (await client.call("rpc.discover")).methods.find((m) => m.name === "host.apps");
  expect(apps).toMatchObject({ "x-icicle-effect": "read", "x-icicle-plugin": "icicle.host" });
});

test("a batch mixing Host Methods and App methods answers each in order", async () => {
  const send = serveHost(methods, await appSend());
  const batch = [
    { jsonrpc: "2.0", id: 1, method: "host.create_app", params: { appId: "b", mode: "play" } },
    { jsonrpc: "2.0", id: 2, method: "app.info" },
    { jsonrpc: "2.0", method: "host.create_app", params: { appId: "c", mode: "play" } },
  ];
  expect(JSON.parse((await send(JSON.stringify(batch))) as string)).toEqual([
    { jsonrpc: "2.0", id: 1, result: expect.objectContaining({ appId: "b" }) },
    {
      jsonrpc: "2.0",
      id: 2,
      result: expect.objectContaining({ mode: "play", executor: "single" }),
    },
  ]);
  expect(created).toContainEqual(expect.objectContaining({ appId: "c" }));
});

test("an endpoint with no App answers only Host Methods", async () => {
  const client = createInspectionClient(serveHost(methods));
  expect((await client.call("rpc.discover")).methods.map((m) => m.name)).toEqual([
    "host.apps",
    "host.create_app",
    "host.project",
  ]);
  await expect(client.call("app.info")).rejects.toMatchObject({
    kind: "icicle.method_not_found",
    hint: expect.stringMatching(/host.create_app/),
  });
});

test("Host Methods check their params, and a read-only endpoint refuses the ones that are not read", async () => {
  const client = createInspectionClient(serveHost(methods, undefined, { readOnly: true }));
  await expect(client.call("host.create_app", { appId: "x", mode: "edit" })).rejects.toMatchObject({
    kind: "icicle.forbidden",
  });
  await expect(
    createInspectionClient(serveHost(methods)).call("host.create_app", {} as never),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "appId" });
  expect(await client.call("host.apps")).toEqual(created);
});

test("host.create_app and host.rebuild_app take an executor: auto, single, parallel or a module and export", async () => {
  const rebuilt: unknown[] = [];
  const client = createInspectionClient(
    serveHost([
      ...methods,
      ...hostMethods({
        apps: () => [],
        project: () => {
          throw new IcicleError("icicle.bad_state", "No Project.");
        },
        rebuildApp: ({ appId, executor }) => {
          rebuilt.push(executor);
          const app = {
            appId,
            mode: "edit",
            role: "game",
            game: "game.ts",
            executor: "single",
          } as const;
          return { ...app, generation: 1, instance: "rebuilt", status: "running" };
        },
      }).filter((m) => m.id === "host.rebuild_app"),
    ]),
  );
  const executor = { module: "src/executor.ts", export: "Executor" };
  await client.call("host.create_app", { appId: "e", mode: "play", executor });
  await client.call("host.create_app", { appId: "s", mode: "play", executor: "parallel" });
  expect(askedExecutors.slice(-2)).toEqual([executor, "parallel"]);
  await client.call("host.rebuild_app", { appId: "e", executor: "auto" });
  await client.call("host.rebuild_app", { appId: "e" });
  expect(rebuilt).toEqual(["auto", undefined]);
  for (const bad of ["fast", { module: "src/executor.ts" }]) {
    await expect(
      client.call("host.create_app", { appId: "x", mode: "play", executor: bad as never }),
    ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "executor" });
    await expect(
      client.call("host.rebuild_app", { appId: "x", executor: bad as never }),
    ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "executor" });
  }
});

test("host.add_window and host.remove_window are control methods taking an appId and a Window id; a read-only endpoint refuses them", async () => {
  const asked: unknown[] = [];
  const windows = hostMethods({
    apps: () => [],
    project: () => {
      throw new IcicleError("icicle.bad_state", "No Project.");
    },
    addWindow: (params) => {
      asked.push(["add", params]);
      return null;
    },
    removeWindow: (params) => {
      asked.push(["remove", params]);
      return null;
    },
  });
  const client = createInspectionClient(serveHost(windows));
  const described = (await client.call("rpc.discover")).methods.filter((m) =>
    m.name.endsWith("_window"),
  );
  expect(described.map((m) => [m.name, m["x-icicle-effect"]])).toEqual([
    ["host.add_window", "control"],
    ["host.remove_window", "control"],
  ]);
  expect(await client.call("host.add_window", { appId: "edit", window: "b" })).toBe(null);
  expect(await client.call("host.remove_window", { appId: "edit", window: "b" })).toBe(null);
  expect(asked).toEqual([
    ["add", { appId: "edit", window: "b" }],
    ["remove", { appId: "edit", window: "b" }],
  ]);
  const readOnly = createInspectionClient(serveHost(windows, undefined, { readOnly: true }));
  for (const method of ["host.add_window", "host.remove_window"] as const) {
    await expect(client.call(method, { appId: "edit" } as never)).rejects.toMatchObject({
      kind: "icicle.invalid_params",
      path: "window",
    });
    await expect(readOnly.call(method, { appId: "edit", window: "b" })).rejects.toMatchObject({
      kind: "icicle.forbidden",
    });
  }
  expect(asked).toHaveLength(2);
});

test("host.create_app takes scene or sceneFrom, not both", async () => {
  const client = createInspectionClient(serveHost(methods));
  const before = created.length;
  const both = { appId: "both", mode: "play", scene: "a.scene.toml", sceneFrom: "main" } as const;
  await expect(client.call("host.create_app", both)).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "sceneFrom",
  });
  expect(created).toHaveLength(before);
});

test("host.window reads the native window, host.window_control and host.set_input_focus change it", async () => {
  const asked: unknown[] = [];
  const window = {
    width: 800,
    height: 600,
    scaleFactor: 1,
    maximized: false,
    minimized: false,
    fullscreen: false,
    focused: true,
    inputFocus: { appId: "editor", window: "main" },
  };
  const native = hostMethods({
    apps: () => [],
    project: () => {
      throw new IcicleError("icicle.bad_state", "No Project.");
    },
    window: () => window,
    windowControl: (params) => {
      asked.push(params);
      return { done: true };
    },
    setInputFocus: (params) => {
      asked.push(params);
      return null;
    },
  });
  const client = createInspectionClient(serveHost(native));
  const described = (await client.call("rpc.discover")).methods.filter((m) =>
    /^host\.(window|window_control|set_input_focus)$/.test(m.name),
  );
  expect(described.map((m) => [m.name, m["x-icicle-effect"]])).toEqual([
    ["host.set_input_focus", "control"],
    ["host.window", "read"],
    ["host.window_control", "control"],
  ]);
  expect(await client.call("host.window")).toEqual(window);
  const resize = { action: "resize", width: 640, height: 480 } as const;
  expect(await client.call("host.window_control", resize)).toEqual({ done: true });
  const rect = { x: 10, y: 20, width: 320, height: 240 };
  const focus = { appId: "play", window: "main", rect };
  expect(await client.call("host.set_input_focus", focus)).toBe(null);
  expect(await client.call("host.window_control", { action: "fullscreen" })).toEqual({
    done: true,
  });
  expect(asked).toEqual([resize, focus, { action: "fullscreen" }]);
  await expect(
    client.call("host.window_control", { action: "fly" as never }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "action" });
  await expect(
    client.call("host.window_control", { action: "start_resize", edge: "up" as never }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "edge" });
  const readOnly = createInspectionClient(serveHost(native, undefined, { readOnly: true }));
  expect(await readOnly.call("host.window")).toEqual(window);
  await expect(readOnly.call("host.window_control", { action: "close" })).rejects.toMatchObject({
    kind: "icicle.forbidden",
  });
});

test("host.reveal shows a Project path in the system's file manager and host.pick_files asks the user for files; a read-only endpoint refuses both", async () => {
  const asked: unknown[] = [];
  const files = hostMethods({
    apps: () => [],
    project: () => {
      throw new IcicleError("icicle.bad_state", "No Project.");
    },
    reveal: (params) => {
      asked.push(params);
      return null;
    },
    openCode: (params) => {
      asked.push(params);
      return null;
    },
    pickFiles: (params) => {
      asked.push(params);
      return { paths: ["/home/ada/crate.png"] };
    },
  });
  const client = createInspectionClient(serveHost(files));
  const described = (await client.call("rpc.discover")).methods.filter((m) =>
    /^host\.(reveal|open_code|pick_files)$/.test(m.name),
  );
  expect(described.map((m) => [m.name, m["x-icicle-effect"]])).toEqual([
    ["host.open_code", "control"],
    ["host.pick_files", "control"],
    ["host.reveal", "control"],
  ]);
  expect(await client.call("host.reveal", { path: "assets/crate.png" })).toBe(null);
  expect(await client.call("host.open_code", { path: "src/game.ts" })).toBe(null);
  expect(await client.call("host.pick_files", { multiple: true })).toEqual({
    paths: ["/home/ada/crate.png"],
  });
  expect(asked).toEqual([
    { path: "assets/crate.png" },
    { path: "src/game.ts" },
    { multiple: true },
  ]);
  await expect(client.call("host.pick_files", { folder: "yes" as never })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "folder",
  });
  const readOnly = createInspectionClient(serveHost(files, undefined, { readOnly: true }));
  for (const method of ["host.reveal", "host.open_code"] as const) {
    await expect(readOnly.call(method, { path: "" })).rejects.toMatchObject({
      kind: "icicle.forbidden",
    });
  }
  // A Host without them leaves them out.
  const none = await createInspectionClient(serveHost(methods)).call("rpc.discover");
  expect(none.methods.map((m) => m.name)).not.toContain("host.reveal");
});

test("an endpoint whose connection has ended refuses Host Methods and the App's", async () => {
  const ended = new AbortController();
  const client = createInspectionClient(
    serveHost(methods, await appSend(), { signal: ended.signal }),
  );
  await client.call("host.apps");
  ended.abort();
  for (const method of ["host.apps", "app.info"]) {
    await expect(client.call(method)).rejects.toMatchObject({ kind: "icicle.disconnected" });
  }
});
