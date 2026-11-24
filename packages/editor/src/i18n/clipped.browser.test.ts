// Clipping as Chromium lays it out.
import { afterEach, expect, test } from "vitest";
import { clipped } from "./clipped.ts";

afterEach(() => {
  document.body.replaceChildren();
});

function page(html: string): Element {
  const root = document.createElement("div");
  root.style.cssText = "width: 120px; font: 12px / 18px sans-serif";
  root.innerHTML = html;
  document.body.append(root);
  return root;
}

const box = "height: 18px; overflow: hidden";
const long = "一二三四五六七八九十一二三四五六七八九十";

test("two lines of text in a box one line high are clipped", () => {
  const root = page(`<div style="${box}">${long}</div>`);
  expect(clipped(root)).toEqual([long]);
});

test("one line of text in a box one line high is not clipped", () => {
  const root = page(`<div style="${box}">一二三</div>`);
  expect(clipped(root)).toEqual([]);
});

test("inline, untranslated and hidden elements are skipped", () => {
  const root = page(`
    <span style="${box}">${long}</span>
    <div style="${box}" translate="no">${long}</div>
    <div translate="no"><div style="${box}">${long}</div></div>
    <div style="${box}; display: none">${long}</div>
  `);
  expect(clipped(root)).toEqual([]);
});

test("text only for screen readers, in a 1px box, is skipped", () => {
  const root = page(`
    <div style="position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%)">
      ${long}
    </div>
  `);
  expect(clipped(root)).toEqual([]);
});
