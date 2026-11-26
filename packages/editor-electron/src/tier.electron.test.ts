import { enUS } from "@icicle-engine/editor/messages";
import { expect, onTestFinished, test } from "vitest";
import { editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";
import { outsideProject } from "./test/outside-project.ts";

test("the main process enables unsafe WebGPU by default, disables it when ICICLE_EDITOR_UNSAFE_WEBGPU=0, and the viewport statistics show the Capability Tier", async () => {
  const project = await outsideProject();
  const { editor, page } = await launchEditor({
    project,
    pageQuery: "locale=en-US",
    env: { ICICLE_EDITOR_UNSAFE_WEBGPU: undefined },
  });
  onTestFinished(() => editor.close());

  expect(
    await editor.evaluate(({ app }) => app.commandLine.hasSwitch("enable-unsafe-webgpu")),
  ).toBe(true);
  const ui = editorUi(page);
  await expect
    .poll(() => ui.appShown(), { timeout: 60_000 })
    .toEqual({
      mode: "edit",
      status: "running",
    });
  await ui.menu(enUS.shell.menuView, enUS.commands.viewStats);
  await expect
    .poll(() => ui.stat(enUS.viewport.stats.tier).textContent(), { timeout: 5000 })
    .toMatch(/^T[012]$/);
  await editor.close();

  const off = await launchEditor({
    env: { ICICLE_EDITOR_UNSAFE_WEBGPU: "0" },
  });
  onTestFinished(() => off.editor.close());
  expect(
    await off.editor.evaluate(({ app }) => app.commandLine.hasSwitch("enable-unsafe-webgpu")),
  ).toBe(false);
});
