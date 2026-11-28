import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";

const status = document.querySelector<HTMLParagraphElement>("#status");
const canvas = document.querySelector<HTMLCanvasElement>("#view") ?? undefined;
const show = (text: string) => {
  if (status) status.textContent = text;
};

try {
  await openProject({
    canvas: (_, window) => (window === "main" ? canvas : undefined),
  });
  await createInspectionClient(connect()).call("host.create_app", {
    appId: "main",
    mode: "play",
  });
  const app = createInspectionClient(connect("main"));

  const report = async () => {
    const [{ frame }, info] = await Promise.all([
      app.call("perf.read", { names: [] }),
      app.call("render.view_info", {}),
    ]);
    const main3d = info.views.find((v) => v.window === "main" && v.path === "icicle.forwardPlus");
    const upscale = main3d?.upscaler
      ? `${main3d.upscaler.backend} (${main3d.upscaler.quality}, ${main3d.renderSize?.[0]}x${main3d.renderSize?.[1]} -> ${main3d.viewport[2]}x${main3d.viewport[3]})`
      : "off";
    show(`Engine UI + Upscale | frame ${frame} | upscale: ${upscale}`);
  };
  await report();
  setInterval(() => void report().catch((e) => show(String(e))), 500);
} catch (e) {
  show(String(e));
  throw e;
}
