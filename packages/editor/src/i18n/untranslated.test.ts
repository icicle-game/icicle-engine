import { expect, test } from "vitest";
import { untranslated } from "./untranslated.ts";

const html = (markup: string) => {
  const root = document.createElement("div");
  root.innerHTML = markup;
  return root;
};

test("text and labels outside the pseudo locale's brackets are untranslated", () => {
  const root = html(`
    <h2>[Éñţîţîéš ~~~]</h2>
    <p>Loading</p>
    <button aria-label="Spawn Entity">+</button>
    <input placeholder="[Ƒîĺţéŕ ~~]" title="Filter">
    <img alt="Thumbnail">
  `);
  expect(untranslated(root)).toEqual([
    "Loading",
    'aria-label="Spawn Entity"',
    'title="Filter"',
    'alt="Thumbnail"',
  ]);
});

test("data marked translate=no, text without letters and style sheets are left alone", () => {
  const root = html(`
    <style>.a { color: red }</style>
    <span translate="no">fixture.Spin</span>
    <div translate="no"><input aria-label="translation[0]"><b>crate</b></div>
    <span>· 12 •</span>
    <img alt="">
  `);
  expect(untranslated(root)).toEqual([]);
});

test("a message with data inside or beside it counts only its own text", () => {
  const root = html(`
    <p>[Ŕéɱöṽé <strong translate="no">fixture.Spin</strong> ~~~]</p>
    <pre>[Ţĥé éðîţ Àƥƥ'š ĺàšţ éŕŕöŕ: ~~]
<span translate="no">TypeError: x is undefined</span></pre>
    <p><span translate="no">crate</span> was moved</p>
  `);
  expect(untranslated(root)).toEqual(["was moved"]);
});
