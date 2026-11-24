/**
 * The Game view: the panel that shows the Play App's `main` Window, apart from the viewport. It
 * never picks; with the focus in it, only global commands take keys.
 */

/**
 * The element that holds the Play App's `main` canvas. Neither Solid nor the Dock ever makes it
 * again: the Game view panel only shows it, and a canvas the Host has handed to an App cannot be
 * made again.
 */
export function gameView(doc: Document): HTMLDivElement {
  const element = doc.createElement("div");
  element.className = "icicle-game";
  return element;
}
