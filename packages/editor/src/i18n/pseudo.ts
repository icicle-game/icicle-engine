import { type LaidOutUiNode, layoutUiText, type UiNode, type UiText } from "@icicle-engine/ui";

const plain = "AaBbCcDdEeGgHhIiJjKkLlMmNnOoPpRrSsTtUuWwYyZz";
const accented = "ÁáƁƀÇçÐðÉéĜĝĤĥÍíĴĵĶķĻļṀɱÑñÓóƤƥŔŕŠšŢţÚúŴŵÝýŽž";
const accent = new Map([...plain].map((c, i) => [c, accented[i] as string]));

/** The CJK ideograph U+6C49, escaped so Han characters stay in the zh-CN catalog only. */
const han = "\u6c49";

/** Brackets the text and pads it with 30% more CJK glyphs, so clipping and missed text show. */
const wrap = (text: string) => `［${text}${han.repeat(Math.ceil((text.length * 3) / 10))}］`;

/**
 * The en-XA catalog: every letter of a string message accented, every message bracketed and
 * padded. A function message is only bracketed and padded, so its parameter values stay as given.
 */
export function pseudoLocalize<M extends Record<string, Record<string, unknown>>>(messages: M): M {
  const pseudo = (message: unknown) =>
    typeof message === "function"
      ? (...args: unknown[]) => wrap(message(...args))
      : wrap([...(message as string)].map((c) => accent.get(c) ?? c).join(""));
  return Object.fromEntries(
    Object.entries(messages).map(([section, keys]) => [
      section,
      Object.fromEntries(Object.entries(keys).map(([key, m]) => [key, pseudo(m)])),
    ]),
  ) as M;
}

/** Marks a text as data the Editor shows as it is, such as an Entity or file name. */
export function verbatim(text: UiText): UiText {
  return { ...text, verbatim: true };
}

/**
 * The texts of a laid-out tree whose lines are taller than their box, or reach past the clip
 * around it, so a line is cut off; text cut short with an ellipsis is laid out as designed.
 */
export function clipped(
  laid: readonly LaidOutUiNode[],
  engine: Parameters<typeof layoutUiText>[0],
  locale?: string,
): string[] {
  return laid.flatMap(({ node: { text }, contentY, contentWidth, contentHeight, clipRect }) => {
    if (!text) return [];
    const wraps = text.wrap === "word" || text.wrap === "anywhere" || text.maxLines !== undefined;
    const { height } = layoutUiText(engine, text, wraps ? contentWidth : undefined, locale);
    const cut =
      height > contentHeight + 0.5 ||
      (clipRect !== null &&
        (contentY < clipRect.y - 0.5 || contentY + height > clipRect.y + clipRect.height + 0.5));
    const content =
      typeof text.content === "string" ? text.content : text.content.map((s) => s.text).join("");
    return cut ? [content] : [];
  });
}

/**
 * The texts in a tree built in en-XA that did not come from the catalog: neither bracketed by
 * the pseudo-locale nor marked verbatim.
 */
export function untranslated(root: UiNode): string[] {
  const found: string[] = [];
  const visit = (node: UiNode) => {
    const shown = node.text?.verbatim ? undefined : node.text?.content;
    for (const t of [shown, node.textInput?.placeholder]) {
      const content = typeof t === "object" ? t.map((span) => span.text).join("") : t;
      if (content && !content.startsWith("［")) found.push(content);
    }
    for (const child of node.children ?? []) visit(child);
  };
  visit(root);
  return found;
}
