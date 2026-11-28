import {
  type App,
  asset,
  createApp,
  createInspectionClient,
  defineAssetKind,
  defineComponent,
  defineMethod,
  definePlugin,
  drive,
  type InspectionClient,
  InspectionPlugin,
  type JsonObject,
  memoryAssetSource,
  type Nullable,
  type Optional,
  parseDocument,
  schema,
  serveInspection,
  stopDriver,
  tomlText,
} from "@icicle-engine/core";
import { vi } from "vitest";
import type { Session } from "../app-sessions.ts";
import { assetBrowser } from "../asset-browser.ts";
import { entityTree } from "../entity-tree.ts";
import { inspector } from "../inspector.ts";
import { defaultVfxDoc, serializeVfxDoc } from "../vfx-graph.ts";

const stops: (() => void)[] = [];

/** Stops all test Apps created by `vfxTestApp`. */
export const stopVfxApps = (): void => {
  for (const stop of stops.splice(0)) stop();
};

const ParticleSystem = defineComponent("icicle.ParticleSystem", {
  effect: asset("icicle.vfx"),
});

const vfxKind = defineAssetKind<JsonObject>({
  id: "icicle.vfx",
  extensions: [".ivfx"],
  decode(bytes) {
    const json = parseDocument(new TextDecoder().decode(bytes)) as JsonObject;
    const emitters = json.emitters as Optional<JsonObject[]>;
    if (!Array.isArray(emitters) || emitters.length === 0) {
      throw Object.assign(new Error("emitters: must be non-empty"), {
        issues: [{ path: "emitters", message: "must be non-empty" }],
      });
    }
    for (let i = 0; i < emitters.length; i++) {
      const cap = emitters[i]?.capacity;
      if (typeof cap === "number" && cap < 1) {
        throw Object.assign(new Error(`emitters[${i}].capacity: must be at least 1`), {
          issues: [{ path: `emitters[${i}].capacity`, message: "must be at least 1" }],
        });
      }
    }
    return json;
  },
  author: (json) => new TextEncoder().encode(tomlText(json as JsonObject)),
});

export interface VfxCall {
  readonly method: string;
  readonly params: Record<string, unknown>;
}

export interface VfxTestApp {
  readonly app: App;
  readonly client: InspectionClient;
  readonly session: Session;
  readonly calls: readonly VfxCall[];
  readonly errors: readonly Error[];
  readonly undo: {
    readonly undoable: () => boolean;
    readonly redoable: () => boolean;
    readonly undo: ReturnType<typeof vi.fn>;
    readonly redo: ReturnType<typeof vi.fn>;
  };
  readonly called: (method: string) => VfxCall[];
}

/** Creates an in-memory App with `.ivfx` asset authoring and mock `particles.*` RPCs for Editor tests. */
export async function vfxTestApp(
  files: Record<string, string> = { "vfx/fire.ivfx": tomlText(serializeVfxDoc(defaultVfxDoc())) },
  options: { readonly throwOnReport?: boolean } = {},
): Promise<VfxTestApp> {
  const previewState: {
    active: boolean;
    entity: Nullable<number>;
    time: number;
    playing: boolean;
  } = {
    active: false,
    entity: null,
    time: 0,
    playing: false,
  };

  const plugin = definePlugin({
    name: "icicle.test_vfx",
    register: [
      vfxKind,
      ParticleSystem,
      memoryAssetSource("icicle.test_vfx_files", files),
      defineMethod({
        id: "particles.preview",
        summary: "Preview particles",
        effect: "control",
        params: schema.object({
          entity: schema.optional(schema.union(schema.integer(), schema.string())),
          time: schema.optional(schema.number()),
          playing: schema.optional(schema.boolean()),
          reset: schema.optional(schema.boolean()),
        }),
        result: schema.raw<unknown>({}),
        handle(p) {
          if (typeof p.entity === "number") {
            previewState.entity = p.entity;
            previewState.active = true;
          } else if (p.playing === false && p.time === undefined && !p.reset) {
            previewState.active = false;
            previewState.playing = false;
          }
          if (p.reset) previewState.time = 0;
          if (p.time !== undefined) previewState.time = p.time;
          if (p.playing !== undefined) {
            previewState.playing = p.playing;
            if (p.playing) previewState.time += 1 / 60;
          }
          return { ...previewState };
        },
      }),
      defineMethod({
        id: "particles.burst",
        summary: "Burst particles",
        effect: "write",
        params: schema.object({
          entity: schema.union(schema.integer(), schema.string()),
          emitter: schema.optional(schema.union(schema.string(), schema.integer())),
          count: schema.integer(),
        }),
        result: schema.raw<unknown>({}),
        handle({ count }) {
          return { queued: count };
        },
      }),
      defineMethod({
        id: "particles.stats",
        summary: "Particle stats",
        effect: "read",
        params: schema.object({
          entity: schema.optional(schema.union(schema.integer(), schema.string())),
          readback: schema.optional(schema.boolean()),
        }),
        result: schema.raw<unknown>({}),
        handle() {
          return {
            systems: 1,
            emitters: 1,
            totalCapacity: 256,
            spawnedLastStep: 10,
            gpuBytes: 16384,
            forceFields: 0,
            details: [
              {
                entity: 1,
                sceneId: "fire",
                effect: "icicle.vfx:vfx/fire.ivfx",
                playing: previewState.playing,
                time: previewState.time,
                emitters: [
                  {
                    name: "emitter_0",
                    capacity: 256,
                    spawnedLastStep: 10,
                    alive: 42,
                    renderMode: "billboard",
                    collisionMode: "none",
                  },
                ],
              },
            ],
          };
        },
      }),
    ],
  });

  const app = createApp({ plugins: [InspectionPlugin, plugin] });
  await app.start();
  drive(app, (step) => setTimeout(() => step(performance.now()), 1));
  stops.push(() => stopDriver(app));

  const listeners = new Map<number, (result: unknown) => void>();
  const send = serveInspection(app, {
    notify(message) {
      const { params } = JSON.parse(message);
      listeners.get(params.subscription)?.(params.result);
    },
  });
  const calls: VfxCall[] = [];
  const client = createInspectionClient(async (message) => {
    const { method, params } = JSON.parse(message);
    calls.push({ method, params: params ?? {} });
    return send(message);
  });

  const errors: Error[] = [];
  const assets = assetBrowser(client);
  await assets.load();
  const undo = { undoable: () => true, redoable: () => true, undo: vi.fn(), redo: vi.fn() };
  const session = {
    client,
    tree: entityTree(client),
    inspect: inspector(client),
    assets,
    undo,
    report: (e: Error) => {
      errors.push(e);
      if (options.throwOnReport) throw e;
    },
    async subscribe(method: string, listener: (result: unknown) => void) {
      const { subscription } = await client.call("rpc.subscribe", { method });
      listeners.set(subscription, listener);
      return () => listeners.delete(subscription);
    },
  } as unknown as Session;

  return {
    app,
    client,
    session,
    calls,
    errors,
    undo,
    called: (method: string) => calls.filter((c) => c.method === method),
  };
}
