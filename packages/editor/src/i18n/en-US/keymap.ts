/** The Keymap: the user's own chords for Editor Commands. */
export const keymap = {
  invalidEntries: (p: { count: number }): string =>
    `${p.count} entries in keymap.toml aren't key combinations and were left out.`,
};
