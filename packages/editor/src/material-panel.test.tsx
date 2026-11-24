import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { attachKeymap } from "./keymap.ts";
import { focusedMaterialEditor, MaterialPanel } from "./material-panel.tsx";
import { state } from "./state.ts";
import { materialApp, red, stopMaterialApps } from "./test/material-app.ts";

afterEach(() => {
  cleanup();
  stopMaterialApps();
});

/** The Material editor of `m.imaterial` in a panel, once its preview shows; the World's Undo stack is a spy. */
async function showMaterial() {
  const of = await materialApp();
  const undo = { undoable: () => true, redoable: () => true, undo: vi.fn(), redo: vi.fn() };
  const session = { ...of.session, undo } as unknown as Session;
  render(() => (
    <>
      <section data-panel="tree">
        <button type="button">tree row</button>
      </section>
      <section data-panel="assets">
        <MaterialPanel path="m.imaterial" sessions={{ edit: session, others: () => [] }} />
      </section>
    </>
  ));
  await expect
    .poll(() => screen.queryByRole("img", { name: "Preview of m.imaterial" }))
    .not.toBeNull();
  await expect.poll(() => document.querySelector("[data-param]")).not.toBeNull();
  flush();
  return { ...of, session, undo };
}

const writes = (of: { called: (method: string) => { params: { [key: string]: unknown } }[] }) =>
  of.called("asset.write").map((c) => c.params.json);

test("a Material shows its preview, a color picker for a color, an asset field for a texture, and dims what is not evaluated", async () => {
  await showMaterial();
  expect(screen.getByRole("button", { name: "baseColorFactor color" })).toBeTruthy();
  expect((screen.getByLabelText("baseColorTexture") as HTMLInputElement).placeholder).toBe(
    "icicle.texture:…",
  );
  const dimmed = document.querySelector('[data-param="anisotropyStrength"]') as HTMLElement;
  expect(dimmed.dataset.unevaluated).toBe("");
  expect(dimmed.title).toMatch(/Not evaluated yet/);
  expect(
    document.querySelector('[data-param="metallicFactor"]')?.hasAttribute("data-unevaluated"),
  ).toBe(false);
  // A param the file leaves out shows its default.
  expect((screen.getByLabelText("metallicFactor") as HTMLInputElement).value).toBe("1");
  const models = screen.getByRole("combobox", { name: "Shading Model" }) as HTMLSelectElement;
  expect([...models.options].map((o) => o.value)).toEqual(["icicle.pbr@1", "icicle.toon@1"]);
  expect(models.value).toBe("icicle.pbr@1");
});

test("a drag of the hue slider previews each tick and writes the file once, when the slide ends", async () => {
  const of = await showMaterial();
  fireEvent.click(screen.getByRole("button", { name: "baseColorFactor color" }));
  flush();
  const hue = screen.getByRole("slider", { name: "Hue" }) as HTMLInputElement;
  for (const h of [30, 60, 90, 120]) {
    hue.value = `${h}`;
    fireEvent.input(hue);
    flush();
    await new Promise((resolve) => setTimeout(resolve, 2));
  }
  await expect.poll(() => of.called("asset.preview").length).toBeGreaterThan(0);
  expect(writes(of)).toEqual([]);
  fireEvent.change(hue);
  await expect.poll(() => writes(of).length).toBe(1);
  const [written] = writes(of) as { params: { baseColorFactor: number[] } }[];
  // Hue 120 of red: green.
  expect(written?.params.baseColorFactor.map((c) => Math.round(c * 100) / 100)).toEqual([
    0, 1, 0, 1,
  ]);
  expect(of.called("asset.preview").at(-1)?.params.json).toEqual(written);
});

/** Undo and Redo as the Editor runs them, by keys in the document. */
function keys(session: Session) {
  const commands = createEditorCommands({
    apps: {
      session: () => session,
      edit: () => session,
      shown: () => "edit",
      apps: () => [],
    },
    focusedMaterial: () => focusedMaterialEditor(document),
    dock: {},
    mac: false,
    keyOverrides: state({}),
    report: (e: Error) => {
      throw e;
    },
  } as unknown as CommandContext);
  return attachKeymap(document, commands, false, () => "edit");
}
const modZ = (target: Element) => {
  fireEvent.keyDown(target, { key: "z", code: "KeyZ", ctrlKey: true });
};

test("Mod+Z in the Material editor writes the document before its last change back, leaving the World's Undo be; in the tree it undoes the World", async () => {
  const of = await showMaterial();
  const detach = keys(of.session);
  const doubleSided = screen.getByRole("checkbox", { name: "doubleSided" });
  fireEvent.click(doubleSided);
  await expect.poll(() => writes(of).length).toBe(1);
  doubleSided.focus();
  modZ(doubleSided);
  await expect.poll(() => writes(of).length).toBe(2);
  expect(writes(of)[1]).toEqual(red);
  expect(of.undo.undo).not.toHaveBeenCalled();
  const row = screen.getByRole("button", { name: "tree row" });
  row.focus();
  modZ(row);
  expect(of.undo.undo).toHaveBeenCalledOnce();
  expect(writes(of).length).toBe(2);
  detach();
});

test("switching to toon keeps the base color and texture and drops what only pbr has, in one write", async () => {
  const of = await materialApp({
    "m.imaterial": JSON.stringify({
      shadingModel: "icicle.pbr@1",
      params: {
        baseColorFactor: [1, 0, 0, 1],
        baseColorTexture: "icicle.texture:a.png",
        metallicFactor: 0.5,
      },
    }),
  });
  render(() => (
    <MaterialPanel path="m.imaterial" sessions={{ edit: of.session, others: () => [] }} />
  ));
  const models = await vi.waitFor(() => {
    const select = screen.getByRole("combobox", { name: "Shading Model" }) as HTMLSelectElement;
    if (select.options.length < 2) throw new Error("No Shading Models yet.");
    return select;
  });
  models.value = "icicle.toon@1";
  fireEvent.change(models);
  await expect.poll(() => writes(of).length).toBe(1);
  expect(writes(of)).toEqual([
    {
      shadingModel: "icicle.toon@1",
      params: { baseColorFactor: [1, 0, 0, 1], baseColorTexture: "icicle.texture:a.png" },
    },
  ]);
  await expect.poll(() => document.querySelector('[data-param="shadeColorFactor"]')).not.toBeNull();
});
