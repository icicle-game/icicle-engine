import { type layoutUiText, type UiNode, type UiText, UiTree } from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { clipped, pseudoLocalize, untranslated, verbatim } from "./pseudo.ts";

const messages = {
  shell: {
    idle: "Idle",
    importing: ({ done, total }: { done: number; total: number }): string =>
      `Importing ${done} of ${total}`,
  },
};

test("a string message gets accented letters, 30% padding and brackets", () => {
  expect(pseudoLocalize(messages).shell.idle).toBe("［Íðļé汉汉］");
  expect(pseudoLocalize({ s: { k: "Snap to Grid" } }).s.k).toBe("［Šñáƥ ţó Ĝŕíð汉汉汉汉］");
});

test("a function message keeps its parameter values and is only wrapped and padded", () => {
  expect(pseudoLocalize(messages).shell.importing({ done: 3, total: 12 })).toBe(
    "［Importing 3 of 12汉汉汉汉汉汉］",
  );
});

const style = {} as UiText["style"];
const node = (text: UiText): UiNode => ({ text });
const plain = (content: string): UiNode => node({ content, style });

test("untranslated lists the texts that neither came from the pseudo-localized catalog nor are marked verbatim", () => {
  const tree: UiNode = {
    children: [
      plain("［Íðļé汉汉］"),
      plain("Hard-coded"),
      { textInput: { value: "typed by the user", placeholder: "Filter entities" } },
      { children: [{ portal: { anchor: "x" } as never, children: [plain("Nested")] }] },
      node(verbatim({ content: "main.scene.toml", style })),
      node({ content: "Camera", style }),
    ],
  };
  expect(untranslated(tree)).toEqual(["Hard-coded", "Filter entities", "Nested", "Camera"]);
});

/** Every character 5 px wide, each line as tall as the style's line height. */
const engine: Parameters<typeof layoutUiText>[0] = {
  layout(content, style, options) {
    const width = String(content).length * 5;
    const lineCount = options?.maxWidth ? Math.max(1, Math.ceil(width / options.maxWidth)) : 1;
    const height = lineCount * (style.lineHeight ?? style.size);
    return { width, height, lineCount, minContentWidth: 5, maxContentWidth: width } as never;
  },
};
const line = (content: string): UiText => ({
  content,
  style: { family: "ui", size: 12, lineHeight: 16 },
});

test("clipped lists the texts whose lines are taller than their box or than the clip around it", () => {
  const tree = new UiTree(
    {
      style: { width: 400, height: 300, flexDirection: "column", alignItems: "start" },
      children: [
        { text: line("Fits"), style: {} },
        { text: line("Too short a box"), style: { height: 10 } },
        {
          text: { ...line("Wraps to three lines in 60 px"), wrap: "word" },
          style: { width: 60, height: 32 },
        },
        { style: { height: 8, overflow: "clip" }, children: [{ text: line("Cut by its parent") }] },
      ],
    },
    400,
    300,
  );
  expect(clipped(tree.layout(engine), engine)).toEqual([
    "Too short a box",
    "Wraps to three lines in 60 px",
    "Cut by its parent",
  ]);
});
