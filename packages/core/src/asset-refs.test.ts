import { expect, test } from "vitest";
import { documentRefs, rewriteRefs } from "./asset-refs.ts";

const scene = `# The hero's scene
format = "icicle.scene@1"

[[entities]]
id = "hero"
components."icicle.MeshRenderer" = { mesh = "icicle.mesh:models/hero.vrm#mesh/Body",   material = '' }

[[entities]]
id = "ground"   # stays
components."game.Look" = { skin = 'icicle.texture:models/hero.vrm', other = "icicle.texture:models/hero.vrm.png" }
`;

test("documentRefs lists each reference string in a TOML or JSON document's values once, skipping empty and anonymous ones", () => {
  expect(documentRefs(scene)).toEqual([
    "icicle.mesh:models/hero.vrm#mesh/Body",
    "icicle.texture:models/hero.vrm",
    "icicle.texture:models/hero.vrm.png",
  ]);
  expect(
    documentRefs(
      '{ "a": ["game.text:a.txt", "game.text:#inline/1", "not a ref: x", "game.text:a.txt"] }',
    ),
  ).toEqual(["game.text:a.txt"]);
});

test("rewriteRefs replaces the moved file's references in the text itself, keeping every other byte", () => {
  const moved = (file: string) => (file === "models/hero.vrm" ? "chars/hero.vrm" : undefined);
  expect(rewriteRefs(scene, moved)).toBe(
    scene
      .replace('"icicle.mesh:models/hero.vrm#mesh/Body"', '"icicle.mesh:chars/hero.vrm#mesh/Body"')
      .replace("'icicle.texture:models/hero.vrm'", "'icicle.texture:chars/hero.vrm'"),
  );
  expect(rewriteRefs(scene, () => undefined)).toBeUndefined();
});

test("rewriteRefs writes a reference to a moved file in its canonical form", () => {
  expect(
    rewriteRefs('a = "game.text:./x//a.txt"\n', (f) => (f === "x/a.txt" ? "y.txt" : undefined)),
  ).toBe('a = "game.text:y.txt"\n');
});

test("rewriteRefs fails when replacing the text would change more than the references", () => {
  const text = 'a = "game.text:a.txt"\nb = """\nsee "game.text:a.txt"\n"""\n';
  expect(() => rewriteRefs(text, () => "b.txt")).toThrow(
    "replacing its references would change other values",
  );
});
