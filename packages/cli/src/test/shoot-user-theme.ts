// Shoots the demo Project's Editor in the Themes named, with the user Themes of a config directory:
// `node shoot-user-theme.ts <configDir> <outDir> <adapter> <themeId>...`.
import { createUserPreferenceStore } from "@icicle-engine/node-io";
import { demoProject, shootEditor } from "../editor-shot.ts";

const [config = "", out = "", adapter, ...themes] = process.argv.slice(2);
const shots = await shootEditor({
  project: demoProject,
  out,
  themes,
  states: ["default"],
  width: 320,
  height: 180,
  adapter: adapter === "hardware" ? "hardware" : "software",
  root: out,
  preferences: createUserPreferenceStore(config),
});
process.stdout.write(JSON.stringify(shots));
