import {
  createInspectionClient,
  type JsonObject,
  startScenePath,
} from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";
import type { ViewMode } from "@icicle-engine/render";

const status = document.querySelector<HTMLParagraphElement>("#status");
const canvas = document.querySelector<HTMLCanvasElement>("#view") ?? undefined;
const giButton = document.querySelector<HTMLButtonElement>("#toggle-gi");
const modeButtons = Array.from(document.querySelectorAll<HTMLButtonElement>("button[data-mode]"));
const show = (text: string) => {
  if (status) status.textContent = text;
};

try {
  const manifest = await openProject({
    canvas: (_, window) => (window === "main" ? canvas : undefined),
  });
  await createInspectionClient(connect()).call("host.create_app", {
    appId: "main",
    mode: "play",
    scene: startScenePath(manifest),
  });

  const app = createInspectionClient(connect("main"));
  let giEnabled = true;

  for (const button of modeButtons) {
    button.addEventListener("click", () => {
      const mode = button.dataset.mode as ViewMode;
      for (const b of modeButtons) b.classList.toggle("active", b === button);
      void app.call("render.set_view_mode", { mode }).catch((e) => show(String(e)));
    });
  }

  giButton?.addEventListener("click", () => {
    void (async () => {
      const { resources } = await app.call("world.get_resources", {
        resources: ["icicle.GlobalIllumination"],
      });
      const current = (resources["icicle.GlobalIllumination"] ?? {}) as JsonObject;
      giEnabled = !giEnabled;
      giButton.textContent = `GI: ${giEnabled ? "ON" : "OFF"}`;
      giButton.classList.toggle("active", giEnabled);
      await app.call("world.insert_resources", {
        resources: {
          "icicle.GlobalIllumination": { ...current, enabled: giEnabled },
        },
      });
    })().catch((e) => show(String(e)));
  });

  const report = async () => {
    const stats = await app.call("gi.stats", {});
    const sdfKb = (stats.meshSdf.bytesUsed / 1024).toFixed(1);
    show(
      `GI ${stats.enabled ? "ON" : "OFF"} (${stats.preset}) | cascades ${stats.cascadeCount} | ` +
        `probes ${stats.totalProbes} (${stats.probeDims.join("x")}) | rays/probe ${stats.raysPerProbe} | ` +
        `SDF ${stats.sdfResolution}^3, meshSDF ${sdfKb} KB | giFrame ${stats.frameIndex}`,
    );
  };
  await report();
  setInterval(() => void report().catch((e) => show(String(e))), 500);
} catch (e) {
  show(String(e));
  throw e;
}
