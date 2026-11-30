import { expect, test } from "vitest";
import { lineBreaks } from "./line-break.ts";

/** The text with `|` at each break opportunity and `¶` at each required break. */
const show = (text: string, lang?: string): string => {
  let out = "";
  let from = 0;
  for (const { index, required } of lineBreaks(text, lang)) {
    out += text.slice(from, index) + (required ? "¶" : "|");
    from = index;
  }
  return out + text.slice(from);
};

test("a line may break after a run of spaces", () => {
  expect(show("Hello world  foo")).toBe("Hello |world  |foo");
});

test("line feed, CRLF and U+2028 end the line", () => {
  expect(show("a\nb\r\nc\u2028d")).toBe("a\n¶b\r\n¶c\u2028¶d");
  expect(show("a\n\nb")).toBe("a\n¶\n¶b");
  expect(show("a \n")).toBe("a \n¶");
});

test("hyphens after letters are break opportunities", () => {
  expect(show("back-wall realtime\u2010gi")).toBe("back-|wall |realtime\u2010|gi");
  expect(show("-1 x - y 3-4")).toBe("-1 |x |- |y |3-4");
});

test("a line may break between any two CJK characters", () => {
  expect(show("中文排版")).toBe("中|文|排|版");
  expect(show("ひらがなカナ한글")).toBe("ひ|ら|が|な|カ|ナ|한|글");
  expect(show("ＡＢ１")).toBe("Ａ|Ｂ|１");
  expect(show("𠀀𠀁")).toBe("𠀀|𠀁");
});

test("a line may break between CJK and letters or digits", () => {
  expect(show("打开Scene面板")).toBe("打|开|Scene|面|板");
  expect(show("共3个")).toBe("共|3|个");
});

test("closing punctuation never starts a line", () => {
  expect(show("中文，排版。好")).toBe("中|文，|排|版。|好");
  expect(show("「测试」完")).toBe("「测|试」|完");
  expect(show("等等……完", "zh")).toBe("等|等……|完");
  expect(show("ちょっとコーヒー")).toBe("ちょっ|と|コー|ヒー");
  expect(show("中文!完")).toBe("中|文!完");
  expect(show("见（附录）a")).toBe("见|（附|录）|a");
  expect(show("a ) b")).toBe("a ) |b");
});

test("opening punctuation never ends a line", () => {
  expect(show("《书名》和（注）")).toBe("《书|名》|和|（注）");
  expect(show("a [b] c")).toBe("a |[b] |c");
});

test("Chinese text treats its curly quotes and ellipsis as CJK", () => {
  expect(show("保存“main”失败", "zh-CN")).toBe("保|存|“main”|失|败");
  expect(show("保存“main”失败", "en")).toBe("保|存“main”失|败");
  expect(show("You’re “right”", "zh-Hans")).toBe("You’re |“right”");
});
