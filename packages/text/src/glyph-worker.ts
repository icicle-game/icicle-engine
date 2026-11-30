// A Worker that loads the Text Engine and posts the glyph golden it computes, or the error.
import { loadTextEngine } from "./engine.ts";
import { glyphGolden } from "./glyph-golden.ts";

try {
  postMessage({ golden: await glyphGolden(await loadTextEngine()) });
} catch (error) {
  postMessage({ error: String(error) });
}
