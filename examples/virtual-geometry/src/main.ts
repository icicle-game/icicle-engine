import { createInspectionClient, startScenePath } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";
import type { ViewMode } from "@icicle-engine/render";

const status = document.querySelector<HTMLParagraphElement>("#status");
const canvas = document.querySelector<HTMLCanvasElement>("#view") ?? undefined;
const pathButton = document.querySelector<HTMLButtonElement>("#toggle-path");
const modeButtons = Array.from(document.querySelectorAll<HTMLButtonElement>("button[data-mode]"));
const upscaleButtons = Array.from(
  document.querySelectorAll<HTMLButtonElement>("button[data-upscale]"),
);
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
  let currentPath: "icicle.visibilityBuffer" | "icicle.forwardPlus" = "icicle.visibilityBuffer";
  let currentMode: ViewMode = "lit";
  let currentUpscale = "none";

  for (const button of modeButtons) {
    button.addEventListener("click", () => {
      const mode = button.dataset.mode as ViewMode;
      currentMode = mode;
      for (const b of modeButtons) b.classList.toggle("active", b === button);
      void app.call("render.set_view_mode", { mode }).catch((e) => show(String(e)));
    });
  }

  for (const button of upscaleButtons) {
    button.addEventListener("click", () => {
      const backend = button.dataset.upscale ?? "none";
      currentUpscale = backend;
      for (const b of upscaleButtons) b.classList.toggle("active", b === button);
      const params =
        backend === "none"
          ? { enabled: false }
          : {
              enabled: true,
              backend: backend as "wgsl-fsr" | "wgsl-fsr1",
              quality: "quality" as const,
            };
      void app.call("render.set_upscaling", params).catch((e) => show(String(e)));
    });
  }

  pathButton?.addEventListener("click", () => {
    currentPath =
      currentPath === "icicle.visibilityBuffer" ? "icicle.forwardPlus" : "icicle.visibilityBuffer";
    pathButton.textContent = `Path: ${currentPath}`;
    void app
      .call("world.mutate_components", {
        entity: "camera",
        components: { "icicle.Camera": { path: currentPath } },
      })
      .catch((e) => show(String(e)));
  });

  const report = async () => {
    const [{ frame, counters }, residency] = await Promise.all([
      app.call("perf.read", { names: ["icicle.render.instances"] }),
      app.call("render.residency", {}),
    ]);
    const instances = counters["icicle.render.instances"] ?? 0;
    const pages = residency.streaming?.pages;
    const pageStr = pages
      ? ` | pages ${pages.resident}/${pages.total} (pinned ${pages.pinned})`
      : "";
    show(
      `frame ${frame} | ${instances} VG instances${pageStr} | path ${currentPath} | mode ${currentMode} | upscale ${currentUpscale}`,
    );
  };
  await report();
  setInterval(() => void report().catch((e) => show(String(e))), 500);
} catch (e) {
  show(String(e));
  throw e;
}
