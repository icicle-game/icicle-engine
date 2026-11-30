import type { Optional } from "@icicle-engine/core";

/** The Context Keys a When Clause reads, as they were the moment it is evaluated. */
export type ContextKeys = Readonly<Record<string, string | number | boolean>>;

/** A parsed When Clause: whether it holds for a snapshot of Context Keys. */
export type When = (keys: ContextKeys) => boolean;

type Token =
  | { readonly kind: "op"; readonly text: string }
  | { readonly kind: "ident"; readonly text: string }
  | { readonly kind: "string"; readonly text: string }
  | { readonly kind: "number"; readonly text: string };

const tokenPattern =
  /\s*(?:(\|\||&&|==|!=|>=|<=|[!()<>])|([A-Za-z_][A-Za-z0-9_]*)|'([^']*)'|(\d+(?:\.\d+)?))/y;

function tokenize(source: string): Token[] {
  const tokens: Token[] = [];
  tokenPattern.lastIndex = 0;
  while (tokenPattern.lastIndex < source.length) {
    const at = tokenPattern.lastIndex;
    const match = tokenPattern.exec(source);
    if (!match) {
      if (source.slice(at).trim() === "") break;
      throw new Error(`When Clause "${source}" has an unexpected character at ${at}.`);
    }
    const [, op, ident, string, number] = match;
    if (op !== undefined) tokens.push({ kind: "op", text: op });
    else if (ident !== undefined) tokens.push({ kind: "ident", text: ident });
    else if (string !== undefined) tokens.push({ kind: "string", text: string });
    else if (number !== undefined) tokens.push({ kind: "number", text: number });
  }
  return tokens;
}

/**
 * Parses a When Clause: identifiers, `!`, `&&`, `||`, parentheses, `==` / `!=` against a quoted
 * string, and `>` `>=` `<` `<=` against a number. Throws when it does not parse.
 */
export function parseWhen(source: string): When {
  const tokens = tokenize(source);
  let i = 0;
  const fail = (why: string): never => {
    throw new Error(`When Clause "${source}" does not parse: ${why}.`);
  };
  const peek = (): Optional<Token> => tokens[i];
  const takeOp = (text: string): boolean => {
    const t = peek();
    if (t?.kind !== "op" || t.text !== text) return false;
    i++;
    return true;
  };

  const primary = (): When => {
    if (takeOp("(")) {
      const inner = or();
      if (!takeOp(")")) fail("a parenthesis is not closed");
      return inner;
    }
    const t = peek();
    if (t?.kind !== "ident") return fail("expected a Context Key");
    i++;
    const key = t.text;
    const op = peek();
    if (op?.kind !== "op" || !["==", "!=", ">", ">=", "<", "<="].includes(op.text)) {
      return (keys) => Boolean(keys[key]);
    }
    i++;
    const literal = peek();
    i++;
    if (op.text === "==" || op.text === "!=") {
      if (literal?.kind !== "string") return fail(`${op.text} compares with a quoted string`);
      const equal = op.text === "==";
      return (keys) => (keys[key] === literal.text) === equal;
    }
    if (literal?.kind !== "number") return fail(`${op.text} compares with a number`);
    const n = Number(literal.text);
    const compare: Record<string, (a: number) => boolean> = {
      ">": (a) => a > n,
      ">=": (a) => a >= n,
      "<": (a) => a < n,
      "<=": (a) => a <= n,
    };
    const test = compare[op.text] as (a: number) => boolean;
    return (keys) => {
      const value = keys[key];
      return typeof value === "number" && test(value);
    };
  };
  const unary = (): When => {
    if (!takeOp("!")) return primary();
    const inner = unary();
    return (keys) => !inner(keys);
  };
  const and = (): When => {
    let left = unary();
    while (takeOp("&&")) {
      const [a, b] = [left, unary()];
      left = (keys) => a(keys) && b(keys);
    }
    return left;
  };
  function or(): When {
    let left = and();
    while (takeOp("||")) {
      const [a, b] = [left, and()];
      left = (keys) => a(keys) || b(keys);
    }
    return left;
  }

  const when = or();
  if (i < tokens.length) fail(`unexpected "${tokens[i]?.text}"`);
  return when;
}
