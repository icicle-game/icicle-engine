/**
 * Text under `root` cut off at the bottom: each element without child elements, laid out as a
 * box, whose own text is taller than the box (`scrollHeight > clientHeight + 1`). Inline elements,
 * elements hidden or only for screen readers (a 1px box), and those marked `translate="no"` are
 * skipped.
 *
 * Self-contained, so a test can run it in a page by its source: `locator.evaluate(clipped)`.
 */
export function clipped(root: Element): string[] {
  const found: string[] = [];
  for (const element of [root, ...root.querySelectorAll("*")]) {
    if (element.childElementCount > 0 || element.closest('[translate="no"]')) continue;
    const text = element.textContent?.trim();
    // Inline and hidden elements have no box: their sizes are 0.
    if (!text || element.clientWidth <= 1 || element.clientHeight <= 1) continue;
    if (element.scrollHeight > element.clientHeight + 1) found.push(text);
  }
  return found;
}
