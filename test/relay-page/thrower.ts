/** Fails as it loads, and so does the Game that imports it. */
export const loaded: boolean = (() => {
  throw new Error("the thrower module failed");
})();
