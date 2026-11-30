/** A place a line may start: a UTF-16 index into the text, and whether the line must end there. */
export interface LineBreak {
  readonly index: number;
  readonly required: boolean;
}

const codes = (s: string): ReadonlySet<number> =>
  new Set([...s].map((c) => c.codePointAt(0) as number));

/** Never start a line. */
const noStart = codes(
  "、。，．：；！？）］｝〉》」』】〕〗〙〛’”…‥ー々〻・％ぁぃぅぇぉっゃゅょゎァィゥェォッャュョヮヵヶ)]}.,:;!?%",
);
/** Never end a line. */
const noEnd = codes("（［｛〈《「『【〔〖〘〚‘“([{");
/** Punctuation that is CJK in Chinese text, where it takes the CJK Face. */
const zhPunctuation = codes("“”‘’…—·");

const space = (cp: number): boolean => cp === 0x20 || cp === 0x09;
const newline = (cp: number): boolean => cp === 0x0a || cp === 0x2028;
const letter = (cp: number): boolean => /\p{L}/u.test(String.fromCodePoint(cp));
const hyphen = (cp: number): boolean => cp === 0x2d || cp === 0x2010;

/** Han, kana, Hangul, CJK symbols and punctuation, and fullwidth forms. */
function cjk(cp: number): boolean {
  return (
    (cp >= 0x1100 && cp <= 0x11ff) ||
    (cp >= 0x2e80 && cp <= 0x9fff) ||
    (cp >= 0xa960 && cp <= 0xa97f) ||
    (cp >= 0xac00 && cp <= 0xd7ff) ||
    (cp >= 0xf900 && cp <= 0xfaff) ||
    (cp >= 0xfe30 && cp <= 0xfe4f) ||
    (cp >= 0xff00 && cp <= 0xffef) ||
    (cp >= 0x20000 && cp <= 0x3ffff)
  );
}

/**
 * The break opportunities of the text in order, by a subset of UAX #14:
 * - a line must end after `\n`, `\r\n` and U+2028;
 * - it may end after a run of spaces, after `-` or U+2010 that follows a letter, and between two
 *   CJK characters or a CJK character and a letter or digit;
 * - except before the closing punctuation in `noStart` or after the opening one in `noEnd`.
 *
 * With a `zh` `lang`, `“”‘’…—·` count as CJK next to CJK characters, as they take the CJK Face
 * there; next to letters they stay Latin punctuation, so `You’re` holds together.
 */
export function lineBreaks(text: string, lang?: string): readonly LineBreak[] {
  const zh = lang?.toLowerCase().startsWith("zh") === true;
  const wide = (cp: number): boolean => cjk(cp) || (zh && zhPunctuation.has(cp));
  const word = (cp: number): boolean => !wide(cp) && /[\p{L}\p{N}]/u.test(String.fromCodePoint(cp));
  const out: LineBreak[] = [];
  const points = [...text].map((c) => c.codePointAt(0) as number);
  let at = 0;
  for (let i = 0; i < points.length; i++) {
    const before = points[i - 1];
    const cp = points[i] as number;
    const next = points[i + 1];
    at += cp > 0xffff ? 2 : 1;
    if (newline(cp) || (cp === 0x0d && next !== 0x0a)) {
      out.push({ index: at, required: true });
      continue;
    }
    if (next === undefined || cp === 0x0d) continue;
    if (space(next) || newline(next) || next === 0x0d) continue;
    if (noStart.has(next) || noEnd.has(cp)) continue;
    if (
      space(cp) ||
      (hyphen(cp) && before !== undefined && letter(before)) ||
      (wide(cp) && wide(next)) ||
      (cjk(cp) && word(next)) ||
      (word(cp) && cjk(next))
    ) {
      out.push({ index: at, required: false });
    }
  }
  return out;
}
