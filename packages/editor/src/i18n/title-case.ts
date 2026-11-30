/** Articles, coordinating conjunctions and prepositions of up to four letters. */
const minorWords = new Set(
  "a an the and but or nor so yet as at by for from in into of off on onto to via with".split(" "),
);

/** The named places of the Editor and the type names of Components and Assets, capitalized inside a sentence too. */
const properNames = [
  "Animation Clip",
  "Animation Player",
  "Asset Browser",
  "Assets",
  "Command Palette",
  "Console",
  "Game View",
  "Game",
  "Hierarchy",
  "Inspector",
  "Profiler",
  "Settings",
  "Start Screen",
  "Theme Editor",
  "Timeline",
  "VFX Graph",
  "Viewport",
];

const words = (text: string) =>
  text
    .split(/[\s—·]+/)
    .map((word) => word.replace(/^[(“]+|[).,:;”…]+$/g, ""))
    .filter((word) => /^[A-Za-z]/.test(word));

const capitalized = (word: string) => /^[A-Z]/.test(word);
/** An acronym (GPU, UI) or the product name, which keep their own case anywhere. */
const ownCase = (word: string) => /^[A-Z0-9]{2,}s?$/.test(word) || word === "icicle";

/**
 * Whether a name is in Title Case: the first and last words and every other word capitalized,
 * except articles, coordinating conjunctions and short prepositions, which are lowercase; both
 * sides of a hyphen capitalized.
 */
export function isTitleCase(title: string): boolean {
  const all = words(title);
  return all.every((word, i) => {
    if (ownCase(word)) return true;
    if (word.includes("-")) return word.split("-").every(capitalized);
    const minor = minorWords.has(word.toLowerCase()) && i > 0 && i < all.length - 1;
    return minor ? word === word.toLowerCase() : capitalized(word);
  });
}

/**
 * Whether each sentence of a text is in Sentence case: only its first word, the Editor's named
 * places, acronyms and quoted names capitalized.
 */
export function isSentenceCase(text: string): boolean {
  return text
    .replace(/“[^”]*”/g, "“”")
    .split(/(?<=[.?]) +/)
    .every(isOneSentenceCase);
}

function isOneSentenceCase(sentence: string): boolean {
  let rest = sentence;
  for (const name of properNames) rest = rest.replaceAll(name, "");
  const [first, ...others] = words(rest);
  const startsRight = /^[“\d]/.test(sentence) || (first !== undefined && capitalized(first));
  return startsRight && others.every((word) => ownCase(word) || !capitalized(word));
}
