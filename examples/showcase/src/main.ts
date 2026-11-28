import {
  createInspectionClient,
  startScenePath,
  type UpscaleQuality,
} from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";
import type { ViewMode } from "@icicle-engine/render";

const status = document.querySelector<HTMLParagraphElement>("#status");
const canvas = document.querySelector<HTMLCanvasElement>("#view") ?? undefined;
const upscalerSelect = document.querySelector<HTMLSelectElement>("#upscaler");
const qualitySelect = document.querySelector<HTMLSelectElement>("#quality");
const sharpnessInput = document.querySelector<HTMLInputElement>("#sharpness");
const sharpnessValue = document.querySelector<HTMLSpanElement>("#sharpness-value");
const viewModeSelect = document.querySelector<HTMLSelectElement>("#view-mode");
const show = (text: string) => {
  if (status) status.textContent = text;
};

// Hosts the Project and runs its Game on the start Scene; agents reach it through the Relay.
try {
  const manifest = await openProject({
    canvas: (_, window) => (window === "main" ? canvas : undefined),
  });
  await createInspectionClient(connect()).call("host.create_app", {
    appId: "main",
    mode: "play",
    scene: startScenePath(manifest),
  });
  // A status line from the App itself, which a production build, with no Relay, still has.
  const app = createInspectionClient(connect("main"));

  const applyUpscaling = async () => {
    const backend = upscalerSelect?.value ?? "off";
    const quality = (qualitySelect?.value ?? "quality") as UpscaleQuality;
    const sharpness = Number(sharpnessInput?.value ?? "0.35");
    if (sharpnessValue) sharpnessValue.textContent = sharpness.toFixed(2);
    if (qualitySelect) qualitySelect.disabled = backend === "off";
    if (sharpnessInput) sharpnessInput.disabled = backend === "off";
    if (backend === "off") {
      await app.call("render.set_upscaling", { window: "main", enabled: false });
      return;
    }
    await app.call("render.set_upscaling", {
      window: "main",
      enabled: true,
      backend: backend as "auto" | "wgsl-fsr" | "wgsl-fsr1",
      quality,
      sharpness,
    });
  };

  const applyViewMode = async () => {
    const mode = (viewModeSelect?.value ?? "lit") as ViewMode;
    await app.call("render.set_view_mode", { window: "main", mode });
  };

  upscalerSelect?.addEventListener(
    "change",
    () => void applyUpscaling().catch((e) => show(String(e))),
  );
  qualitySelect?.addEventListener(
    "change",
    () => void applyUpscaling().catch((e) => show(String(e))),
  );
  sharpnessInput?.addEventListener(
    "input",
    () => void applyUpscaling().catch((e) => show(String(e))),
  );
  viewModeSelect?.addEventListener(
    "change",
    () => void applyViewMode().catch((e) => show(String(e))),
  );
  if (qualitySelect) qualitySelect.disabled = true;
  if (sharpnessInput) sharpnessInput.disabled = true;

  const report = async () => {
    const [{ frame, counters }, info] = await Promise.all([
      app.call("perf.read", {
        names: ["icicle.render.instances", "icicle.render.sprites"],
      }),
      app.call("render.view_info", {}),
    ]);
    const { "icicle.render.instances": instances, "icicle.render.sprites": sprites } = counters;
    const mainView = info.views.find((v) => v.window === "main");
    const display = mainView ? `${mainView.viewport[2]}x${mainView.viewport[3]}` : "";
    const upscaleText = mainView?.upscaler
      ? `, upscale: ${mainView.upscaler.backend} (${mainView.upscaler.quality}, ${mainView.renderSize?.[0]}x${mainView.renderSize?.[1]} -> ${display})`
      : display
        ? `, native ${display}`
        : "";
    show(`Running: frame ${frame}, ${instances} instances, ${sprites} sprites${upscaleText}.`);
  };
  await report();
  setInterval(() => void report().catch((e) => show(String(e))), 500);
} catch (e) {
  show(String(e));
  throw e;
}
