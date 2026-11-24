/**
 * What under `root` the pseudo locale did not reach: each element's own text and each labelling
 * attribute that has letters but no brackets around it. Data marked `translate="no"` is skipped,
 * so a message may hold data inside it or beside it.
 *
 * Self-contained, so a test can run it in a page by its source: `locator.evaluate(untranslated)`.
 */
export function untranslated(root: Element): string[] {
  const attributes = ["aria-label", "aria-description", "aria-valuetext", "title", "placeholder"];
  const letters = /\p{L}/u;
  const bracketed = (text: string) => text.startsWith("[") && text.endsWith("]");
  const found: string[] = [];
  for (const element of [root, ...root.querySelectorAll("*")]) {
    if (element.closest('[translate="no"], style, script')) continue;
    // Its own text nodes: each child element is checked for itself.
    const text = [...element.childNodes]
      .filter((node) => node.nodeType === 3)
      .map((node) => node.textContent)
      .join("")
      .trim();
    if (letters.test(text) && !bracketed(text)) found.push(text);
    for (const name of [...attributes, ...(element.localName === "img" ? ["alt"] : [])]) {
      const value = element.getAttribute(name)?.trim();
      if (value && letters.test(value) && !bracketed(value)) found.push(`${name}="${value}"`);
    }
  }
  return found;
}
