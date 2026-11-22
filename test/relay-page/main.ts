import { mount, writeProjectFile } from "@icicle-engine/host-browser";

// The relayPageWrite command calls it from outside the page.
Object.assign(globalThis, { writeProjectFile });

await mount(new URL("./game-a.ts", import.meta.url), { appId: "a", inspect: true });
await mount(new URL("./game-b.ts", import.meta.url), { appId: "b", inspect: true });
const canvas = Object.assign(document.createElement("canvas"), { width: 8, height: 4 });
document.body.append(canvas);
await mount(new URL("./game-render.ts", import.meta.url), {
  appId: "render",
  inspect: true,
  canvas,
});
