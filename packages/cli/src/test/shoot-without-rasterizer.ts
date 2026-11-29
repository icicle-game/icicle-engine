// Shoots the demo's Glacier default state on a Node Host with no glyph rasterizer, so every glyph is the
// 5x7 fallback: `node shoot-without-rasterizer.ts <outDir> <software|hardware>`.
import { nodeHost } from "@icicle-engine/host-node";
import { demoProject, shootEditor } from "../editor-shot.ts";

const [out = ".", adapter = "software"] = process.argv.slice(2);
await shootEditor({
  project: demoProject,
  out,
  themes: ["glacier"],
  states: ["default"],
  width: 960,
  height: 540,
  host: nodeHost({ adapter: adapter === "hardware" ? "hardware" : "software", root: out }),
});
