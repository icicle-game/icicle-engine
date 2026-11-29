// PROTOTYPE (throwaway): builds one Editor screen from URL params, all geometry per the shell
// layout decision. ?screen=default|menu|palette|play|start|theme-editor&theme=<id>&locale=en-US|zh-CN&w=1600&h=900
const q = new URLSearchParams(location.search);
const screen = q.get("screen") ?? "default";
const themeId = q.get("theme") ?? "glacier";
const locale = q.get("locale") ?? "en-US";
const W = Number(q.get("w") ?? 1600);
const H = Number(q.get("h") ?? 900);
const M = window.MESSAGES[locale];
document.documentElement.dataset.theme = themeId;
document.documentElement.lang = locale === "zh-CN" ? "zh-CN" : "en";

// ---------- icons: stroke width per size tier (24-grid units) ----------
const SW = { 12: 2.5, 14: 2.1429, 16: 2.25, 20: 1.8, 32: 1.5 };
function icon(name, size = 16, cls = "") {
  const i = window.ICONS[name];
  if (!i) throw new Error(`no icon ${name}`);
  return `<svg class="ic ${cls}" width="${size}" height="${size}" viewBox="0 0 24 24" fill="${i.fill ? "currentColor" : "none"}" stroke="currentColor" stroke-width="${SW[size]}" stroke-linecap="round" stroke-linejoin="round">${i.inner}</svg>`;
}
const esc = (s) => String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;");
const px = (o) => Object.entries(o).map(([k, v]) => `${k}:${typeof v === "number" ? `${v}px` : v}`).join(";");

// ---------- layout (logical px) ----------
const r4 = (v) => Math.round(v / 4) * 4;
const clamp = (lo, v, hi) => Math.min(hi, Math.max(lo, v));
const hierW = r4(clamp(240, 0.1625 * W, 300));
const inspW = r4(clamp(300, 0.2 * W, 380));
const dockH = H - 40 - 24 - 4;
const bottomH = r4(clamp(180, 0.26 * dockH, 320));
const midX = 4 + hierW + 4;
const midW = W - 4 - hierW - 4 - 4 - inspW - 4;
const inspX = midX + midW + 4;
const vpH = dockH - bottomH - 4;
const img = { w: midW, h: vpH - 32 };
const playing = screen === "play";

// ---------- header ----------
function header() {
  const start = screen === "start";
  const winX = W - 138;
  const setX = winX - 8 - 28;
  const themeX = setX - 4 - 28;
  const layX = themeX - 8 - 112;
  const palX = (start ? themeX : layX) - 8 - 240;
  const menuOpen = screen === "menu";
  let h = `<div class="abs" style="${px({ left: 0, top: 0, width: 40, height: 40 })}"><div class="btn ${menuOpen ? "press" : ""}" style="width:40px;height:40px;border-radius:0;color:var(--text-primary)">${icon("brand", 20)}</div></div>`;
  if (start) {
    h += `<div class="abs row strong" style="${px({ left: 44, top: 12 })}">icicle</div>`;
  } else {
    h += `<div class="abs row" style="${px({ left: 44, top: 6, height: 28 })}">
      <div class="btn hdr-proj c1 strong">realtime-gi${icon("chevron-down", 14, "c3")}</div>
      <div class="c3" style="padding:0 4px">/</div>
      <div class="btn hdr-proj c1">main.iscene<span class="dot" style="background:var(--text-secondary);margin-left:2px"></span>${icon("chevron-down", 14, "c3")}</div></div>`;
    const segX = W / 2 - 48;
    const seg = playing
      ? `<div class="seg running"><div class="btn on-run hover">${icon("stop", 16)}</div><div class="btn">${icon("pause", 16)}</div><div class="btn">${icon("step", 16)}</div></div>`
      : `<div class="seg"><div class="btn">${icon("play", 16)}</div><div class="btn dis">${icon("pause", 16)}</div><div class="btn dis">${icon("step", 16)}</div></div>`;
    h += `<div class="abs" style="${px({ left: segX, top: 6 })}">${seg}</div>`;
    if (playing) h += `<div class="abs c2" style="${px({ left: segX + 96 + 8, top: 12 })}">${M.playing} · 00:12.4</div>`;
    h += `<div class="abs btn c1" style="${px({ left: layX, top: 6, height: 28, padding: "0 8px", "max-width": 112 })}">${icon("layout", 16, "c2")}<span>${M.layoutDefault}</span>${icon("chevron-down", 14, "c3")}</div>`;
  }
  h += `<div class="abs search ${screen === "palette" ? "" : ""}" style="${px({ left: palX, top: 6, width: 240 })}">${icon("search", 14, "c3")}<span class="c3 grow">${M.searchCommands}</span><span class="keycap">Ctrl K</span></div>`;
  h += `<div class="abs btn b28" style="${px({ left: themeX, top: 6 })}">${icon("theme", 20)}</div>`;
  h += `<div class="abs btn b28" style="${px({ left: setX, top: 6 })}">${icon("settings", 20)}</div>`;
  h += `<div class="abs row" style="${px({ left: winX, top: 0 })}"><div class="winbtn">${icon("window-minimize", 16)}</div><div class="winbtn">${icon("window-maximize", 16)}</div><div class="winbtn">${icon("close", 16)}</div></div>`;
  return h;
}

// ---------- tabs ----------
function tabs(list, { focused = false, bare = false, actions = "" } = {}) {
  let h = `<div class="tabs">`;
  for (const t of list) {
    h += `<div class="tab ${t.active ? "active" : ""}">${icon(t.icon, 16)}<span>${esc(t.title)}</span>${t.closable ? `<div class="xslot">${t.active ? icon("close", 12, "c3") : ""}</div>` : ""}${t.active ? `<div class="ind ${focused ? "focus" : ""}"></div>` : ""}</div>`;
  }
  h += `<div class="tabactions">${actions}</div></div>`;
  return h;
}

// ---------- hierarchy ----------
const ENTITIES = [
  [0, "camera", "camera"],
  [0, "room", "entity", "open"],
  [1, "floor", "mesh"], [1, "back-wall", "mesh"], [1, "left-red-wall", "mesh"], [1, "right-green-wall", "mesh"],
  [1, "ceiling-back", "mesh"], [1, "ceiling-front", "mesh"],
  [1, "emissive-strips", "entity", "closed"],
  [0, "moving-occluder", "mesh"], [0, "matte-sphere", "mesh"], [0, "chrome-sphere", "mesh"],
  [0, "toon-mascot", "mesh", null, "sel"],
];
function hierarchy(focused) {
  const sel = focused ? "sel" : "sel-u";
  let rows = "";
  for (const [depth, name, kind, open, s] of ENTITIES) {
    const chev = open === "open" ? icon("chevron-down", 14) : open === "closed" ? icon("chevron-right", 14) : "";
    rows += `<div class="trow ${s ? sel : ""}" style="padding-left:${8 + depth * 12}px"><div class="chev">${chev}</div>${icon(kind, 16, "kind")}<span class="ell">${esc(name)}</span></div>`;
  }
  return `<div class="island" style="${px({ left: 4, top: 40, width: hierW, height: dockH })}">
    ${tabs([{ icon: "hierarchy", title: M.panels.hierarchy, active: true, closable: true }], { focused, actions: `<div class="btn b24">${icon("add", 16)}</div><div class="btn b24">${icon("more", 16)}</div>` })}
    <div class="toolbar"><div class="field-search grow">${icon("search", 14)}<span class="ell">${M.filterEntities}</span></div><div class="btn b24">${icon("filter", 16)}</div></div>
    <div class="tree">${rows}</div></div>`;
}

// ---------- inspector ----------
// vals: [text, modified] pairs; equal-to-default values are text.secondary, changed ones text.primary
function vec(vals, unit = "") {
  return vals.map(([v, m], i) => `<div class="input vec"><span class="ax ax-${"xyz"[i]}">${"XYZ"[i]}</span><span class="v ${m ? "mod" : ""}">${v}</span>${unit ? `<span class="unit">${unit}</span>` : ""}</div>`).join("");
}
function frow(label, val, mod = false, labelTail = "") {
  return `<div class="frow"><div class="lbl row"><span class="ell grow">${esc(label)}</span>${labelTail}</div><div class="val">${val}</div><div class="rst">${mod ? icon("reset", 14) : ""}</div></div>`;
}
function cardH(ic, title) {
  return `<div class="card-h"><div class="chev">${icon("chevron-down", 14)}</div>${icon(ic, 16, "kind")}<span class="grow ell">${esc(title)}</span><div class="btn b20">${icon("more", 16)}</div></div>`;
}
function inspectorBody() {
  const F = M.fields;
  const rot = playing ? [["0.0"], ["47.3", true], ["0.0"]] : [["0.0"], ["0.0"], ["0.0"]];
  return `<div class="insp-head">${icon("mesh", 16, "c2")}<div class="input grow">toon-mascot</div><div class="btn b24">${icon("visible", 16)}</div></div>
    ${cardH("transform", M.components.transform)}
    ${frow(F.position, vec([["0.0"], ["0.0"], ["0.7", true]], "m"), true)}
    ${frow(F.rotation, vec(rot, "°"), playing)}
    ${frow(F.scale, vec([["1.0"], ["1.0"], ["1.0"]]), false, `<div class="btn c3" style="width:16px;height:20px">${icon("link", 14)}</div>`)}
    ${cardH("mesh", M.components.meshRenderer)}
    ${frow(F.mesh, `<div class="input grow"><div class="thumb16"><img src="img/thumb-mascot.png"></div><span class="ell grow">mascot.glb › Mascot</span>${icon("pick-entity", 14, "c3")}</div>`)}
    ${frow(F.castShadows, `<div class="check on">${icon("check", 12)}</div>`)}
    ${frow(F.receiveShadows, `<div class="check on">${icon("check", 12)}</div>`)}
    ${cardH("component", M.components.spin)}
    ${frow(F.speed, `<div class="input grow"><span class="v mod">0.65</span></div>`, true)}
    ${frow(F.axis, vec([["0.0"], ["1.0"], ["0.0"]]))}
    <div style="padding:12px"><div class="sbtn">${icon("add", 16, "c2")}${M.addComponent}</div></div>`;
}
function slider(t, opts = {}) {
  const grad = opts.grad ? ` grad` : "";
  const trk = opts.grad ? `style="background:${opts.grad}"` : "";
  return `<div class="slider${grad}"><div class="trk" ${trk}></div>${opts.grad ? "" : `<div class="fill" style="width:${t * 100}%"></div>`}<div class="thumb" style="left:calc(${t * 100}% - 6px)"></div></div>`;
}
// numeric field with a soft range: neutral fill bar inside the field, no separate slider
function numFill(v, t) {
  return `<div class="input grow fillbar"><div class="fb" style="width:${t * 100}%"></div><span class="rel">${v}</span></div>`;
}
function colorPopover() {
  const T = M.theme;
  const track = (lbl, t, grad, v, focus = false) => `<div class="row" style="gap:8px;height:28px"><span class="c2" style="width:12px">${lbl}</span>${slider(t, { grad })}<div class="input num ${focus ? "focus" : ""}">${v}</div></div>`;
  return `<div class="float el-mid popover" id="accent-popover">
    <div class="row" style="gap:8px;height:28px;margin-bottom:4px"><div class="swatch" style="width:24px;height:24px;border-radius:4px;background:oklch(0.70 0.14 235)"></div><div class="input grow">oklch(0.70 0.14 235)</div><div class="input" style="width:72px">#24ABE8</div></div>
    ${track("L", 0.7, "linear-gradient(in oklab to right, oklch(0.2 0.14 235), oklch(0.95 0.14 235))", "0.70")}
    ${track("C", 0.14 / 0.37, "linear-gradient(in oklab to right, oklch(0.7 0 235), oklch(0.7 0.37 235))", "0.14")}
    ${track("H", 235 / 360, hueStops(0.7, 0.14), "235", true)}</div>`;
}
function hueStops(L, C) {
  const s = [];
  for (let h = 0; h <= 360; h += 30) s.push(`oklch(${L} ${C} ${h})`);
  return `linear-gradient(in oklab to right, ${s.join(",")})`;
}
function themeEditorBody() {
  const T = M.theme;
  const lab = (x) => `<div class="lbl">${esc(x)}</div>`;
  const row = (l, v) => `<div class="frow">${lab(l)}<div class="val">${v}</div></div>`;
  const tok = window.TOKENS.find((t) => t.id === themeId);
  const checks = [...tok.checks].sort((a, b) => a.ratio / a.floor - b.ratio / b.floor).slice(0, 6);
  return `<div class="frow">${lab(T.name)}<div class="val"><div class="input grow">Glacier</div></div></div>
    <div class="frow">${lab(T.mode)}<div class="val"><div class="segc"><div class="cur">${T.dark}</div><div>${T.light}</div></div></div></div>
    <div class="caption c3" style="padding:0 12px 4px 112px">${T.builtinNote}</div>
    <div class="sect heading">${T.seeds}</div>
    ${row(T.baseHue, numFill("250", 250 / 360))}
    ${row(T.baseChroma, numFill("0.010", 0.01 / 0.04))}
    ${row(T.accent, `<div class="input grow press-ring" id="accent-field"><div class="swatch" style="background:oklch(0.70 0.14 235)"></div><span class="ell grow">oklch(0.70 0.14 235)</span></div>`)}
    ${row(T.highlight, `<div class="input grow"><div class="swatch" style="background:oklch(0.72 0.17 55)"></div><span class="ell grow">oklch(0.72 0.17 55)</span></div>`)}
    ${row(T.contrast, numFill("0.50", 0.5))}
    <div class="sect heading">${T.overrides}</div>
    <div class="crow c3">${T.noOverrides}</div>
    <div class="sect heading row" style="gap:8px">${T.report}<span class="caption c2" style="font-weight:400;margin-left:auto">${T.allPass}</span></div>
    ${checks.map((c) => `<div class="crow">${icon("success", 14, "cs")}<span class="mono ell grow c2" style="font-size:11px">${c.fg} / ${c.bg.replace("surface.", "")}</span><span class="caption c1">${c.ratio.toFixed(2)}</span><span class="caption c3" style="width:28px;text-align:right">≥ ${c.floor}</span></div>`).join("")}
    <div class="row" style="gap:8px;padding:16px 12px 12px;justify-content:flex-end"><div class="sbtn">${T.revert}</div><div class="pbtn">${T.saveAs}</div></div>`;
}
function inspector(focusTheme) {
  const te = screen === "theme-editor";
  const list = [{ icon: "inspector", title: M.panels.inspector, active: !te, closable: true }];
  if (te) list.push({ icon: "theme-editor", title: M.panels.themeEditor, active: true, closable: true });
  const actions = te ? `<div class="btn b24">${icon("more", 16)}</div>` : `<div class="btn b24">${icon("lock", 16)}</div><div class="btn b24">${icon("more", 16)}</div>`;
  return `<div class="island" style="${px({ left: inspX, top: 40, width: inspW, height: dockH })}">
    ${tabs(list, { focused: focusTheme, actions })}<div style="overflow:hidden">${te ? themeEditorBody() : inspectorBody()}</div></div>`;
}

// ---------- viewport ----------
function project(p) {
  // scene camera: translation (0, 2.1, 5), pitch from quaternion x = -0.075, fovY 0.85 rad
  const th = 2 * Math.asin(-0.075);
  const d = [p[0], p[1] - 2.1, p[2] - 5];
  const c = Math.cos(-th);
  const s = Math.sin(-th);
  const y = d[1] * c - d[2] * s;
  const z = d[1] * s + d[2] * c;
  const t = Math.tan(0.425);
  const aspect = img.w / img.h;
  return [((d[0] / (-z * t * aspect) + 1) / 2) * img.w, ((1 - y / (-z * t)) / 2) * img.h];
}
function gizmo() {
  // drawn by the Edit App into its own frame (Debug Draw), so it is part of the image
  const o = [0, 0.55, 0.7];
  const O = project(o);
  const L = 88;
  const axes = [["x", [1, 0, 0]], ["y", [0, 1, 0]], ["z", [0, 0, 1]]];
  let s = "";
  const ends = {};
  for (const [k, v] of axes) {
    const P = project([o[0] + v[0] * 0.1, o[1] + v[1] * 0.1, o[2] + v[2] * 0.1]);
    let dx = P[0] - O[0];
    let dy = P[1] - O[1];
    const n = Math.hypot(dx, dy);
    const len = k === "z" ? L * 0.62 : L;
    dx /= n; dy /= n;
    const E = [O[0] + dx * len, O[1] + dy * len];
    ends[k] = [dx, dy];
    const col = `var(--gizmo-${k})`;
    const hb = 11;
    const hl = 18;
    const tip = [E[0] + dx * hl, E[1] + dy * hl];
    s += `<line x1="${O[0] + dx * 10}" y1="${O[1] + dy * 10}" x2="${E[0]}" y2="${E[1]}" stroke="${col}" stroke-width="3" stroke-linecap="butt"/>`;
    s += `<polygon points="${tip[0]},${tip[1]} ${E[0] - dy * hb / 2},${E[1] + dx * hb / 2} ${E[0] + dy * hb / 2},${E[1] - dx * hb / 2}" fill="${col}"/>`;
  }
  const plane = (a, b, col) => {
    const k = 22;
    const g = 10;
    const p1 = [O[0] + ends[a][0] * g + ends[b][0] * g, O[1] + ends[a][1] * g + ends[b][1] * g];
    const p2 = [p1[0] + ends[a][0] * k, p1[1] + ends[a][1] * k];
    const p3 = [p2[0] + ends[b][0] * k, p2[1] + ends[b][1] * k];
    const p4 = [p1[0] + ends[b][0] * k, p1[1] + ends[b][1] * k];
    return `<polygon points="${[p1, p2, p3, p4].map((p) => p.join(",")).join(" ")}" fill="${col}" fill-opacity="0.35" stroke="${col}" stroke-width="1.5"/>`;
  };
  s = plane("x", "y", "var(--gizmo-z)") + plane("x", "z", "var(--gizmo-y)") + s;
  s += `<rect x="${O[0] - 5}" y="${O[1] - 5}" width="10" height="10" rx="1" fill="#F2F2F2" stroke="rgb(0 0 0 / 0.35)" stroke-width="1"/>`;
  return `<svg class="abs" style="left:0;top:0" width="${img.w}" height="${img.h}">${s}</svg>`;
}
function compass() {
  const c = 32;
  const r = 22;
  const dirs = [["X", [1, 0, 0]], ["Y", [0, 1, 0]], ["Z", [0, 0, 1]]];
  const th = 2 * Math.asin(-0.075);
  const pr = (v) => {
    const cc = Math.cos(-th);
    const ss = Math.sin(-th);
    return [v[0], -(v[1] * cc - v[2] * ss)];
  };
  let back = "";
  let front = "";
  for (const [k, v] of dirs) {
    const [x, y] = pr(v);
    const col = `var(--gizmo-${k.toLowerCase()})`;
    back += `<circle cx="${c - x * r}" cy="${c - y * r}" r="5" fill="none" stroke="${col}" stroke-width="1.5" opacity="0.9"/>`;
    front += `<line x1="${c}" y1="${c}" x2="${c + x * (r - 7)}" y2="${c + y * (r - 7)}" stroke="${col}" stroke-width="2" stroke-linecap="round"/><circle cx="${c + x * r}" cy="${c + y * r}" r="7.5" fill="${col}"/><text x="${c + x * r}" y="${c + y * r + 4}" text-anchor="middle" font-size="11" font-weight="600" fill="#101215">${k}</text>`;
  }
  return `<svg class="abs" style="${px({ right: 8, bottom: 8 })}" width="64" height="64">${back}${front}</svg>`;
}
function viewportGroup() {
  const V = M.vp;
  const vpTabs = [
    { icon: "viewport", title: M.panels.viewport, active: !playing },
    { icon: "game", title: M.panels.game, active: playing, closable: true },
  ];
  const focused = playing || screen === "default-vp";
  const actions = playing ? `<span class="caption c3" style="padding-right:8px">${M.releaseInput}</span>` : `<div class="btn b24">${icon("maximize-panel", 16)}</div><div class="btn b24">${icon("more", 16)}</div>`;
  const frame = playing ? "play" : "edit";
  const imgFile = `img/${frame}-${img.w}x${img.h}.png`;
  let ov = "";
  if (!playing) {
    const tt = M.tooltipMove;
    ov += `<div class="abs row" style="${px({ left: 8, top: 8, gap: 4 })}">
      <div class="vgroup rel"><div class="btn">${icon("select", 16)}</div><div class="btn on hover">${icon("translate", 16)}</div><div class="btn">${icon("rotate", 16)}</div><div class="btn">${icon("scale", 16)}</div></div>
      <div class="vgroup rel"><div class="btn txt">${icon("space-world", 16)}${V.world}</div><div class="btn txt">${icon("snap", 16)}0.5 m${icon("chevron-down", 14, "c3")}</div><div class="btn txt">${icon("snap-angle", 16)}15°${icon("chevron-down", 14, "c3")}</div></div>
      <div class="vgroup rel"><div class="btn txt">${V.perspective}${icon("chevron-down", 14, "c3")}</div></div></div>`;
    ov += `<div class="vgroup" style="${px({ right: 8, top: 8 })}"><div class="btn txt">${V.lit}${icon("chevron-down", 14, "c3")}</div><div class="btn txt">${icon("show-flags", 16)}${icon("chevron-down", 14, "c3")}</div><div class="btn txt">${icon("viewport-cells", 16)}${icon("chevron-down", 14, "c3")}</div></div>`;
    ov += `<div class="vstats mono" style="${px({ left: 8, bottom: 8 })}">60 fps · 16.6 ms<br>CPU 4.1 ms · GPU 9.8 ms</div>`;
    ov += compass();
    if (screen === "default") {
      ov += `<div class="float el-low tooltip" style="${px({ left: 8 + 4 + 28 - 12, top: 8 + 4 + 24 + 8 })}"><div class="tt">${tt[0]}<span class="kbd" style="margin-left:auto">${tt[1]}</span></div><div class="td">${tt[2]}</div></div>`;
    }
  } else {
    ov += `<div class="vgroup" style="${px({ left: 8, top: 8 })}"><div class="btn txt">${V.free}${icon("chevron-down", 14, "c3")}</div><div class="btn txt">1×${icon("chevron-down", 14, "c3")}</div></div>`;
    ov += `<div class="vgroup" style="${px({ right: 8, top: 8 })}"><div class="btn txt">${V.stats}</div></div>`;
  }
  return `<div class="island bare" style="${px({ left: midX, top: 40, width: midW, height: vpH })}">
    ${tabs(vpTabs, { focused, actions })}
    <div class="vimg ${playing ? "play-ring" : ""}" style="${px({ left: 0, top: 32, width: img.w, height: img.h })}"><img class="frame" src="${imgFile}" width="${img.w}" height="${img.h}">${playing ? "" : gizmo()}${ov}</div></div>`;
}

// ---------- assets ----------
const measureCtx = document.createElement("canvas").getContext("2d");
function midEllipsis(t, maxPx, font = "400 11px Inter") {
  measureCtx.font = font;
  if (measureCtx.measureText(t).width <= maxPx) return t;
  for (let keep = t.length - 1; keep > 2; keep--) {
    const c = `${t.slice(0, Math.ceil(keep / 2))}…${t.slice(t.length - Math.floor(keep / 2))}`;
    if (measureCtx.measureText(c).width <= maxPx) return c;
  }
  return t;
}
const ASSETS = [
  ["chrome.imaterial", "thumb-chrome", "material"], ["emissive_strip.imaterial", "thumb-emissive_strip", "material"],
  ["green_wall.imaterial", "thumb-green_wall", "material"], ["matte_orb.imaterial", "thumb-matte_orb", "material"],
  ["neutral.imaterial", "thumb-neutral", "material"], ["occluder.imaterial", "thumb-occluder", "material"],
  ["red_wall.imaterial", "thumb-red_wall", "material"],
];
function assets() {
  const cells = ASSETS.map(([n, th, type]) => `<div class="acell"><div class="th"><img src="img/${th}.png"><div class="bar" style="background:var(--assetType-${type})"></div></div><div class="nm caption">${midEllipsis(n.replace(/\.[a-z]+$/, ""), 84)}</div></div>`).join("");
  const crumbs = `<div class="row c2" style="gap:2px">${icon("folder", 16, "c3")}<span style="margin-left:6px">${M.panels.assets}</span>${icon("chevron-right", 14, "c3")}<span class="c1">materials</span></div>`;
  return `<div class="island" style="${px({ left: midX, top: 40 + vpH + 4, width: midW, height: bottomH })}">
    ${tabs([{ icon: "folder", title: M.panels.assets, active: true, closable: true }, { icon: "console", title: M.panels.console, closable: true }], { actions: `<div class="btn b24">${icon("view-grid", 16)}</div><div class="btn b24">${icon("more", 16)}</div>` })}
    <div class="toolbar" style="padding-left:12px">${crumbs}<div class="grow"></div><div class="field-search" style="width:200px">${icon("search", 14)}<span class="ell">${M.filterAssets}</span></div></div>
    <div class="agrid">${cells}</div></div>`;
}

// ---------- status bar ----------
function statusBar() {
  const S = M.status;
  const st = playing
    ? `<div class="it"><span class="dot" style="background:var(--play-running)"></span>${M.playing}</div>`
    : `<div class="it c3"><span class="dot ring"></span>${M.edit}</div>`;
  return `<div class="status" style="top:${H - 24}px">${st}<div class="it">${S.saved}</div>
    <div class="it" style="gap:12px"><span class="row" style="gap:4px">${icon("error", 12)}0</span><span class="row cw" style="gap:4px">${icon("warning", 12)}2</span></div>
    <div class="grow"></div><div class="it">${S.selection}</div><div class="it">${S.frame}</div><div class="it">${S.gpu}</div></div>`;
}

// ---------- floating layers ----------
function mainMenu() {
  let items = M.menus.map((m, i) => `<div class="mi ${i === 0 ? "hover" : ""}">${m}<span class="sub">${icon("chevron-right", 14)}</span></div>`).join("");
  let sub = "";
  for (const it of M.fileMenu) {
    if (it === "-") { sub += `<div class="msep"></div>`; continue; }
    const [t, k] = it;
    const hov = t === M.fileMenu[2][0] ? "hover" : "";
    sub += `<div class="mi ${hov}">${t}${k === ">" ? `<span class="sub">${icon("chevron-right", 14)}</span>` : k ? `<span class="kbd">${k}</span>` : ""}</div>`;
  }
  return `<div class="abs" style="${px({ left: 8, top: 44, display: "flex", "align-items": "flex-start" })}"><div class="float el-mid menu rel">${items}</div>
    <div class="float el-mid menu rel" style="margin-left:4px">${sub}</div></div>`;
}
function palette() {
  const P = M.palette;
  const pw = Math.min(Math.round(0.62 * W), 600);
  const rows = P.results.map(([ic, menu, title, k], i) => {
    const t = title.replace(/^(Save|保存|.*?另存为)/, (m) => `<b>${m}</b>`);
    const keys = k ? `<span class="kbd">${k}</span>` : "";
    return `<div class="pr ${i === 0 ? "sel" : ""}">${icon(ic, 16)}<span class="grow ell t">${menu}${P.sep}${t}</span><span class="row" style="gap:4px">${keys}</span></div>`;
  }).join("");
  return `<div class="float el-high palette" style="${px({ left: Math.round((W - pw) / 2), top: 48, width: pw })}">
    <div class="pin">${icon("search", 16, "c3")}<span>${P.query}</span><span class="caret"></span></div><div class="list">${rows}</div></div>`;
}

// ---------- start screen ----------
function startScreen() {
  const S = M.start;
  const colX = Math.round((W - 880) / 2);
  const fld = (l, v, extra = "") => `<div class="row" style="gap:8px;height:28px"><div class="c2" style="width:64px">${l}</div><div class="input grow">${v}</div>${extra}</div>`;
  const recent = S.projects.map(([n, p, t], i) => {
    const missing = n === "old-proj";
    return `<div class="rrow ${i === 0 ? "hover" : ""}">${icon("folder", 16, "c2")}<span class="c1" style="width:120px">${n}</span>${missing ? `<span class="row cw" style="gap:6px">${icon("warning", 14)}${S.notFound}</span><span class="c3 ell grow">${p}</span><span class="c2">${S.remove}</span>` : `<span class="c3 ell grow">${p}</span><span class="c3">${t}</span>`}</div>`;
  }).join("");
  return `<div class="island" style="${px({ left: 4, top: 40, width: W - 8, height: H - 44 })}">
    <div class="abs" style="${px({ left: colX - 4, top: 96, width: 320 })}">
      <div class="heading" style="margin-bottom:12px">${S.newProject}</div>
      <div class="row" style="gap:16px;margin-bottom:16px">
        <div class="tcard sel">${icon("mesh", 32)}<span class="strong">${S.template3d}</span><span class="caption c2">${S.templateHint3d}</span></div>
        <div class="tcard">${icon("sprite", 32)}<span class="strong">${S.template2d}</span><span class="caption c3">${S.templateHint2d}</span></div></div>
      <div style="display:flex;flex-direction:column;gap:8px">${fld(S.name, "my-game")}${fld(S.location, "~/games", `<div class="sbtn">${S.browse}</div>`)}</div>
      <div class="row" style="justify-content:flex-end;margin-top:16px"><div class="pbtn">${S.create}</div></div></div>
    <div class="abs" style="${px({ left: colX - 4 + 360, top: 96, width: 520 })}">
      <div class="row" style="margin-bottom:12px"><div class="heading grow">${S.recent}</div><div class="btn c2" style="height:20px;padding:0 4px;margin-right:-4px">${icon("folder-open", 16)}<span class="c1">${S.open}</span><span class="kbd">Ctrl+O</span></div></div>
      ${recent}</div></div>`;
}

// ---------- compose ----------
function compose() {
let html = header();
if (screen === "start") {
  html += startScreen();
} else {
  const hierFocused = screen === "default" || screen === "menu" || screen === "palette";
  html += hierarchy(hierFocused);
  html += viewportGroup();
  html += assets();
  html += inspector(screen === "theme-editor");
  html += statusBar();
  if (playing) {
    const tt = M.tooltipStop;
    html += `<div class="float el-low tooltip" style="${px({ left: W / 2 - 48 - 8, top: 6 + 28 + 8 })}"><div class="tt">${tt[0]}<span class="kbd" style="margin-left:auto">${tt[1]}</span></div><div class="td">${tt[2]}</div></div>`;
  }
}
if (screen === "menu") html += mainMenu();
if (screen === "palette") html += palette();
if (screen === "theme-editor") html += colorPopover();
const root = document.getElementById("root");
root.style.width = `${W}px`;
root.style.height = `${H}px`;
root.innerHTML = html;
const pop = document.getElementById("accent-popover");
if (pop) {
  // Popover anchored bottom-end of its field, offset 4 (the Portal rule)
  const r = document.getElementById("accent-field").getBoundingClientRect();
  pop.style.left = `${Math.round(r.right - 288)}px`;
  pop.style.top = `${Math.round(r.bottom + 4)}px`;
}
// tnum only on digit runs (with the . , : between digits), so hyphens in names stay proportional
const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
const texts = [];
while (walker.nextNode()) if (/\d/.test(walker.currentNode.nodeValue)) texts.push(walker.currentNode);
for (const t of texts) {
  if (t.parentElement.closest("svg")) continue;
  const span = document.createElement("span");
  span.innerHTML = esc(t.nodeValue).replace(/\d+(?:[.,:]\d+)*/g, (m) => `<span class="tnum">${m}</span>`);
  t.replaceWith(span);
}
}
Promise.all([document.fonts.load("400 11px Inter"), document.fonts.load("500 12px Inter"), document.fonts.load("400 12px 'Noto Sans SC'", "中"), document.fonts.load("400 12px 'JetBrains Mono'")]).then(() => {
  compose();
  return document.fonts.ready;
}).then(() => { document.body.dataset.ready = "1"; });
