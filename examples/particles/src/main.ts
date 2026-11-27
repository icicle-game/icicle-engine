import { createInspectionClient, startScenePath } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";
import type { ViewMode } from "@icicle-engine/render";

const status = document.querySelector<HTMLParagraphElement>("#status");
const canvas = document.querySelector<HTMLCanvasElement>("#view") ?? undefined;
const burstFountainBtn = document.querySelector<HTMLButtonElement>("#burst-fountain");
const burstDebrisBtn = document.querySelector<HTMLButtonElement>("#burst-debris");
const pauseBtn = document.querySelector<HTMLButtonElement>("#toggle-pause");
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
  let paused = false;

  burstFountainBtn?.addEventListener("click", () => {
    void app
      .call("particles.burst", { entity: "fountain", emitter: "sparks", count: 64 })
      .catch((e) => show(String(e)));
  });

  burstDebrisBtn?.addEventListener("click", () => {
    void app.call("particles.burst", { entity: "debris", count: 24 }).catch((e) => show(String(e)));
  });

  pauseBtn?.addEventListener("click", () => {
    paused = !paused;
    pauseBtn.textContent = paused ? "Resume" : "Pause";
    pauseBtn.classList.toggle("active", paused);
    void app.call(paused ? "app.pause" : "app.resume", {}).catch((e) => show(String(e)));
  });

  for (const button of modeButtons) {
    button.addEventListener("click", () => {
      const mode = button.dataset.mode as ViewMode;
      for (const b of modeButtons) b.classList.toggle("active", b === button);
      void app.call("render.set_view_mode", { mode }).catch((e) => show(String(e)));
    });
  }

  const report = async () => {
    const [stats, perf] = await Promise.all([
      app.call("particles.stats", { readback: true }),
      app.call("perf.read", {
        names: [
          "icicle.particles.emitters",
          "icicle.particles.capacity",
          "icicle.particles.spawned",
          "icicle.particles.draws",
        ],
      }),
    ]);
    let alive = 0;
    for (const sys of stats.details) {
      for (const em of sys.emitters) alive += em.alive ?? 0;
    }
    const gpuKb = (stats.gpuBytes / 1024).toFixed(1);
    show(
      `frame ${perf.frame} | ${stats.systems} systems, ${stats.emitters} emitters, ` +
        `${alive}/${stats.totalCapacity} alive | draws ${perf.counters["icicle.particles.draws"] ?? 0} | ` +
        `forces ${stats.forceFields} | arena ${gpuKb} KB`,
    );
  };
  await report();
  setInterval(() => void report().catch((e) => show(String(e))), 500);
} catch (e) {
  show(String(e));
  throw e;
}
