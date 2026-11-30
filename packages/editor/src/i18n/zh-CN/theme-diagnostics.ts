import type { ThemeDiagnosticCode, ThemeDiagnosticParams } from "@icicle-engine/ui";

/** The TOML types a Theme file key can need, in Chinese. */
const TOML_TYPES: Readonly<Record<string, string>> = {
  string: "字符串",
  number: "数字",
  table: "表",
};

/** What is wrong in a Theme file, by diagnostic code; its TOML key path is shown beside it. */
export const themeDiagnostics: Record<ThemeDiagnosticCode, (p: ThemeDiagnosticParams) => string> = {
  syntax: (p) => `文件第 ${p.line} 行第 ${p.column} 列不是有效的 TOML：${p.detail}`,
  "invalid-id": () => "文件名不是主题标识。只用小写字母、数字和连字符，并以字母或数字开头。",
  "reserved-id": (p) => `“${p.id}”是内置主题。重命名该文件，并继承“${p.id}”。`,
  "missing-mode": () => "将 mode 设为 dark 或 light，或继承另一个主题。",
  "unknown-parent": (p) => `没有可继承的主题“${p.parent}”。`,
  "broken-parent": (p) => `“${p.parent}”有错误，此主题无法继承它。`,
  "extends-cycle": (p) => `主题之间循环继承：${p.chain}。`,
  "extends-too-deep": (p) => `extends 经过的主题超过 ${p.max} 个。`,
  "invalid-mode": () => "必须是 dark 或 light。",
  "wrong-type": (p) => `必须是${TOML_TYPES[p.expected as string] ?? ` ${p.expected} 类型`}。`,
  "out-of-range": (p) => `必须是 ${p.min} 到 ${p.max} 之间的数。`,
  "invalid-color": (p) => `“${p.value}”不是颜色。使用 #rgb、#rrggbb、#rrggbbaa 或 oklch 写法。`,
  "unknown-key": (p) => `未知的键“${p.key}”，已忽略。`,
  "unknown-token": (p) => `未知的颜色变量“${p.token}”，已忽略。`,
  "low-contrast": (p) => `${p.fg} 在 ${p.bg} 上的对比度为 ${p.ratio}:1，低于 ${p.floor}:1。`,
};
