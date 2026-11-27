import type { Optional } from "@icicle-engine/core/protocol-client";
/**
 * The number `text` works out to, with `+ - * / ( )` and `.` as the decimal point; undefined when
 * it is not such an expression or comes to no finite number.
 */
export function arithmetic(text: string): Optional<number> {
  const tokens = text.match(/\d*\.?\d+(?:e[+-]?\d+)?|[-+*/()]|\S/gi) ?? [];
  let at = 0;
  const sum = (): number => {
    let value = product();
    while (tokens[at] === "+" || tokens[at] === "-") {
      value = tokens[at++] === "+" ? value + product() : value - product();
    }
    return value;
  };
  const product = (): number => {
    let value = unary();
    while (tokens[at] === "*" || tokens[at] === "/") {
      value = tokens[at++] === "*" ? value * unary() : value / unary();
    }
    return value;
  };
  const unary = (): number => {
    const token = tokens[at++];
    if (token === "-") return -unary();
    if (token === "+") return unary();
    if (token === "(") {
      const value = sum();
      return tokens[at++] === ")" ? value : Number.NaN;
    }
    return /^[\d.]/.test(token ?? "") ? Number(token) : Number.NaN;
  };
  const value = sum();
  return at === tokens.length && Number.isFinite(value) ? value : undefined;
}
