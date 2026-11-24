import { createInspectionClient, startScenePath } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";

const status = document.querySelector<HTMLParagraphElement>("#status");
const canvas = document.querySelector<HTMLCanvasElement>("#view") ?? undefined;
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
  const report = async () => {
    const { frame, counters } = await app.call("perf.read", {
      names: ["icicle.render.instances", "icicle.render.sprites"],
    });
    const { "icicle.render.instances": instances, "icicle.render.sprites": sprites } = counters;
    show(`Running: frame ${frame}, ${instances} instances, ${sprites} sprites.`);
  };
  await report();
  setInterval(() => void report().catch((e) => show(String(e))), 500);
} catch (e) {
  show(String(e));
  throw e;
}
