import type { Optional } from "@icicle-engine/types";

/**
 * What a string of code is: `import`, what an `import`, `export … from`, `import()` or `require()`
 * takes; `url`, the first argument of `new URL(…, import.meta.url)`; `part`, only the start of a path
 * put together from more or of a glob; `text`, any other string.
 */
export type CodeStringUse = "import" | "url" | "part" | "text";

export interface CodeString {
  readonly use: CodeStringUse;
  /** Where its text is in the code, inside its quotes. */
  readonly start: number;
  readonly end: number;
  readonly text: string;
}

interface Token {
  /** A word or number, a punctuator, a whole string, or the start of a template with `${`. */
  readonly type: "word" | "punct" | "string" | "head";
  readonly start: number;
  readonly end: number;
  readonly text: string;
}

/** The words a regular expression may follow; after any other a `/` divides. */
const beforeRegex = new Set(
  "await case delete do else in instanceof new of return throw typeof void yield".split(" "),
);
const regex = /\/(?![*/])(?:[^\n\\/[]|\\[^\n]|\[(?:[^\n\\\]]|\\[^\n])*\])+\//y;
const word = /[\w$\u0080-￿]+/y;
const blank = /\s+|\/\/[^\n]*|\/\*[\s\S]*?(?:\*\/|$)/y;

/** The tokens of TypeScript or JavaScript, without its comments, regular expressions and what it cannot read. */
function tokensOf(code: string): Token[] {
  const tokens: Token[] = [];
  const matchAt = (pattern: RegExp, at: number): Optional<string> => {
    pattern.lastIndex = at;
    return pattern.exec(code)?.[0];
  };
  /** Where the quoted text from `at` ends; undefined when its line does first. */
  const closes = (at: number, quote: string): Optional<number> => {
    for (let i = at; i < code.length && code[i] !== "\n"; i++) {
      if (code[i] === "\\") i++;
      else if (code[i] === quote) return i;
    }
    return undefined;
  };
  /** Where the part of a template from `at` ends: at its backtick, or at a `${`. */
  const templatePart = (at: number): Optional<number> => {
    for (let i = at; i < code.length; i++) {
      if (code[i] === "\\") i++;
      else if (code[i] === "`" || (code[i] === "$" && code[i + 1] === "{")) return i;
    }
    return undefined;
  };
  /** How many braces are open, and at which count each template around them goes on. */
  let open = 0;
  const templates: number[] = [];
  let at = 0;
  const part = (from: number, type: "string" | "head" | undefined): boolean => {
    const end = templatePart(from);
    if (end === undefined) return false;
    const more = code[end] === "$";
    if (type) {
      const text = code.slice(from, end);
      tokens.push({ type: more ? "head" : "string", start: from, end, text });
    }
    if (more) templates.push(open++);
    at = end + (more ? 2 : 1);
    return true;
  };
  while (at < code.length) {
    const c = code[at] as string;
    const skipped = matchAt(blank, at);
    if (skipped !== undefined) {
      at += skipped.length;
      continue;
    }
    if (c === "`" && part(at + 1, "string")) continue;
    if (c === "}" && templates.at(-1) === open - 1) {
      open--;
      templates.pop();
      tokens.push({ type: "punct", start: at, end: at + 1, text: ")" });
      if (!part(at + 1, undefined)) at++;
      continue;
    }
    if (c === '"' || c === "'") {
      const end = closes(at + 1, c);
      if (end !== undefined) {
        tokens.push({ type: "string", start: at + 1, end, text: code.slice(at + 1, end) });
        at = end + 1;
        continue;
      }
    }
    if (c === "/") {
      const [before, last] = [tokens.at(-2), tokens.at(-1)];
      const ends = (t: Optional<Token>, marks: RegExp) =>
        t?.type === "string" ||
        (t?.type === "word" && !beforeRegex.has(t.text)) ||
        (t?.type === "punct" && marks.test(t.text));
      // `x!`, `x++` and `x--` end a value.
      const postfix =
        last?.type === "punct" &&
        before?.end === last.start &&
        (last.text === "!"
          ? ends(before, /[)\]]/)
          : /[+-]/.test(last.text) && before.text === last.text);
      // `<` is before a `/` only where an element of JSX ends.
      const divides = postfix || ends(last, /[)\]}<]/);
      const skip = divides ? undefined : matchAt(regex, at);
      if (skip !== undefined) {
        tokens.push({ type: "word", start: at, end: at + skip.length, text: "/" });
        at += skip.length;
        continue;
      }
    }
    const name = matchAt(word, at);
    const text = name ?? c;
    if (c === "{") open++;
    if (c === "}") open--;
    tokens.push({ type: name ? "word" : "punct", start: at, end: at + text.length, text });
    at += text.length;
  }
  return tokens;
}

/** The strings of TypeScript or JavaScript, in order; those in comments and with escapes are none. */
export function codeStrings(code: string): CodeString[] {
  const tokens = tokensOf(code);
  /** Whether the tokens that end before `i` are these. */
  const follows = (i: number, ...texts: readonly string[]) =>
    texts.every((text, n) => {
      const t = tokens[i - texts.length + n];
      return t?.text === text && t.type !== "string" && t.type !== "head";
    });
  const leads = (i: number, ...texts: readonly string[]) =>
    texts.every((text, n) => tokens[i + 1 + n]?.text === text);
  /** Whether `from` before the string at `i` is that of an import or export. */
  const fromStatement = (i: number): boolean => {
    for (let n = i - 2; n >= 0; n--) {
      const t = tokens[n] as Token;
      if (t.type === "word" && (t.text === "import" || t.text === "export"))
        return tokens[n - 1]?.text !== ".";
      if (t.type === "punct" && !/^[{},*]$/.test(t.text)) return false;
    }
    return false;
  };
  const useOf = (i: number): CodeStringUse => {
    const { type, text } = tokens[i] as Token;
    const [before, after] = [tokens[i - 1], tokens[i + 1]];
    const joined = (t: Optional<Token>) => t?.type === "punct" && t.text === "+";
    if (type === "head" || joined(after) || /[*{]/.test(text)) return "part";
    if (joined(before)) return "text";
    const dotted = (back: number) => tokens[i - back]?.text === ".";
    if (follows(i, "from") && fromStatement(i)) return "import";
    if (follows(i, "import") && !dotted(2)) return "import";
    if ((follows(i, "import", "(") || follows(i, "require", "(")) && !dotted(3)) return "import";
    if (follows(i, "new", "URL", "(") && leads(i, ",", "import", ".", "meta", ".", "url"))
      return "url";
    return "text";
  };
  return tokens.flatMap(({ type, start, end, text }, i) => {
    if ((type !== "string" && type !== "head") || text.includes("\\") || text.includes("\n"))
      return [];
    const use = useOf(i);
    return [{ use, start, end, text: use === "part" ? text.replace(/[*{].*/s, "") : text }];
  });
}

/** `path` without `.`, `..` and empty segments, but the `..` that leave the root. */
function normal(path: string): string {
  const out: string[] = [];
  for (const s of path.split("/")) {
    if (s === ".." && out.length > 0 && out.at(-1) !== "..") out.pop();
    else if (s !== "" && s !== ".") out.push(s);
  }
  return out.join("/");
}

const dirOf = (path: string) => path.slice(0, Math.max(0, path.lastIndexOf("/")));

/** The endings a module's path may leave out, in the order they are tried. */
const endings = [".ts", ".tsx", ".d.ts", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".json"];
/** What a path that ends as JavaScript may name in TypeScript. */
const typed: Readonly<Record<string, readonly string[]>> = {
  ".js": [".ts", ".tsx", ".d.ts"],
  ".jsx": [".tsx"],
  ".mjs": [".mts", ".d.mts"],
  ".cjs": [".cts", ".d.cts"],
};

/** How a specifier writes the file it names: whole, without its ending, as its folder, or as JavaScript. */
type Style = "whole" | "bare" | "folder" | "js";

/** The file among `files` that the module path `path` names, and how. */
function moduleAt(
  files: ReadonlySet<string>,
  path: string,
): Optional<{ readonly file: string; readonly style: Style }> {
  if (files.has(path)) return { file: path, style: "whole" };
  const js = /\.[cm]?jsx?$/.exec(path)?.[0] ?? "";
  for (const ending of typed[js] ?? []) {
    const file = path.slice(0, -js.length) + ending;
    if (files.has(file)) return { file, style: "js" };
  }
  for (const ending of endings) {
    if (files.has(path + ending)) return { file: path + ending, style: "bare" };
  }
  for (const ending of endings) {
    const file = path === "" ? `index${ending}` : `${path}/index${ending}`;
    if (files.has(file)) return { file, style: "folder" };
  }
  return undefined;
}

/** `file` as a specifier of `style` writes it. */
function written(file: string, style: Style): string {
  if (style === "whole") return file;
  const ending = [".d.ts", ...endings].find((e) => file.endsWith(e)) ?? "";
  const bare = file.slice(0, file.length - ending.length);
  if (style === "folder" && /(?:^|\/)index$/.test(bare)) return dirOf(bare);
  if (style !== "js") return bare;
  const js = Object.keys(typed).find((e) => typed[e]?.some((t) => file.endsWith(t)));
  const ts = typed[js ?? ""]?.find((t) => file.endsWith(t));
  return js && ts ? file.slice(0, -ts.length) + js : file;
}

/** The path from the directory `dir` to `path`, both from one root, which starts with `./` or `../`. */
function relativeTo(dir: string, path: string): string {
  const [from, to] = [dir, path].map((p) => p.split("/").filter(Boolean)) as [string[], string[]];
  let same = 0;
  while (same < from.length && same < to.length && from[same] === to[same]) same++;
  const up = from.slice(same).map(() => "..");
  const rest = to.slice(same);
  return [...(up.length === 0 ? ["."] : up), ...rest].join("/");
}

/** Files that move: `files` are all there are, and `to` gives where one of them, or a directory, is after. */
export interface PathMoves {
  readonly files: ReadonlySet<string>;
  readonly to: (path: string) => Optional<string>;
}

/** What moving files does to the code of one. */
export interface MovedCode {
  /** Its text with the relative paths of its imports made what they are after; undefined when they stay. */
  readonly text?: Optional<string>;
  /** Where its text names a file that moves, or from one that moves another, in a way that is not rewritten: 1-based lines. */
  readonly lines: readonly number[];
  /** Those lines and those of the paths that `text` rewrites. */
  readonly told: readonly number[];
}

/** A relative path: its `./` or `../`, or for a URL any that has no scheme and no root. */
const isRelative = (use: CodeStringUse, text: string) =>
  /^\.{1,2}(?:\/|$)/.test(text) || (use === "url" && !/^(?:[\w+.-]+:|\/|[?#]|$)/.test(text));

/** What `moves` do to the code `text` of the file at `path`, whose own place may be among them. */
export function movedCode(path: string, text: string, moves: PathMoves): MovedCode {
  const { files, to } = moves;
  const dir = dirOf(path);
  const own = to(path);
  const after = dirOf(own ?? path);
  const lines = new Set<number>();
  const told = new Set<number>();
  let out = "";
  let done = 0;
  for (const string of codeStrings(text)) {
    const { use, start, end } = string;
    if (!isRelative(use, string.text)) continue;
    const [spec = "", tail = ""] = /^([^?#]*)(.*)$/s.exec(string.text)?.slice(1) ?? [];
    const named = normal(`${dir}/${spec}`);
    const line = text.slice(0, start).split("\n").length;
    const tell = () => {
      lines.add(line);
      told.add(line);
    };
    if (use === "part") {
      const prefix = spec.endsWith("/") || /(?:^|\/)\.{1,2}$/.test(spec) ? `${named}/` : named;
      const covered = [...files].filter((f) => f.startsWith(prefix === "/" ? "" : prefix));
      const stays = own !== undefined && covered.every((f) => to(f) !== undefined);
      if (own === undefined ? covered.some((f) => to(f) !== undefined) : !stays) tell();
      continue;
    }
    const module = moduleAt(files, named);
    const target = module ? to(module.file) : to(named);
    if (own === undefined && target === undefined) continue;
    const goal = module
      ? target === undefined
        ? named
        : written(target, module.style)
      : (target ?? named);
    if (normal(`${after}/${spec}`) === normal(goal)) continue;
    if (use === "text") {
      // Only one that names a file is known to be a path.
      if (module || target !== undefined) tell();
      continue;
    }
    told.add(line);
    let next = relativeTo(after, goal);
    if (use === "url" && !spec.startsWith(".")) next = next.replace(/^\.\//, "");
    if (spec.endsWith("/") && !next.endsWith("/")) next += "/";
    // No Asset Path has a double quote in it.
    const quoted = /['`]|\$\{/.test(next);
    out += quoted
      ? `${text.slice(done, start - 1)}"${next}${tail}"`
      : text.slice(done, start) + next + tail;
    done = quoted ? end + 1 : end;
  }
  return {
    ...(done > 0 && { text: out + text.slice(done) }),
    lines: [...lines],
    told: [...told],
  };
}

/** The 1-based lines of the page `text` at `path` whose paths in quotes name a file elsewhere once `moves` are made. */
export function movedPage(path: string, text: string, { files, to }: PathMoves): number[] {
  const at = (page: string, given: string) =>
    normal(given.startsWith("/") ? given : `${dirOf(page)}/${given}`);
  return text.split("\n").flatMap((line, i) =>
    [...line.matchAll(/["']([^"'?#]+)/g)].some(([, given = ""]) => {
      const named = at(path, given);
      return files.has(named) && at(to(path) ?? path, given) !== (to(named) ?? named);
    })
      ? [i + 1]
      : [],
  );
}
