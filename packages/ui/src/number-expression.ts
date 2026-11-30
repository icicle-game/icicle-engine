import type { Optional } from "@icicle-engine/core";

/** Why an expression has no value, at `at` (0-based) in the text as typed. */
export type NumberExpressionError =
  | {
      readonly error: "unexpected" | "unknown-name" | "unknown-unit";
      readonly token: string;
      readonly at: number;
    }
  | { readonly error: "unexpected-end" | "not-finite" | "no-current"; readonly at: number };

export type NumberExpressionResult = { readonly value: number } | NumberExpressionError;

/** Unit suffixes by dimension, as multiples of the dimension's base. */
const UNITS: readonly ReadonlyMap<Optional<string>, number>[] = [
  new Map(Object.entries({ m: 1, cm: 0.01, mm: 0.001, km: 1000 })),
  new Map(Object.entries({ "°": 1, deg: 1, rad: 180 / Math.PI })),
];

const CONSTANTS: ReadonlyMap<string, number> = new Map(
  Object.entries({ pi: Math.PI, tau: 2 * Math.PI }),
);

const { sqrt, abs, min, max, round, floor, ceil } = Math;
const FUNCTIONS: ReadonlyMap<string, (...args: number[]) => number> = new Map(
  Object.entries({ sqrt, abs, min, max, round, floor, ceil }),
);

interface Token {
  readonly kind: "number" | "name" | "op" | "end";
  readonly text: string;
  readonly at: number;
}

const TOKEN =
  /\s*(?:(\d+\.?\d*(?:[eE][+-]?\d+)?|\.\d+(?:[eE][+-]?\d+)?)|([A-Za-z_]+|°)|([-+*/%^(),]))/y;

class Fail {
  readonly result: NumberExpressionError;
  constructor(result: NumberExpressionError) {
    this.result = result;
  }
}

function tokenize(source: string): Token[] {
  const tokens: Token[] = [];
  let i = 0;
  for (;;) {
    TOKEN.lastIndex = i;
    const m = TOKEN.exec(source);
    if (!m) {
      const rest = source.slice(i);
      const at = i + (rest.length - rest.trimStart().length);
      if (at >= source.length) break;
      throw new Fail({ error: "unexpected", token: source.charAt(at), at });
    }
    const text = (m[1] ?? m[2] ?? m[3]) as string;
    const kind = m[1] !== undefined ? "number" : m[2] !== undefined ? "name" : "op";
    tokens.push({ kind, text, at: TOKEN.lastIndex - text.length });
    i = TOKEN.lastIndex;
  }
  tokens.push({ kind: "end", text: "", at: source.trimEnd().length });
  return tokens;
}

/**
 * The value of what was typed into a number field: arithmetic with `+ - * / % ^`, parentheses,
 * `pi`, `tau` and `sqrt abs min max round floor ceil`; a leading `+=`, `-=`, `*=` or `/=` works on
 * `current`; a suffix of the field `unit`'s dimension (`cm` in a field of `m`) converts to it.
 */
export function evaluateNumberExpression(
  source: string,
  options: { readonly current?: Optional<number>; readonly unit?: Optional<string> } = {},
): NumberExpressionResult {
  const text = source.normalize("NFKC").replace(/−/g, "-").replace(/×/g, "*").replace(/÷/g, "/");
  try {
    const relative = /^\s*([-+*/])=/.exec(text);
    const tokens = tokenize(relative ? text.slice(relative[0].length).padStart(text.length) : text);
    let i = 0;
    const peek = () => tokens[i] as Token;
    const next = () => tokens[i++] as Token;
    const unexpected = (t: Token): never => {
      throw new Fail(
        t.kind === "end"
          ? { error: "unexpected-end", at: t.at }
          : { error: "unexpected", token: t.text, at: t.at },
      );
    };
    const expect = (op: string) => {
      const t = next();
      if (t.text !== op || t.kind !== "op") unexpected(t);
    };

    const fieldDim = UNITS.find((d) => d.has(options.unit));
    const unitScale = (t: Token): Optional<number> => {
      if (t.kind !== "name" || CONSTANTS.has(t.text) || FUNCTIONS.has(t.text)) return;
      const dim = UNITS.find((d) => d.has(t.text));
      if (t.text === options.unit) return 1;
      if (!dim || dim !== fieldDim)
        throw new Fail({ error: "unknown-unit", token: t.text, at: t.at });
      return (dim.get(t.text) as number) / (dim.get(options.unit) as number);
    };

    const primary = (): number => {
      const t = next();
      if (t.kind === "number") return Number(t.text);
      if (t.kind === "op" && t.text === "(") {
        const v = sum();
        expect(")");
        return v;
      }
      if (t.kind === "name") {
        const constant = CONSTANTS.get(t.text);
        if (constant !== undefined) return constant;
        const f = FUNCTIONS.get(t.text);
        if (!f) throw new Fail({ error: "unknown-name", token: t.text, at: t.at });
        expect("(");
        const args = [sum()];
        while (peek().text === ",") {
          next();
          args.push(sum());
        }
        expect(")");
        return f(...args);
      }
      return unexpected(t);
    };
    const postfix = (): number => {
      const v = primary();
      const scale = unitScale(peek());
      if (scale === undefined) return v;
      next();
      return v * scale;
    };
    const power = (): number => {
      const base = postfix();
      if (peek().text !== "^") return base;
      next();
      return base ** unary();
    };
    const unary = (): number => {
      const t = peek();
      if (t.kind === "op" && (t.text === "-" || t.text === "+")) {
        next();
        const v = unary();
        return t.text === "-" ? -v : v;
      }
      return power();
    };
    const product = (): number => {
      let v = unary();
      for (let t = peek(); t.kind === "op" && "*/%".includes(t.text); t = peek()) {
        next();
        const r = unary();
        v = t.text === "*" ? v * r : t.text === "/" ? v / r : v % r;
      }
      return v;
    };
    function sum(): number {
      let v = product();
      for (let t = peek(); t.kind === "op" && (t.text === "+" || t.text === "-"); t = peek()) {
        next();
        const r = product();
        v = t.text === "+" ? v + r : v - r;
      }
      return v;
    }

    let value = sum();
    if (peek().kind !== "end") unexpected(peek());
    if (relative) {
      const current = options.current;
      if (current === undefined) return { error: "no-current", at: relative.index };
      const op = relative[1];
      value =
        op === "+"
          ? current + value
          : op === "-"
            ? current - value
            : op === "*"
              ? current * value
              : current / value;
    }
    return Number.isFinite(value) ? { value } : { error: "not-finite", at: 0 };
  } catch (e) {
    if (e instanceof Fail) return e.result;
    throw e;
  }
}
