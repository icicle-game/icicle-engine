import {
  asset,
  createApp,
  createInspectionClient,
  defineAssetKind,
  defineComponent,
  defineMethod,
  definePlugin,
  drive,
  InspectionPlugin,
  type JsonObject,
  memoryAssetSource,
  parseDocument,
  schema,
  serveInspection,
  stopDriver,
  tomlText,
} from "@icicle-engine/core";
import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { assetBrowser } from "./asset-browser.ts";
import { createEditorCommands } from "./editor-commands.ts";
import { entityTree } from "./entity-tree.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { inspector } from "./inspector.ts";
import { attachKeymap } from "./keymap.ts";
import { createTestCommandContext } from "./test/command-context.ts";
import { vfxWorkspaceOf } from "./vfx-editor.ts";
import { defaultVfxDoc, serializeVfxDoc } from "./vfx-graph.ts";
import { focusedVfxEditor, VfxPanel } from "./vfx-panel.tsx";

const stops: (() => void)[] = [];
afterEach(async () => {
  cleanup();
  for (const stop of stops.splice(0)) stop();
  await setLocale("en-US");
});

const ParticleSystem = defineComponent("icicle.ParticleSystem", {
  effect: asset("icicle.vfx"),
});

const vfxKind = defineAssetKind<JsonObject>({
  id: "icicle.vfx",
  extensions: [".ivfx"],
  decode(bytes) {
    return parseDocument(new TextDecoder().decode(bytes)) as JsonObject;
  },
  author: (json) => new TextEncoder().encode(tomlText(json as JsonObject)),
});

interface Call {
  readonly method: string;
  readonly params: Record<string, unknown>;
}

async function setupVfxPanel(options: { open?: boolean; entity?: number } = {}) {
  const { open = true, entity = 1 } = options;
  const files: Record<string, string> = {
    "vfx/fire.ivfx": tomlText(serializeVfxDoc(defaultVfxDoc())),
  };
  let previewPlaying = false;
  let previewTime = 0;

  const plugin = definePlugin({
    name: "icicle.test_vfx_panel",
    register: [
      vfxKind,
      ParticleSystem,
      memoryAssetSource("icicle.test_vfx_panel_files", files),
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
          if (p.reset) previewTime = 0;
          if (p.time !== undefined) previewTime = p.time;
          if (p.playing !== undefined) previewPlaying = p.playing;
          return { active: true, entity: 1, time: previewTime, playing: previewPlaying };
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
        summary: "Stats",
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
            spawnedLastStep: 12,
            gpuBytes: 8192,
            forceFields: 0,
            details: [
              {
                entity: 1,
                sceneId: "fire",
                effect: "icicle.vfx:vfx/fire.ivfx",
                playing: previewPlaying,
                time: previewTime,
                emitters: [
                  {
                    name: "emitter_0",
                    capacity: 256,
                    spawnedLastStep: 12,
                    alive: 18,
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
  const calls: Call[] = [];
  const client = createInspectionClient(async (message) => {
    const { method, params } = JSON.parse(message);
    calls.push({ method, params: params ?? {} });
    return send(message);
  });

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
      throw e;
    },
    async subscribe(method: string, listener: (result: unknown) => void) {
      const { subscription } = await client.call("rpc.subscribe", { method });
      listeners.set(subscription, listener);
      return () => listeners.delete(subscription);
    },
  } as unknown as Session;

  if (open) vfxWorkspaceOf(session).open("vfx/fire.ivfx", entity);

  const commands = createEditorCommands(
    createTestCommandContext({
      apps: { session: () => session, edit: () => session },
      ui: {
        focusedVfx: () => focusedVfxEditor(document),
        report: (e: Error) => {
          throw e;
        },
      },
    }),
  );

  const rendered = render(() => (
    <section data-panel="vfx">
      <VfxPanel sessions={{ edit: session, others: () => [] }} ui={{ commands, mac: false }} />
    </section>
  ));

  if (open) {
    await expect
      .poll(() => rendered.container.querySelector('[data-node-id="e0:spawn"]'))
      .not.toBeNull();
  }
  flush();

  return {
    ...rendered,
    session,
    commands,
    calls,
    undo,
    called: (method: string) => calls.filter((c) => c.method === method),
  };
}

test("opens a .ivfx asset, edits stage parameters via asset.preview, saves via asset.write, and supports Mod+Z undo", async () => {
  const env = await setupVfxPanel();
  const detach = attachKeymap(document, env.commands, false);
  try {
    // Select Spawn stage and change rate.
    const rateInput = screen.getByLabelText("Rate") as HTMLInputElement;
    expect(rateInput.value).toBe("10");
    rateInput.value = "42";
    fireEvent.change(rateInput);
    flush();

    await expect.poll(() => env.called("asset.preview").length).toBeGreaterThan(0);
    expect(env.called("asset.write")).toEqual([]);
    expect(env.container.querySelector("[data-dirty]")).not.toBeNull();

    // Save writes canonical file.
    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await expect.poll(() => env.called("asset.write").length).toBe(1);
    const written = env.called("asset.write")[0]?.params.json as {
      emitters: { spawn: { rate: number } }[];
    };
    expect(written.emitters[0]?.spawn.rate).toBe(42);

    // Mod+Z inside VFX panel undoes the .ivfx file, leaving World undo untouched.
    const loopingBox = screen.getByRole("checkbox", { name: "Looping" });
    loopingBox.focus();
    fireEvent.keyDown(loopingBox, { key: "z", code: "KeyZ", ctrlKey: true });
    await expect.poll(() => env.called("asset.write").length).toBe(2);
    const undone = env.called("asset.write")[1]?.params.json as {
      emitters: { spawn: { rate: number } }[];
    };
    expect(undone.emitters[0]?.spawn.rate).toBe(10);
    expect(env.undo.undo).not.toHaveBeenCalled();
  } finally {
    detach();
  }
});

test("adds an emitter, connects a sub-emitter edge, disables cyclic targets, and drives Burst/Reset/Play preview RPCs", async () => {
  const env = await setupVfxPanel();

  // Add second emitter.
  fireEvent.click(screen.getByRole("button", { name: "Add Emitter" }));
  flush();
  await expect.poll(() => env.container.querySelector('[data-node-id="e1:spawn"]')).not.toBeNull();

  // Select emitter 0's Update stage and link onDeath -> emitter 1.
  const e0Update = env.container.querySelector('[data-node-id="e0:update"]');
  if (!e0Update) throw new Error("Missing e0:update node");
  fireEvent.click(e0Update);
  flush();
  const targetSelect = screen.getByRole("combobox", {
    name: "Target emitter",
  }) as HTMLSelectElement;
  targetSelect.value = "1";
  fireEvent.change(targetSelect);
  flush();

  await expect.poll(() => env.container.querySelector('path[data-kind="onDeath"]')).not.toBeNull();

  // Selecting emitter 1's Update stage shows emitter 0 disabled to prevent cycles.
  const e1Update = env.container.querySelector('[data-node-id="e1:update"]');
  if (!e1Update) throw new Error("Missing e1:update node");
  fireEvent.click(e1Update);
  flush();
  const targetSelectChild = screen.getByRole("combobox", {
    name: "Target emitter",
  }) as HTMLSelectElement;
  const opt0 = [...targetSelectChild.options].find((o) => o.value === "0");
  expect(opt0?.disabled).toBe(true);

  // Preview RPCs: Burst, Reset, Play.
  fireEvent.click(screen.getByRole("button", { name: "Burst" }));
  await expect.poll(() => env.called("particles.burst").length).toBe(1);
  fireEvent.click(screen.getByRole("button", { name: "Reset" }));
  await expect
    .poll(() => env.called("particles.preview").some((c) => c.params.reset === true))
    .toBe(true);
  fireEvent.click(screen.getByRole("button", { name: "Play" }));
  await expect
    .poll(() => env.called("particles.preview").some((c) => c.params.playing === true))
    .toBe(true);
});

test("under en-XA pseudo locale every stage and empty state leaves zero untranslated text", async () => {
  await setLocale("en-XA");
  const empty = await setupVfxPanel({ open: false });
  expect(untranslated(empty.container)).toEqual([]);
  cleanup();

  const opened = await setupVfxPanel({ open: true });
  for (const stage of ["spawn", "shape", "init", "update", "collision", "render"] as const) {
    const node = opened.container.querySelector(`[data-node-id="e0:${stage}"]`);
    if (!node) throw new Error(`Missing node e0:${stage}`);
    fireEvent.click(node);
    flush();
    expect(untranslated(opened.container), stage).toEqual([]);
  }
});
