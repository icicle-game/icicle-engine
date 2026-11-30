import { createInspectionClient, type Optional } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import {
  type BridgeChannel,
  type BridgePort,
  type BridgeWorker,
  createPageBridge,
  type PageBridgeEnv,
  type PageBridgeHot,
} from "./page-bridge.ts";
import type {
  FileRequest,
  PageToPort,
  PageToWorker,
  PortToPage,
  StartMessage,
  WorkerToPage,
} from "./worker-protocol.ts";

interface Deferred<T = void> {
  readonly promise: Promise<T>;
  resolve(value: T): void;
  reject(error: unknown): void;
}

function deferred<T = void>(): Deferred<T> {
  let resolve!: (value: T) => void;
  let reject!: (error: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function createFakeChannel(): BridgeChannel {
  const makeSide = () => {
    const listeners = new Set<(event: MessageEvent) => void>();
    let closed = false;
    let peer!: { deliver(data: unknown): void };
    const port: BridgePort & { deliver(data: unknown): void } = {
      postMessage(data: unknown) {
        if (closed) return;
        queueMicrotask(() => peer.deliver(data));
      },
      addEventListener(_type, listener) {
        listeners.add(listener);
      },
      removeEventListener(_type, listener) {
        listeners.delete(listener);
      },
      start() {},
      close() {
        closed = true;
        listeners.clear();
      },
      deliver(data: unknown) {
        if (closed) return;
        const event = { data } as MessageEvent;
        for (const listener of [...listeners]) listener(event);
      },
    };
    return {
      port,
      link(other: typeof port) {
        peer = other;
      },
    };
  };
  const a = makeSide();
  const b = makeSide();
  a.link(b.port);
  b.link(a.port);
  return { port1: a.port, port2: b.port };
}

interface FakeHot extends PageBridgeHot {
  readonly sent: { readonly event: string; readonly data: unknown }[];
  emit(event: string, data?: unknown): void;
}

function createFakeHot(): FakeHot {
  const listeners = new Map<string, Set<(data: never) => void>>();
  const sent: { readonly event: string; readonly data: unknown }[] = [];
  return {
    sent,
    on(event, listener) {
      let set = listeners.get(event);
      if (!set) {
        set = new Set();
        listeners.set(event, set);
      }
      set.add(listener);
    },
    send(event, data) {
      sent.push({ event, data });
    },
    emit(event, data) {
      for (const listener of listeners.get(event) ?? []) listener(data as never);
    },
  };
}

interface FakeOffscreen {
  readonly fromCanvasId: number;
}

interface FakeCanvasNode {
  readonly id: number;
  width: number;
  height: number;
  transferred: number;
  removed: boolean;
  readonly element: HTMLCanvasElement;
}

function createFakeDom() {
  let nextId = 0;
  const children: FakeCanvasNode[] = [];
  const nodesByElement = new WeakMap<HTMLCanvasElement, FakeCanvasNode>();

  function makeCanvas(width = 32, height = 24, attach = true): FakeCanvasNode {
    const id = ++nextId;
    const node: FakeCanvasNode = {
      id,
      width,
      height,
      transferred: 0,
      removed: false,
      element: null as unknown as HTMLCanvasElement,
    };
    const element = {
      get width() {
        return node.width;
      },
      get height() {
        return node.height;
      },
      transferControlToOffscreen(): FakeOffscreen {
        if (node.transferred > 0) {
          throw new Error(`Canvas ${id} was already transferred to OffscreenCanvas.`);
        }
        node.transferred++;
        return { fromCanvasId: id };
      },
      cloneNode() {
        return makeCanvas(node.width, node.height, false).element;
      },
      replaceWith(replacement: HTMLCanvasElement) {
        const index = children.indexOf(node);
        const nextNode = nodesByElement.get(replacement);
        if (index >= 0 && nextNode) {
          children.splice(index, 1, nextNode);
        }
        node.removed = true;
      },
      remove() {
        const index = children.indexOf(node);
        if (index >= 0) children.splice(index, 1);
        node.removed = true;
      },
    } as unknown as HTMLCanvasElement;
    (node as { element: HTMLCanvasElement }).element = element;
    nodesByElement.set(element, node);
    if (attach) children.push(node);
    return node;
  }

  return {
    children,
    create(width = 32, height = 24) {
      return makeCanvas(width, height, true);
    },
    nodeOf(element: HTMLCanvasElement) {
      return nodesByElement.get(element);
    },
  };
}

interface RpcCall {
  readonly method: string;
  readonly params: Record<string, unknown>;
  readonly readOnly: boolean;
}

interface FakeWorkerOptions {
  readonly instance?: string;
  readonly executor?: string;
  readonly onStart?: (msg: StartMessage, worker: FakeWorker) => Promise<void> | void;
  readonly onRpc?: (call: RpcCall, worker: FakeWorker) => Promise<unknown> | unknown;
  readonly onAddWindow?: (
    window: string,
    canvas: unknown,
    worker: FakeWorker,
  ) => Promise<void> | void;
  readonly onRemoveWindow?: (window: string, worker: FakeWorker) => Promise<void> | void;
  /** Why it serves no port. */
  readonly refuses?: string;
}

class FakeWorker implements BridgeWorker {
  readonly messages: PageToWorker[] = [];
  readonly fileReplies: Extract<PageToWorker, { kind: "file-reply" }>[] = [];
  readonly filesChanged: (readonly string[])[] = [];
  readonly windowTargets = new Map<string, unknown>();
  readonly rpcCalls: RpcCall[] = [];
  readonly rpcPorts: {
    readonly port: BridgePort;
    readonly readOnly: boolean;
    readonly push: boolean;
    /** How many times the page said its client has left. */
    ends: number;
  }[] = [];
  terminated = false;
  startMessage: Optional<StartMessage>;

  readonly #messageListeners = new Set<(event: MessageEvent<WorkerToPage>) => void>();
  readonly #errorListeners = new Set<(event: ErrorEvent) => void>();
  readonly #options: FakeWorkerOptions;

  constructor(options: FakeWorkerOptions = {}) {
    this.#options = options;
  }

  emit(data: WorkerToPage, ports: readonly unknown[] = []): void {
    if (this.terminated) return;
    const event = { data, ports } as MessageEvent<WorkerToPage>;
    for (const listener of [...this.#messageListeners]) listener(event);
  }

  emitError(message: string, filename = "", lineno = 0, colno = 0): void {
    if (this.terminated) return;
    const event = { message, filename, lineno, colno } as ErrorEvent;
    for (const listener of [...this.#errorListeners]) listener(event);
  }

  pushNotification(notification: string): void {
    for (const entry of this.rpcPorts) {
      if (entry.push) entry.port.postMessage({ notification });
    }
  }

  addEventListener(
    type: "message" | "error",
    listener: ((event: MessageEvent<WorkerToPage>) => void) | ((event: ErrorEvent) => void),
  ): void {
    if (type === "message") {
      this.#messageListeners.add(listener as (event: MessageEvent<WorkerToPage>) => void);
    } else {
      this.#errorListeners.add(listener as (event: ErrorEvent) => void);
    }
  }

  removeEventListener(
    type: "message" | "error",
    listener: ((event: MessageEvent<WorkerToPage>) => void) | ((event: ErrorEvent) => void),
  ): void {
    if (type === "message") {
      this.#messageListeners.delete(listener as (event: MessageEvent<WorkerToPage>) => void);
    } else {
      this.#errorListeners.delete(listener as (event: ErrorEvent) => void);
    }
  }

  terminate(): void {
    this.terminated = true;
    for (const entry of this.rpcPorts) entry.port.close();
  }

  postMessage(message: PageToWorker, transfer: unknown[] = []): void {
    if (this.terminated) return;
    this.messages.push(message);
    switch (message.kind) {
      case "start": {
        this.startMessage = message;
        void Promise.resolve().then(async () => {
          if (this.terminated) return;
          if (this.#options.onStart) {
            await this.#options.onStart(message, this);
          } else {
            this.emit({
              kind: "started",
              executor: this.#options.executor ?? "single",
              instance: this.#options.instance ?? "inst-default",
            });
          }
        });
        break;
      }
      case "add-window": {
        const port = transfer.at(-1) as BridgePort;
        void Promise.resolve().then(async () => {
          if (this.terminated) return;
          this.windowTargets.set(message.window, message.canvas);
          await this.#options.onAddWindow?.(message.window, message.canvas, this);
          if (!this.terminated) port.postMessage({});
        });
        break;
      }
      case "remove-window": {
        const port = transfer.at(-1) as BridgePort;
        void Promise.resolve().then(async () => {
          if (this.terminated) return;
          this.windowTargets.delete(message.window);
          await this.#options.onRemoveWindow?.(message.window, this);
          if (!this.terminated) port.postMessage({});
        });
        break;
      }
      case "open-port": {
        const port = transfer[0] as BridgePort;
        const entry = { port, readOnly: message.readOnly, push: message.push, ends: 0 };
        this.rpcPorts.push(entry);
        port.addEventListener("message", (event: MessageEvent<PageToPort>) => {
          if ("end" in event.data) {
            entry.ends++;
            return;
          }
          const { seq, message: raw } = event.data;
          if (this.#options.refuses !== undefined) {
            port.postMessage({ seq, refused: this.#options.refuses } satisfies PortToPage);
            return;
          }
          void Promise.resolve().then(async () => {
            if (this.terminated) return;
            const parsed = JSON.parse(raw) as {
              id?: number | string | null;
              method: string;
              params?: Record<string, unknown>;
            };
            const call: RpcCall = {
              method: parsed.method,
              params: parsed.params ?? {},
              readOnly: message.readOnly,
            };
            this.rpcCalls.push(call);
            try {
              const result = this.#options.onRpc
                ? await this.#options.onRpc(call, this)
                : defaultRpc(parsed.method);
              if (this.terminated) return;
              port.postMessage({
                seq,
                response: JSON.stringify({ jsonrpc: "2.0", id: parsed.id ?? null, result }),
              });
            } catch (e) {
              if (this.terminated) return;
              const err = e as Error & { code?: number; kind?: string };
              port.postMessage({
                seq,
                response: JSON.stringify({
                  jsonrpc: "2.0",
                  id: parsed.id ?? null,
                  error: {
                    code: err.code ?? -32010,
                    message: err.message,
                    data: { kind: err.kind ?? "icicle.method_failed" },
                  },
                }),
              });
            }
          });
        });
        port.start?.();
        break;
      }
      case "file-reply":
        this.fileReplies.push(message);
        break;
      case "files-changed":
        this.filesChanged.push(message.paths);
        break;
    }
  }
}

function defaultRpc(method: string): unknown {
  if (method === "scene.save") return { scene: { format: "icicle.scene@2", entities: [] } };
  if (method === "scene.load") return {};
  if (method === "render.add_window" || method === "render.remove_window") return {};
  return { ok: true };
}

function createFakeClock() {
  let nextId = 0;
  const timers = new Map<number, { fn: () => void; ms: number }>();
  return {
    timers,
    setTimeout(fn: () => void, ms: number) {
      const id = ++nextId;
      timers.set(id, { fn, ms });
      return id;
    },
    clearTimeout(handle: unknown) {
      timers.delete(handle as number);
    },
    runAll() {
      for (const [id, timer] of [...timers]) {
        timers.delete(id);
        timer.fn();
      }
    },
  };
}

function createFetch(
  files: Record<string, string | { status: number; body?: string; contentType?: string }>,
) {
  return (async (input: string | URL) => {
    const pathname = new URL(String(input)).pathname;
    const entry = files[pathname];
    if (entry === undefined) {
      return new Response("not found", { status: 404, statusText: "Not Found" });
    }
    if (typeof entry === "string") {
      return new Response(entry, { status: 200, headers: { "content-type": "text/plain" } });
    }
    return new Response(entry.body ?? "", {
      status: entry.status,
      headers: entry.contentType ? { "content-type": entry.contentType } : {},
    });
  }) as typeof globalThis.fetch;
}

const projectManifest =
  'format = "icicle.project@2"\ngame = "icicle.script:src/game.ts"\nassets = "assets"\ncode = "src"\n';

function setupBridge(
  options: {
    workerOptions?: (index: number) => FakeWorkerOptions;
    files?: Record<string, string | { status: number; body?: string; contentType?: string }>;
    hot?: Optional<FakeHot>;
    relay?: boolean;
    omitClearTimeout?: boolean;
    clipboard?: PageBridgeEnv["clipboard"];
  } = {},
) {
  const workers: FakeWorker[] = [];
  const hot = options.hot === undefined ? createFakeHot() : options.hot;
  const clock = createFakeClock();
  const env: PageBridgeEnv = {
    spawnWorker() {
      const index = workers.length;
      const opts = options.workerOptions?.(index) ?? {};
      const worker = new FakeWorker({ instance: `inst-${index + 1}`, ...opts });
      workers.push(worker);
      return worker;
    },
    createChannel: createFakeChannel,
    fetch: createFetch(options.files ?? {}),
    baseUrl: "http://localhost:5173/index.html",
    hot,
    relay: options.relay ?? true,
    clipboard: options.clipboard,
    setTimeout: clock.setTimeout,
    ...(options.omitClearTimeout ? {} : { clearTimeout: clock.clearTimeout }),
  };
  const bridge = createPageBridge(env);
  return { bridge, workers, hot, clock };
}

const flush = () => new Promise<void>((resolve) => setTimeout(resolve, 0));

describe("isolation and mount lifecycle", () => {
  test("two PageBridge instances hold completely separate state", async () => {
    const a = setupBridge();
    const b = setupBridge();
    await a.bridge.mount("/game.ts", { appId: "main", inspect: true });
    const hostA = createInspectionClient(a.bridge.connect());
    const hostB = createInspectionClient(b.bridge.connect());
    expect((await hostA.call("host.apps")).map((app) => app.appId)).toEqual(["main"]);
    expect(await hostB.call("host.apps")).toEqual([]);
  });

  test("an App reads the page's clipboard", async () => {
    const { bridge, workers } = setupBridge({
      clipboard: { readText: async () => "copied", writeText: async () => {} },
    });
    await bridge.mount("/game.ts");
    const replies: unknown[] = [];
    workers[0]?.emit({ kind: "clipboard" }, [
      { postMessage: (reply: unknown) => replies.push(reply) },
    ]);
    await flush();
    expect(replies).toEqual([{ text: "copied" }]);
  });

  test("concurrent mount calls on the same appId reject the second while the first is starting, and disposing an old handle leaves a newer mount intact", async () => {
    const gate = deferred<void>();
    const { bridge, workers } = setupBridge({
      workerOptions: (index) =>
        index === 0
          ? {
              onStart: async (_msg, w) => {
                await gate.promise;
                w.emit({ kind: "started", executor: "single", instance: "inst-1" });
              },
            }
          : { instance: "inst-2" },
    });

    const first = bridge.mount("/game.ts", { appId: "dup", inspect: true });
    await expect(bridge.mount("/game.ts", { appId: "dup", inspect: true })).rejects.toMatchObject({
      kind: "icicle.bad_state",
    });
    gate.resolve();
    const handle1 = await first;

    const host = createInspectionClient(bridge.connect());
    await host.call("host.dispose_app", { appId: "dup" });
    const handle2 = await bridge.mount("/game.ts", { appId: "dup", inspect: true });
    handle1.dispose();
    expect(workers[1]?.terminated).toBe(false);
    expect((await host.call("host.apps")).map((app) => app.instance)).toEqual(["inst-2"]);
    handle2.dispose();
  });

  test("start failures (error, badExecutor, and worker error event) terminate the worker and free the appId", async () => {
    const { bridge, workers } = setupBridge({
      workerOptions: (index) => {
        if (index === 0) {
          return {
            onStart: (_msg, w) => w.emit({ kind: "start-failed", error: "boom" }),
          };
        }
        if (index === 1) {
          return {
            onStart: (_msg, w) =>
              w.emit({ kind: "start-failed", error: "bad executor address", badExecutor: true }),
          };
        }
        if (index === 2) {
          return {
            onStart: (_msg, w) => w.emitError("syntax error", "http://localhost/game.ts", 4, 2),
          };
        }
        return { instance: "inst-ok" };
      },
    });

    await expect(bridge.mount("/game.ts", { appId: "a" })).rejects.toThrow(
      "The Game http://localhost:5173/game.ts failed to start: boom",
    );
    expect(workers[0]?.terminated).toBe(true);

    await expect(bridge.mount("/game.ts", { appId: "a" })).rejects.toThrow("bad executor address");
    expect(workers[1]?.terminated).toBe(true);

    await expect(bridge.mount("/game.ts", { appId: "a" })).rejects.toThrow(
      "syntax error (at http://localhost/game.ts:4:2)",
    );
    expect(workers[2]?.terminated).toBe(true);

    await bridge.mount("/game.ts", { appId: "a", inspect: true });
    expect(workers[3]?.terminated).toBe(false);
  });

  test("worker status messages update paused and lastError and notify host.apps_changed", async () => {
    const { bridge, workers } = setupBridge();
    const notices: {
      method: string;
      params: { apps: { appId: string; status: string; lastError?: string }[] };
    }[] = [];
    bridge.connect(undefined, { notify: (m) => notices.push(JSON.parse(m)) });
    await bridge.mount("/game.ts", { appId: "main", inspect: true });

    workers[0]?.emit({ kind: "status", paused: true, lastError: "step failed" });
    const latest = notices.at(-1)?.params.apps[0];
    expect(latest).toMatchObject({ appId: "main", status: "paused", lastError: "step failed" });
  });
});

describe("concurrent rebuild races and rollback", () => {
  test("overlapping host.rebuild_app calls keep the winner without setting lastError and terminate the overtaken worker", async () => {
    const secondStart = deferred<void>();
    const { bridge, workers } = setupBridge({
      workerOptions: (index) =>
        index === 2
          ? {
              instance: "inst-overtaken",
              onStart: async (_msg, w) => {
                await secondStart.promise;
                w.emit({ kind: "started", executor: "single", instance: "inst-overtaken" });
              },
            }
          : { instance: `inst-${index + 1}` },
    });

    await bridge.mount("/game.ts", { appId: "edit", inspect: true, mode: "edit" });
    const host = createInspectionClient(bridge.connect());
    const rebuild1 = host.call("host.rebuild_app", { appId: "edit" });
    const rebuild2 = host.call("host.rebuild_app", { appId: "edit" });

    const winner = await rebuild1;
    expect(winner).toMatchObject({ appId: "edit", generation: 1, instance: "inst-2" });
    expect(workers[0]?.terminated).toBe(true);

    secondStart.resolve();
    await expect(rebuild2).rejects.toMatchObject({
      kind: "icicle.method_failed",
      message: 'The App "edit" changed during rebuild.',
    });
    expect(workers[2]?.terminated).toBe(true);

    const listed = (await host.call("host.apps")).find((a) => a.appId === "edit");
    expect(listed).toEqual(winner);
    expect(listed?.lastError).toBeUndefined();
  });

  test("disposing an App mid-rebuild aborts the rebuild and terminates the replacement worker", async () => {
    const startGate = deferred<void>();
    const { bridge, workers } = setupBridge({
      workerOptions: (index) =>
        index === 1
          ? {
              onStart: async (_msg, w) => {
                await startGate.promise;
                w.emit({ kind: "started", executor: "single", instance: "inst-2" });
              },
            }
          : {},
    });

    const mounted = await bridge.mount("/game.ts", { appId: "edit", inspect: true });
    const host = createInspectionClient(bridge.connect());
    const rebuilding = host.call("host.rebuild_app", { appId: "edit" });
    await flush();

    mounted.dispose();
    startGate.resolve();
    await expect(rebuilding).rejects.toMatchObject({
      kind: "icicle.method_failed",
      message: 'The App "edit" changed during rebuild.',
    });
    expect(workers[0]?.terminated).toBe(true);
    expect(workers[1]?.terminated).toBe(true);
  });

  test("rebuild failure during scene.load rolls back cleanly, keeps the old worker running, and records lastError", async () => {
    const { bridge, workers } = setupBridge({
      workerOptions: (index) =>
        index === 1
          ? {
              onRpc: ({ method }) => {
                if (method === "scene.load") throw new Error("corrupt scene");
                return defaultRpc(method);
              },
            }
          : {
              onRpc: ({ method }) => {
                if (method === "app.info") return { instance: "inst-1" };
                return defaultRpc(method);
              },
            },
    });

    await bridge.mount("/game.ts", { appId: "edit", inspect: true });
    const host = createInspectionClient(bridge.connect());
    const appClient = createInspectionClient(bridge.connect("edit"));

    await expect(host.call("host.rebuild_app", { appId: "edit" })).rejects.toMatchObject({
      kind: "icicle.method_failed",
      message: expect.stringContaining("corrupt scene"),
    });
    expect(workers[0]?.terminated).toBe(false);
    expect(workers[1]?.terminated).toBe(true);

    const listed = (await host.call("host.apps")).find((a) => a.appId === "edit");
    expect(listed).toMatchObject({
      generation: 0,
      instance: "inst-1",
      lastError: "corrupt scene",
    });
    expect(await appClient.call("app.info")).toEqual({ instance: "inst-1" });
  });

  test("clients follow an App across rebuilds and in-flight calls on the old worker reject with icicle.bad_state", async () => {
    const stuckCall = deferred<unknown>();
    const { bridge } = setupBridge({
      workerOptions: (index) => ({
        instance: `inst-${index + 1}`,
        onRpc: ({ method }) => {
          if (method === "app.step" && index === 0) return stuckCall.promise;
          if (method === "app.info") return { instance: `inst-${index + 1}` };
          return defaultRpc(method);
        },
      }),
    });

    await bridge.mount("/game.ts", { appId: "edit", inspect: true });
    const host = createInspectionClient(bridge.connect());
    const client = createInspectionClient(bridge.connect("edit"));

    const inFlight = client.call("app.step");
    await flush();
    await host.call("host.rebuild_app", { appId: "edit" });

    await expect(inFlight).rejects.toMatchObject({ kind: "icicle.bad_state" });
    expect(await client.call("app.info")).toEqual({ instance: "inst-2" });
  });
});

describe("add_window, remove_window, and rebuild races", () => {
  test("calls to an App Worker that does not serve the Inspection Protocol fail, however many", async () => {
    const { bridge } = setupBridge({ workerOptions: () => ({ refuses: "Not served." }) });
    await bridge.mount("/game.ts", { inspect: true });
    const client = createInspectionClient(bridge.connect("main"));
    for (let i = 0; i < 2; i++) {
      await expect(client.call("app.info")).rejects.toMatchObject({
        kind: "icicle.bad_state",
        message: "Not served.",
      });
    }
  });

  test("the Page Bridge's own calls to an App go through one port", async () => {
    const { bridge, workers } = setupBridge({ files: { "/project.icicle": projectManifest } });
    await bridge.openProject();
    const host = createInspectionClient(bridge.connect());
    await host.call("host.create_app", { appId: "a", mode: "edit" });
    for (const window of ["one", "two"]) {
      await host.call("host.add_window", { appId: "a", window });
      await host.call("host.remove_window", { appId: "a", window });
    }
    await host.call("host.create_app", { appId: "b", mode: "edit", sceneFrom: "a" });
    await host.call("host.rebuild_app", { appId: "a" });
    expect(workers.map((w) => w.rpcPorts.length)).toEqual([1, 1, 1]);
  });

  test("concurrent host.add_window for the same window deduplicates to one worker call", async () => {
    const addGate = deferred<void>();
    const dom = createFakeDom();
    let canvasCreations = 0;
    const { bridge, workers } = setupBridge({
      files: { "/project.icicle": projectManifest },
      workerOptions: () => ({
        onRpc: async ({ method }) => {
          if (method === "render.add_window") {
            await addGate.promise;
            return {};
          }
          return defaultRpc(method);
        },
      }),
    });

    await bridge.openProject({
      canvas: () => {
        canvasCreations++;
        return dom.create().element;
      },
    });
    const host = createInspectionClient(bridge.connect());
    await host.call("host.create_app", { appId: "edit", mode: "edit" });

    const first = host.call("host.add_window", { appId: "edit", window: "viewport-2" });
    const second = host.call("host.add_window", { appId: "edit", window: "viewport-2" });
    addGate.resolve();
    expect(await Promise.all([first, second])).toEqual([null, null]);

    const addRpcCalls = workers[0]?.rpcCalls.filter((c) => c.method === "render.add_window") ?? [];
    expect(addRpcCalls).toHaveLength(1);
    expect(canvasCreations).toBe(2);
  });

  test("host.add_window failure rolls back the worker target and removes the created canvas", async () => {
    const dom = createFakeDom();
    const { bridge, workers } = setupBridge({
      files: { "/project.icicle": projectManifest },
      workerOptions: () => ({
        onRpc: ({ method }) => {
          if (method === "render.add_window") throw new Error("too many windows");
          return defaultRpc(method);
        },
      }),
    });

    await bridge.openProject({ canvas: () => dom.create().element });
    const host = createInspectionClient(bridge.connect());
    await host.call("host.create_app", { appId: "edit", mode: "edit" });
    expect(dom.children).toHaveLength(1);

    await expect(
      host.call("host.add_window", { appId: "edit", window: "viewport-5" }),
    ).rejects.toThrow("too many windows");

    expect(dom.children).toHaveLength(1);
    expect(workers[0]?.windowTargets.has("viewport-5")).toBe(false);
    expect(
      workers[0]?.messages.some((m) => m.kind === "remove-window" && m.window === "viewport-5"),
    ).toBe(true);
  });

  test("host.remove_window waits for in-flight host.add_window and replaces the canvas cleanly", async () => {
    const addGate = deferred<void>();
    const dom = createFakeDom();
    const order: string[] = [];
    const { bridge, workers } = setupBridge({
      files: { "/project.icicle": projectManifest },
      workerOptions: () => ({
        onRpc: async ({ method }) => {
          if (method === "render.add_window") {
            order.push("add:start");
            await addGate.promise;
            order.push("add:end");
            return {};
          }
          if (method === "render.remove_window") {
            order.push("remove");
            return {};
          }
          return defaultRpc(method);
        },
      }),
    });

    await bridge.openProject({ canvas: () => dom.create().element });
    const host = createInspectionClient(bridge.connect());
    await host.call("host.create_app", { appId: "edit", mode: "edit" });

    const adding = host.call("host.add_window", { appId: "edit", window: "side" });
    const removing = host.call("host.remove_window", { appId: "edit", window: "side" });
    await flush();
    expect(order).toEqual(["add:start"]);

    addGate.resolve();
    expect(await Promise.all([adding, removing])).toEqual([null, null]);
    expect(order).toEqual(["add:start", "add:end", "remove"]);
    expect(workers[0]?.windowTargets.has("side")).toBe(false);
    // The removed window's canvas was replaced in DOM by a fresh untaken clone.
    expect(dom.children[1]?.transferred).toBe(0);
  });

  test("host.add_window and host.remove_window reject while rebuilding, and rebuild waits for in-flight window operations before snapshotting", async () => {
    const removeGate = deferred<void>();
    const rebuildStartGate = deferred<void>();
    const dom = createFakeDom();
    const { bridge, workers } = setupBridge({
      files: { "/project.icicle": projectManifest },
      workerOptions: (index) => ({
        onStart: async (_msg, w) => {
          if (index === 1) await rebuildStartGate.promise;
          w.emit({ kind: "started", executor: "single", instance: `inst-${index + 1}` });
        },
        onRpc: async ({ method }) => {
          if (method === "render.remove_window" && index === 0) {
            await removeGate.promise;
            return {};
          }
          return defaultRpc(method);
        },
      }),
    });

    await bridge.openProject({ canvas: () => dom.create().element });
    const host = createInspectionClient(bridge.connect());
    await host.call("host.create_app", { appId: "edit", mode: "edit" });
    await host.call("host.add_window", { appId: "edit", window: "keep" });
    await host.call("host.add_window", { appId: "edit", window: "drop" });

    const removing = host.call("host.remove_window", { appId: "edit", window: "drop" });
    const rebuilding = host.call("host.rebuild_app", { appId: "edit" });
    await flush();

    // While rebuilding is in flight, both add_window and remove_window are refused.
    await expect(
      host.call("host.add_window", { appId: "edit", window: "extra" }),
    ).rejects.toMatchObject({ kind: "icicle.bad_state" });
    await expect(
      host.call("host.remove_window", { appId: "edit", window: "keep" }),
    ).rejects.toMatchObject({ kind: "icicle.bad_state" });

    removeGate.resolve();
    rebuildStartGate.resolve();
    await Promise.all([removing, rebuilding]);

    expect([...(workers[1]?.windowTargets.keys() ?? [])]).toEqual(["keep"]);
  });
});

describe("canvas clone chain", () => {
  test("disposing, remounting with the original canvas reference, and rebuilding follow the replacedBy chain without transferring any canvas twice", async () => {
    const dom = createFakeDom();
    const original = dom.create(64, 48);
    const { bridge, workers } = setupBridge();

    const canvasIdOf = (worker: Optional<FakeWorker>) =>
      (worker?.startMessage?.canvas as Optional<FakeOffscreen>)?.fromCanvasId;

    // Mount 1 takes canvas #1.
    const app1 = await bridge.mount("/game.ts", {
      appId: "main",
      inspect: true,
      canvas: original.element,
    });
    expect(original.transferred).toBe(1);
    expect(canvasIdOf(workers[0])).toBe(original.id);

    // Dispose 1 replaces canvas #1 with clone #2 in the DOM.
    app1.dispose();
    const afterDispose1 = dom.children[0];
    expect(afterDispose1?.id).not.toBe(original.id);
    expect(afterDispose1?.transferred).toBe(0);

    // Mount 2 given the ORIGINAL reference follows replacedBy -> #2.
    const app2 = await bridge.mount("/game.ts", {
      appId: "main",
      inspect: true,
      canvas: original.element,
    });
    expect(afterDispose1?.transferred).toBe(1);
    expect(canvasIdOf(workers[1])).toBe(afterDispose1?.id);

    // Rebuild clones #2 -> #3, transfers #3 to worker #3, and replaces #2 in DOM with #3.
    const host = createInspectionClient(bridge.connect());
    await host.call("host.rebuild_app", { appId: "main" });
    const afterRebuild = dom.children[0];
    expect(afterRebuild?.id).not.toBe(afterDispose1?.id);
    expect(afterRebuild?.transferred).toBe(1);
    expect(canvasIdOf(workers[2])).toBe(afterRebuild?.id);

    // Dispose 2 replaces #3 with #4; Mount 3 given ORIGINAL reference follows #1 -> #2 -> #3 -> #4.
    app2.dispose();
    const afterDispose2 = dom.children[0];
    expect(afterDispose2?.id).not.toBe(afterRebuild?.id);
    expect(afterDispose2?.transferred).toBe(0);

    const app3 = await bridge.mount("/game.ts", {
      appId: "main",
      inspect: true,
      canvas: original.element,
    });
    expect(afterDispose2?.transferred).toBe(1);
    expect(canvasIdOf(workers[3])).toBe(afterDispose2?.id);
    app3.dispose();
  });
});

describe("resource cleanup (relayClients and connect signal)", () => {
  test("dispose removes the Relay client for that appId so a disposed or non-inspect remount cannot reuse it", async () => {
    const { bridge, hot } = setupBridge({
      workerOptions: (index) => ({
        instance: `inst-${index + 1}`,
        onRpc: ({ method }) =>
          method === "app.info" ? { instance: `inst-${index + 1}` } : defaultRpc(method),
      }),
    });

    const app1 = await bridge.mount("/game.ts", { appId: "play", inspect: true });
    const rpcCall = JSON.stringify({ jsonrpc: "2.0", id: 1, method: "app.info" });

    hot?.emit("icicle:rpc", { id: 10, appId: "play", message: rpcCall });
    await flush();
    const reply1 = hot?.sent.find(
      (entry) => entry.event === "icicle:rpc" && (entry.data as { id: number }).id === 10,
    )?.data as { response?: string; error?: string };
    expect(JSON.parse(reply1.response ?? "{}")).toMatchObject({ result: { instance: "inst-1" } });

    app1.dispose();

    // After dispose, the Relay must not reuse the disposed client.
    hot?.emit("icicle:rpc", { id: 11, appId: "play", message: rpcCall });
    await flush();
    const reply2 = hot?.sent.find(
      (entry) => entry.event === "icicle:rpc" && (entry.data as { id: number }).id === 11,
    )?.data as { response?: string; error?: string };
    expect(reply2.error).toContain('There is no App "play".');

    // Remounting the same appId without inspect must stay forbidden to the Relay.
    const app2 = await bridge.mount("/game.ts", { appId: "play", inspect: false });
    hot?.emit("icicle:rpc", { id: 12, appId: "play", message: rpcCall });
    await flush();
    const reply3 = hot?.sent.find(
      (entry) => entry.event === "icicle:rpc" && (entry.data as { id: number }).id === 12,
    )?.data as { response?: string; error?: string };
    expect(reply3.error).toContain('The App "play" was mounted without inspect.');
    app2.dispose();
  });

  test("connect with AbortSignal unsubscribes host and worker notifications on abort and ignores already-aborted signals", async () => {
    const { bridge, workers } = setupBridge();
    const receivedA: string[] = [];
    const receivedB: string[] = [];
    const controllerA = new AbortController();
    const controllerB = new AbortController();

    const shared = (message: string) => receivedB.push(message);
    bridge.connect(undefined, { notify: (m) => receivedA.push(m), signal: controllerA.signal });
    bridge.connect(undefined, { notify: shared, signal: controllerB.signal });
    bridge.connect(undefined, { notify: shared });

    const preAborted = new AbortController();
    preAborted.abort();
    const neverCalled: string[] = [];
    bridge.connect(undefined, { notify: (m) => neverCalled.push(m), signal: preAborted.signal });

    const mounted = await bridge.mount("/game.ts", { appId: "main", inspect: true });
    expect(receivedA).toHaveLength(1);
    expect(receivedB).toHaveLength(2);
    expect(neverCalled).toHaveLength(0);

    // Worker push notifications also stop once signal aborts.
    const appController = new AbortController();
    const appNotices: string[] = [];
    const appClient = createInspectionClient(
      bridge.connect("main", {
        notify: (m) => appNotices.push(m),
        signal: appController.signal,
      }),
    );
    await appClient.call("app.info");
    workers[0]?.pushNotification(
      JSON.stringify({ jsonrpc: "2.0", method: "rpc.notify", params: { n: 1 } }),
    );
    await flush();
    expect(appNotices).toHaveLength(1);

    controllerA.abort();
    controllerB.abort();
    appController.abort();

    workers[0]?.pushNotification(
      JSON.stringify({ jsonrpc: "2.0", method: "rpc.notify", params: { n: 2 } }),
    );
    mounted.dispose();
    await flush();

    // controllerA and appController received nothing after abort; only the unaborted listener on `shared` fired.
    expect(receivedA).toHaveLength(1);
    expect(receivedB).toHaveLength(3);
    expect(appNotices).toHaveLength(1);
  });

  test("an aborted signal ends the client's port once, in the App Worker it is on, and fails its calls", async () => {
    const answer = deferred();
    const { bridge, workers } = setupBridge({
      workerOptions: () => ({
        onRpc: ({ method }) => (method === "asset.jobs" ? answer.promise : defaultRpc(method)),
      }),
    });
    await bridge.mount("/game.ts", { appId: "main", inspect: true });
    const ended = new AbortController();
    const client = createInspectionClient(bridge.connect("main", { signal: ended.signal }));
    await client.call("app.info");
    await createInspectionClient(bridge.connect()).call("host.rebuild_app", { appId: "main" });
    await client.call("app.info");
    const other = createInspectionClient(bridge.connect("main"));
    await other.call("app.info");
    const waiting = client.call("asset.jobs");

    ended.abort();
    await expect(waiting).rejects.toMatchObject({ kind: "icicle.disconnected" });
    for (const method of ["app.info", "host.apps"]) {
      await expect(client.call(method)).rejects.toMatchObject({ kind: "icicle.disconnected" });
    }
    const ends = (i: number) => workers[i]?.rpcPorts.reduce((n, p) => n + p.ends, 0);
    // The Worker the rebuild replaced took its port with it.
    expect([ends(0), ends(1)]).toEqual([0, 1]);
    await other.call("app.info");
  });
});

describe("HMR events, debounced game-changed, and unified icicle:file", () => {
  test("icicle:game-changed debounces rapid events by 200 ms and rebuilds only Edit Mode Apps of the Project's Game", async () => {
    const { bridge, workers, hot, clock } = setupBridge({
      files: { "/project.icicle": projectManifest },
      omitClearTimeout: true,
    });
    await bridge.openProject();
    const host = createInspectionClient(bridge.connect());
    await host.call("host.create_app", { appId: "edit", mode: "edit" });
    await host.call("host.create_app", { appId: "play", mode: "play" });
    await bridge.mount("/other-game.ts", { appId: "other", inspect: true, mode: "edit" });

    hot?.emit("icicle:game-changed", { file: "src/game.ts" });
    hot?.emit("icicle:game-changed", { file: "src/game.ts" });
    hot?.emit("icicle:game-changed", { file: "src/game.ts" });

    expect([...clock.timers.values()].every((t) => t.ms === 200)).toBe(true);
    clock.runAll();
    await flush();
    await flush();

    const listed = await host.call("host.apps");
    expect(listed.find((a) => a.appId === "edit")?.generation).toBe(1);
    expect(listed.find((a) => a.appId === "play")?.generation).toBe(0);
    expect(listed.find((a) => a.appId === "other")?.generation).toBe(0);
    // Only one new worker was spawned for the debounced rebuild (3 initial + 1 rebuilt).
    expect(workers).toHaveLength(4);
  });

  test("host.create_app with sceneFrom loads the World another App saves in memory", async () => {
    const { bridge, workers } = setupBridge({
      files: {
        "/project.icicle": projectManifest,
        "/fallback.scene": { status: 200, body: "<html>", contentType: "text/html" },
        "/bad.scene": "= 1",
      },
    });
    await bridge.openProject();
    const host = createInspectionClient(bridge.connect());
    await host.call("host.create_app", { appId: "main", mode: "edit" });
    await host.call("host.create_app", { appId: "play", mode: "play", sceneFrom: "main" });
    expect(workers[0]?.rpcCalls.find((c) => c.method === "scene.save")?.params).toEqual({});
    expect(workers[1]?.rpcCalls.find((c) => c.method === "scene.load")?.params).toEqual({
      scene: { format: "icicle.scene@2", entities: [] },
      mode: "replace",
    });
    await expect(
      host.call("host.create_app", { appId: "other", mode: "play", sceneFrom: "gone" }),
    ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "sceneFrom" });
    await expect(host.call("host.dispose_app", { appId: "gone" })).rejects.toMatchObject({
      kind: "icicle.unknown_name",
      path: "appId",
      candidates: ["main", "play"],
    });
    for (const [scene, kind] of [
      ["gone.scene", "icicle.unknown_name"],
      ["fallback.scene", "icicle.unknown_name"],
      ["bad.scene", "icicle.invalid_params"],
    ] as const) {
      await expect(
        host.call("host.create_app", { appId: "other", mode: "play", scene }),
      ).rejects.toMatchObject({ kind, path: "scene" });
    }
  });

  test("writeProjectFile and worker file-request share unified icicle:file with isolated server ids and preserve NotFoundError", async () => {
    const { bridge, workers, hot } = setupBridge();
    await bridge.mount("/game.ts", { appId: "a", inspect: true });
    await bridge.mount("/game.ts", { appId: "b", inspect: true });

    // Both workers send worker-local id 1 concurrently, plus writeProjectFile.
    const writePromise = bridge.writeProjectFile("assets/note.txt", "hello");
    workers[0]?.emit({
      kind: "file-request",
      id: 1,
      request: { op: "list", path: "assets" } satisfies FileRequest,
    });
    workers[1]?.emit({
      kind: "file-request",
      id: 1,
      request: { op: "remove", path: "assets/missing.png" } satisfies FileRequest,
    });

    const sentFiles = (hot?.sent ?? []).filter((entry) => entry.event === "icicle:file");
    expect(sentFiles).toHaveLength(3);
    const payloads = sentFiles.map((entry) => entry.data as FileRequest & { readonly id: number });
    expect(new Set(payloads.map((p) => p.id)).size).toBe(3);
    expect(payloads[0]).toMatchObject({
      op: "write",
      path: "assets/note.txt",
      base64: btoa("hello"),
    });
    expect(payloads[1]).toMatchObject({ op: "list", path: "assets" });
    expect(payloads[2]).toMatchObject({ op: "remove", path: "assets/missing.png" });

    hot?.emit("icicle:file", { id: payloads[0]?.id });
    hot?.emit("icicle:file", { id: payloads[1]?.id, paths: ["a.png"] });
    hot?.emit("icicle:file", {
      id: payloads[2]?.id,
      error: 'No file "assets/missing.png".',
      name: "NotFoundError",
    });

    await writePromise;
    await flush();

    expect(workers[0]?.fileReplies).toEqual([{ kind: "file-reply", id: 1, paths: ["a.png"] }]);
    expect(workers[1]?.fileReplies).toEqual([
      {
        kind: "file-reply",
        id: 1,
        error: 'No file "assets/missing.png".',
        name: "NotFoundError",
      },
    ]);
  });

  test("a Worker's question for the Asset Ids reaches the dev server once, and gets its answer", async () => {
    const { bridge, workers, hot } = setupBridge();
    await bridge.mount("/game.ts", { appId: "a", inspect: true });
    workers[0]?.emit({
      kind: "file-request",
      id: 1,
      request: { op: "ids", authored: [".scene"] } satisfies FileRequest,
    });
    const [sent] = (hot?.sent ?? []).filter((entry) => entry.event === "icicle:file");
    const id = (sent?.data as Optional<{ readonly id: number }>)?.id;
    const ids = [["a.scene", "aaaa1aaaaa"]];
    hot?.emit("icicle:file", { id, ids, readOnly: true });
    await flush();
    expect(workers[0]?.fileReplies).toEqual([{ kind: "file-reply", id: 1, ids, readOnly: true }]);
  });

  test("a page whose dev server has no Relay knows no Asset Ids and gives none, asking nobody", async () => {
    const { bridge, workers, hot } = setupBridge({ relay: false });
    await bridge.mount("/game.ts", { appId: "a", inspect: true });
    workers[0]?.emit({
      kind: "file-request",
      id: 1,
      request: { op: "ids", authored: [".scene"] } satisfies FileRequest,
    });
    await flush();
    expect(workers[0]?.fileReplies).toEqual([
      { kind: "file-reply", id: 1, ids: [], readOnly: true },
    ]);
    expect(hot?.sent.filter((entry) => entry.event === "icicle:file")).toEqual([]);
  });

  test("a Game that moved is what an App the Host made is rebuilt with, and one made next starts with", async () => {
    const files = { "/project.icicle": projectManifest };
    const { bridge, workers } = setupBridge({ files });
    await bridge.openProject();
    const host = createInspectionClient(bridge.connect());
    const before = await host.call("host.create_app", { appId: "edit", mode: "edit" });
    const at = before.game as string;
    files["/project.icicle"] = projectManifest.replace(at, "src/app/moved.ts");
    expect(await host.call("host.rebuild_app", { appId: "edit" })).toMatchObject({
      game: "src/app/moved.ts",
      generation: 1,
    });
    await host.call("host.create_app", { appId: "play", mode: "play" });
    expect(workers.map((w) => new URL(w.startMessage?.game ?? "").pathname)).toEqual([
      `/${at}`,
      "/src/app/moved.ts",
      "/src/app/moved.ts",
    ]);
  });

  test("icicle:files-changed forwards to every mounted worker and vite:ws:connect announces inspectable apps and host status", async () => {
    const { bridge, workers, hot } = setupBridge({
      files: {
        "/project.icicle": projectManifest,
        "/baked/manifest.json": JSON.stringify({
          format: "icicle.assetManifest@1",
          assets: { "assets/scenes/start.scene": "hash-start.scene" },
          ids: {},
        }),
        "/baked/hash-start.scene": 'format = "icicle.scene@2"\n',
      },
    });
    await bridge.openProject();
    const host = createInspectionClient(bridge.connect());
    await host.call("host.create_app", {
      appId: "edit",
      mode: "edit",
      scene: "assets/scenes/start.scene",
    });
    await bridge.mount("/private.ts", { appId: "private", inspect: false });

    expect(workers[0]?.startMessage?.baked).toBe(true);
    expect(workers[0]?.rpcCalls.some((c) => c.method === "scene.load")).toBe(true);

    hot?.emit("icicle:files-changed", { paths: ["assets/a.png"] });
    expect(workers[0]?.filesChanged).toEqual([["assets/a.png"]]);
    expect(workers[1]?.filesChanged).toEqual([["assets/a.png"]]);

    const before = hot?.sent.length ?? 0;
    hot?.emit("vite:ws:connect");
    expect(hot?.sent.slice(before)).toEqual([
      {
        event: "icicle:apps",
        data: { apps: [{ appId: "edit", instance: "inst-1" }], host: true },
      },
    ]);
  });
});
