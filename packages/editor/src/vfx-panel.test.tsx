import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { createEditorCommands } from "./editor-commands.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { attachKeymap } from "./keymap.ts";
import { createTestCommandContext } from "./test/command-context.ts";
import { stopVfxApps, vfxTestApp } from "./test/vfx-app.ts";
import { vfxWorkspaceOf } from "./vfx-editor.ts";
import { focusedVfxEditor, VfxPanel } from "./vfx-panel.tsx";

afterEach(async () => {
  cleanup();
  stopVfxApps();
  await setLocale("en-US");
});

async function setupVfxPanel(options: { open?: boolean; entity?: number } = {}) {
  const { open = true, entity = 1 } = options;
  const env = await vfxTestApp(undefined, { throwOnReport: true });
  if (open) vfxWorkspaceOf(env.session).open("vfx/fire.ivfx", entity);

  const commands = createEditorCommands(
    createTestCommandContext({
      apps: { session: () => env.session, edit: () => env.session },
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
      <VfxPanel sessions={{ edit: env.session, others: () => [] }} ui={{ commands, mac: false }} />
    </section>
  ));

  if (open) {
    await expect
      .poll(() => rendered.container.querySelector('[data-node-id="e0:spawn"]'))
      .not.toBeNull();
  }
  flush();

  return { ...rendered, ...env, commands };
}

test("opens a .ivfx asset, edits stage parameters via asset.preview, saves via asset.write, and supports Mod+Z undo", async () => {
  const env = await setupVfxPanel();
  const detach = attachKeymap(document, env.commands, false);
  try {
    const rateInput = screen.getByLabelText("Rate") as HTMLInputElement;
    expect(rateInput.value).toBe("10");
    rateInput.value = "42";
    fireEvent.change(rateInput);
    flush();

    await expect.poll(() => env.called("asset.preview").length).toBeGreaterThan(0);
    expect(env.called("asset.write")).toEqual([]);
    expect(env.container.querySelector("[data-dirty]")).not.toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await expect.poll(() => env.called("asset.write").length).toBe(1);
    const written = env.called("asset.write")[0]?.params.json as {
      emitters: { spawn: { rate: number } }[];
    };
    expect(written.emitters[0]?.spawn.rate).toBe(42);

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

test("adds emitters, links and switches sub-emitter target cleanly without leaking old links, prevents cycles, and drives preview RPCs", async () => {
  const env = await setupVfxPanel();

  // Add emitter 1 and emitter 2.
  const addBtn = screen.getByRole("button", { name: "Add Emitter" });
  fireEvent.click(addBtn);
  fireEvent.click(addBtn);
  flush();
  await expect.poll(() => env.container.querySelector('[data-node-id="e2:spawn"]')).not.toBeNull();

  // Link emitter 0 onDeath -> emitter 1, then switch to emitter 2: old edge to emitter 1 must be removed.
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
  await expect
    .poll(() => env.container.querySelectorAll('path[data-kind="onDeath"]').length)
    .toBe(1);

  targetSelect.value = "2";
  fireEvent.change(targetSelect);
  flush();
  await expect
    .poll(() => env.container.querySelector('path[data-edge-id="sub:0:onDeath->2"]'))
    .not.toBeNull();
  expect(env.container.querySelectorAll('path[data-kind="onDeath"]').length).toBe(1);
  expect(targetSelect.value).toBe("2");

  // Selecting emitter 2's Update stage disables emitter 0 to prevent cycles.
  const e2Update = env.container.querySelector('[data-node-id="e2:update"]');
  if (!e2Update) throw new Error("Missing e2:update node");
  fireEvent.click(e2Update);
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
