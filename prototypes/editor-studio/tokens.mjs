// PROTOTYPE (throwaway): derives every colour token of the four built-in themes from their five
// seeds, following the colour-derivation rules of the design-token decision, and writes
// tokens.css (one [data-theme] block per theme) plus tokens.json (values + contrast report).
// Run: node prototypes/editor-studio/tokens.mjs
import { writeFileSync } from "node:fs";

// ---------- colour maths ----------
const toLinear = (c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
const toEncoded = (c) => (c <= 0.0031308 ? 12.92 * c : 1.055 * c ** (1 / 2.4) - 0.055);

function oklchToLinear(L, C, H) {
  const h = (H * Math.PI) / 180;
  const a = C * Math.cos(h);
  const b = C * Math.sin(h);
  const l_ = L + 0.3963377774 * a + 0.2158037573 * b;
  const m_ = L - 0.1055613458 * a - 0.0638541728 * b;
  const s_ = L - 0.0894841775 * a - 1.291485548 * b;
  const l = l_ ** 3;
  const m = m_ ** 3;
  const s = s_ ** 3;
  return [
    4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
    -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
    -0.0041960863 * l - 0.7034186147 * m + 1.707614701 * s,
  ];
}
const inGamut = (rgb) => rgb.every((v) => v >= -1e-6 && v <= 1 + 1e-6);

/** oklch -> sRGB encoded [0..1]; out of gamut: bisect chroma down at fixed L, H. */
function oklch(L, C, H) {
  let lin = oklchToLinear(L, C, H);
  if (!inGamut(lin)) {
    let lo = 0;
    let hi = C;
    for (let i = 0; i < 40; i++) {
      const mid = (lo + hi) / 2;
      if (inGamut(oklchToLinear(L, mid, H))) lo = mid;
      else hi = mid;
    }
    lin = oklchToLinear(L, lo, H);
  }
  return lin.map((v) => Math.round(toEncoded(Math.min(1, Math.max(0, v))) * 255) / 255);
}

const lum = ([r, g, b]) => 0.2126 * toLinear(r) + 0.7152 * toLinear(g) + 0.0722 * toLinear(b);
const over = (fg, a, bg) => fg.map((v, i) => Math.round((v * a + bg[i] * (1 - a)) * 255) / 255);
function ratio(fg, a, bg) {
  const x = lum(over(fg, a, bg));
  const y = lum(bg);
  return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05);
}
const hex = (rgb) => `#${rgb.map((v) => Math.round(v * 255).toString(16).padStart(2, "0")).join("").toUpperCase()}`;
const rgba = (rgb, a) => `rgb(${rgb.map((v) => Math.round(v * 255)).join(" ")} / ${+a.toFixed(3)})`;

// ---------- derivation ----------
function derive(id, name, seeds) {
  const { mode, base, accent, highlight, contrast: c } = seeds;
  const dark = mode === "dark";
  const N = (L) => oklch(L, base.chroma, base.hue);
  const D = 0.028 + 0.024 * c;
  const L0 = 0.185 - 0.04 * c;
  const P = 0.995 - 0.01 * c;
  const surfL = dark
    ? { app: L0, input: L0 + 0.75 * D, panel: L0 + 1.5 * D, raised: L0 + 2.5 * D, overlay: L0 + 2.5 * D, control: L0 + 3.5 * D }
    : { app: P - 1.75 * D, input: P - 0.5 * D, panel: P, raised: P - 0.75 * D, overlay: Math.min(1, P + 0.01), control: P - 1.5 * D };
  const surface = Object.fromEntries(Object.entries(surfL).map(([k, L]) => [k, N(L)]));
  const checks = [];
  const check = (fg, bg, r, floor) => checks.push({ fg, bg, ratio: +r.toFixed(2), floor, pass: r >= floor - 1e-9 });

  // text: one ink, four alphas, floors enforced by raising alpha (then moving ink L).
  let inkL = dark ? 0.985 : 0.2;
  const ink = () => N(inkL);
  const textSpec = {
    primary: [dark ? 0.88 + 0.1 * c : 0.9 + 0.1 * c, [["panel", 7], ...Object.keys(surface).map((s) => [s, 4.5])]],
    secondary: [dark ? 0.58 + 0.12 * c : 0.62 + 0.12 * c, [["panel", 4.5], ["control", 3]]],
    tertiary: [dark ? 0.4 + 0.12 * c : 0.46 + 0.12 * c, [["panel", 3]]],
    disabled: [dark ? 0.26 + 0.08 * c : 0.28 + 0.08 * c, []],
  };
  const text = {};
  for (const [k, [a0, floors]] of Object.entries(textSpec)) {
    let a = Math.round(a0 * 100) / 100;
    const ok = () => floors.every(([s, f]) => ratio(ink(), a, surface[s]) >= f);
    while (!ok() && a < 1) a = Math.round((a + 0.01) * 100) / 100;
    while (!ok() && inkL > 0 && inkL < 1) inkL += dark ? 0.005 : -0.005;
    text[k] = a;
    for (const [s, f] of floors) check(`text.${k}`, `surface.${s}`, ratio(ink(), a, surface[s]), f);
  }
  const white = [1, 1, 1];
  const black = [0, 0, 0];
  const veil = dark ? white : black;

  // accent family: move L toward ink until floors hold.
  const shift = (L0_, C, H, floors) => {
    let L = L0_;
    const col = () => oklch(L, C, H);
    while (!floors.every(([bg, f]) => ratio(col(), 1, bg) >= f) && L > 0.05 && L < 0.98) L += dark ? 0.005 : -0.005;
    return { rgb: col(), L: +L.toFixed(3) };
  };
  const accentBase = shift(accent.L, accent.C, accent.H, [[surface.app, 3], [surface.panel, 3], [surface.control, 3]]);
  const accentText = shift(accent.L, accent.C, accent.H, [[surface.panel, 4.5], [surface.raised, 4.5]]);
  let solidL = Math.min(accent.L, dark ? 0.58 : 0.55);
  while (ratio(white, 1, oklch(solidL, accent.C, accent.H)) < 4.5) solidL -= 0.005;
  const accentSolid = oklch(solidL, accent.C, accent.H);
  check("accent.base", "surface.panel", ratio(accentBase.rgb, 1, surface.panel), 3);
  check("accent.base", "surface.control", ratio(accentBase.rgb, 1, surface.control), 3);
  check("accent.base", "surface.app", ratio(accentBase.rgb, 1, surface.app), 3);
  check("accent.text", "surface.panel", ratio(accentText.rgb, 1, surface.panel), 4.5);
  check("text.onAccent", "accent.solid", ratio(white, 1, accentSolid), 4.5);

  let selA = dark ? 0.28 : 0.18;
  const selOn = () => over(accentBase.rgb, selA, surface.panel);
  while (ratio(ink(), text.primary, selOn()) < 4.5 && selA > 0.02) selA -= 0.01;
  check("text.primary", "selection.focused", ratio(ink(), text.primary, selOn()), 4.5);

  const statusHue = { success: [150, 0.14], warning: [75, 0.15], danger: [25, 0.17], info: [245, 0.11] };
  const status = {};
  for (const [k, [H, C]] of Object.entries(statusHue)) {
    status[k] = shift(dark ? 0.76 : 0.52, C, H, [[surface.panel, 4.5], [surface.raised, 4.5]]).rgb;
    check(`status.${k}`, "surface.panel", ratio(status[k], 1, surface.panel), 4.5);
  }
  const axisHue = { x: [25, 0.19], y: [140, 0.18], z: [255, 0.17] };
  const axis = {};
  for (const [k, [H, C]] of Object.entries(axisHue)) {
    axis[k] = shift(dark ? 0.7 : 0.55, C, H, [[surface.panel, 3], [surface.control, 3]]).rgb;
    check(`axis.${k}`, "surface.control", ratio(axis[k], 1, surface.control), 3);
  }
  const assetHue = { scene: 285, mesh: 200, material: 150, texture: 330, animation: 75, audio: 30, vfx: 110 };
  const assetType = Object.fromEntries(Object.entries(assetHue).map(([k, H]) => [k, oklch(dark ? 0.72 : 0.56, 0.1, H)]));

  const hl = oklch(highlight.L, highlight.C, highlight.H);
  const hlActive = oklch(Math.min(highlight.L + 0.12, 0.92), 0.85 * highlight.C, highlight.H + 15);
  const shadow = dark ? black : oklch(0.25, 2 * base.chroma, base.hue);

  const v = {};
  for (const [k, rgb] of Object.entries(surface)) v[`surface-${k}`] = hex(rgb);
  v.ink = hex(ink());
  for (const [k, a] of Object.entries(text)) v[`text-${k}`] = rgba(ink(), a);
  v["text-onAccent"] = "#FFFFFF";
  v["state-hover"] = rgba(veil, dark ? 0.05 + 0.02 * c : 0.04 + 0.02 * c);
  v["state-press"] = rgba(veil, dark ? 0.09 + 0.04 * c : 0.08 + 0.04 * c);
  v["border-subtle"] = rgba(veil, dark ? 0.05 + 0.04 * c : 0.06 + 0.04 * c);
  v["border-default"] = rgba(veil, dark ? 0.09 + 0.06 * c : 0.1 + 0.06 * c);
  v["border-strong"] = rgba(veil, dark ? 0.16 + 0.1 * c : 0.2 + 0.1 * c);
  // component token: control fill on the app-coloured header (light control ~= app, so use panel)
  v["header-controlBg"] = dark ? v["surface-control"] : v["surface-panel"];
  v["accent-base"] = hex(accentBase.rgb);
  v["accent-text"] = hex(accentText.rgb);
  v["accent-solid"] = hex(accentSolid);
  v["accent-muted"] = rgba(accentBase.rgb, dark ? 0.16 : 0.12);
  v["focus-ring"] = v["accent-base"];
  v["selection-focused"] = rgba(accentBase.rgb, selA);
  v["selection-unfocused"] = rgba(veil, dark ? 0.1 : 0.07);
  v["play-running"] = v["accent-base"];
  for (const [k, rgb] of Object.entries(status)) {
    v[`status-${k}`] = hex(rgb);
    v[`status-${k}Muted`] = rgba(rgb, dark ? 0.14 : 0.12);
  }
  v["play-paused"] = v["status-warning"];
  v["viewport-selection"] = hex(hl);
  v["viewport-active"] = hex(hlActive);
  v["viewport-hover"] = rgba(hl, 0.5);
  v["viewport-chrome"] = rgba(surface.panel, dark ? 0.72 : 0.8);
  v["gizmo-x"] = hex(oklch(0.66, 0.21, 27));
  v["gizmo-y"] = hex(oklch(0.78, 0.2, 140));
  v["gizmo-z"] = hex(oklch(0.64, 0.19, 255));
  for (const [k, rgb] of Object.entries(axis)) v[`axis-${k}`] = hex(rgb);
  for (const [k, rgb] of Object.entries(assetType)) v[`assetType-${k}`] = hex(rgb);
  v["shadow-rgb"] = shadow.map((x) => Math.round(x * 255)).join(" ");
  v["shadow-k"] = String(dark ? 1 : 0.6);
  v.scrim = dark ? "rgb(0 0 0 / 0.5)" : rgba(N(0.2), 0.28);

  const meta = {
    id, name, seeds,
    accentL: { base: accentBase.L, text: accentText.L, solid: +solidL.toFixed(3) },
    selectionAlpha: +selA.toFixed(2),
    textAlpha: text, inkL: +inkL.toFixed(3),
    selectionOnPanel: hex(selOn()),
    islandRatio: { panelApp: +(ratio(surface.panel, 1, surface.app)).toFixed(2), controlPanel: +(ratio(surface.control, 1, surface.panel)).toFixed(2) },
  };
  return { id, name, vars: v, meta, checks };
}

const THEMES = [
  ["glacier", "Glacier", { mode: "dark", base: { hue: 250, chroma: 0.01 }, accent: { L: 0.7, C: 0.14, H: 235 }, highlight: { L: 0.72, C: 0.17, H: 55 }, contrast: 0.5 }],
  ["glacier-light", "Light", { mode: "light", base: { hue: 250, chroma: 0.01 }, accent: { L: 0.7, C: 0.14, H: 235 }, highlight: { L: 0.72, C: 0.17, H: 55 }, contrast: 0.5 }],
  ["basalt", "Basalt", { mode: "dark", base: { hue: 70, chroma: 0.01 }, accent: { L: 0.74, C: 0.11, H: 165 }, highlight: { L: 0.72, C: 0.17, H: 55 }, contrast: 0.5 }],
  ["glacier-contrast", "High Contrast", { mode: "dark", base: { hue: 250, chroma: 0 }, accent: { L: 0.78, C: 0.15, H: 235 }, highlight: { L: 0.78, C: 0.17, H: 55 }, contrast: 1 }],
];

const out = THEMES.map(([id, name, seeds]) => derive(id, name, seeds));
const dir = new URL(".", import.meta.url);
let css = "/* GENERATED by tokens.mjs from the theme seeds. Do not edit. */\n";
for (const t of out) {
  css += `[data-theme="${t.id}"] {\n${Object.entries(t.vars).map(([k, x]) => `  --${k}: ${x};`).join("\n")}\n}\n`;
}
writeFileSync(new URL("tokens.css", dir), css);
writeFileSync(new URL("tokens.json", dir), `${JSON.stringify(out, null, 2)}\n`);
writeFileSync(new URL("tokens.js", dir), `// GENERATED by tokens.mjs.\nwindow.TOKENS = ${JSON.stringify(out)};\n`);
for (const t of out) {
  const failed = t.checks.filter((x) => !x.pass);
  console.log(`${t.id}: app ${t.vars["surface-app"]} input ${t.vars["surface-input"]} panel ${t.vars["surface-panel"]} raised ${t.vars["surface-raised"]} overlay ${t.vars["surface-overlay"]} control ${t.vars["surface-control"]}`);
  console.log(`  accent base ${t.vars["accent-base"]} text ${t.vars["accent-text"]} solid ${t.vars["accent-solid"]} sel ${t.meta.selectionOnPanel} | status ${["success", "warning", "danger", "info"].map((k) => t.vars[`status-${k}`]).join(" ")} | hl ${t.vars["viewport-selection"]} ${t.vars["viewport-active"]}`);
  console.log(`  text alpha ${JSON.stringify(t.meta.textAlpha)} accentL ${JSON.stringify(t.meta.accentL)} island ${JSON.stringify(t.meta.islandRatio)} failed ${failed.length}`);
  console.log(`  ${t.checks.map((x) => `${x.fg}/${x.bg.replace("surface.", "")} ${x.ratio}`).join(", ")}`);
}
