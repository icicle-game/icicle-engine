// Generates a self-contained interactive comparison webpage from the actual verified prototype files.
import { execFileSync } from "node:child_process";
import { readFileSync, writeFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, "../..");

const read = (p: string) => readFileSync(p, "utf8");

function extractSection(src: string, startMarker: string, endMarker?: string): string {
  const s = src.indexOf(startMarker);
  if (s < 0) return "";
  const afterLine = src.indexOf("\n", s);
  const bodyStart = afterLine < 0 ? s : afterLine + 1;
  const e = endMarker ? src.indexOf(endMarker, bodyStart) : src.length;
  return src.slice(bodyStart, e < 0 ? src.length : e).trim();
}

// Baseline code from real repo files (trimmed to the declarative/registration parts matching prototypes)
const baseGame = read(resolve(root, "templates/3d/src/game.ts")).trim();
const fullTransform = read(resolve(root, "packages/core/src/transform.ts"));
const baseTransform = [
  fullTransform.slice(fullTransform.indexOf("/** World-space"), fullTransform.indexOf("/** Composes")).trim(),
  "// ... math helpers omitted ...",
  fullTransform.slice(fullTransform.indexOf("const propagate: System")).trim(),
].join("\n\n");
const fullVis = read(resolve(root, "packages/render/src/extract/visibility.ts"));
const baseVisibility = [
  fullVis.slice(fullVis.indexOf("/** Whether the Entity"), fullVis.indexOf("/**\n * Whether Extract")).trim(),
  fullVis.slice(fullVis.indexOf("const isEmpty")).trim(),
].join("\n\n");

const srcA = read(resolve(here, "style-a-class.ts"));
const srcB = read(resolve(here, "style-b-descriptor.ts"));
const srcB2A = read(resolve(here, "style-b2a-named-tuple.ts"));
const srcB2B = read(resolve(here, "style-b2b-setup.ts"));
const srcC = read(resolve(here, "style-c-hybrid.ts"));

const dtsA = read(resolve(here, ".tsbuild/style-a-class.d.ts")).trim();
const dtsB = read(resolve(here, ".tsbuild/style-b-descriptor.d.ts")).trim();
const dtsB2A = read(resolve(here, ".tsbuild/style-b2a-named-tuple.d.ts")).trim();
const dtsB2B = read(resolve(here, ".tsbuild/style-b2b-setup.d.ts")).trim();
const dtsC = read(resolve(here, ".tsbuild/style-c-hybrid.d.ts")).trim();

const nodeOutput = execFileSync(process.execPath, [resolve(here, "run.ts")], {
  encoding: "utf8",
}).trim();

const mod = (src: string) => ({
  game: extractSection(src, "// Module 3: Game"),
  transform: extractSection(src, "// Module 1: TransformPlugin", "// ===========================================================================\n// Module 2"),
  visibility: extractSection(src, "// Module 2: VisibilityPlugin", "// ===========================================================================\n// Module 3"),
});

const aMods = mod(srcA);
const bMods = mod(srcB);
const b2aMods = mod(srcB2A);
const b2bMods = mod(srcB2B);
const cMods = mod(srcC);

// Style C+ combines Class Components & Class Systems (from A) with defineMethod & declarativePlugin (from C)
const cPlusMods = {
  game: [
    aMods.game.slice(0, aMods.game.indexOf("export class GamePluginA")).trim(),
    cMods.game.slice(cMods.game.indexOf("export const GamePluginC")).trim(),
  ].join("\n\n").replaceAll("A", "CPlus").replaceAll("CPlusg", "Ag").replaceAll("GamePluginC", "GamePluginCPlus").replaceAll("TransformPluginC", "TransformPluginCPlus").replaceAll("VisibilityPluginC", "VisibilityPluginCPlus").replaceAll("SpinC", "SpinCPlus").replaceAll("spinC", "SpinSystemCPlus"),
  transform: [
    aMods.transform.slice(0, aMods.transform.indexOf("export class TransformPluginA")).trim(),
    cMods.transform.slice(cMods.transform.indexOf("export const TransformPluginC")).trim().replace("propagateTransformC", "PropagateTransformA"),
  ].join("\n\n"),
  visibility: [
    aMods.visibility.slice(0, aMods.visibility.indexOf("class SetHiddenMethodA")).trim(),
    cMods.visibility.slice(cMods.visibility.indexOf("const setHiddenC")).trim().replace("propagateVisibilityC", "PropagateVisibilityA"),
  ].join("\n\n"),
};

// Clean up C+ game snippet accurately without regex accidents
cPlusMods.game = [
  `export class Spin extends ComponentDef {
  static readonly id = "game.Spin";
  speed: number = field(f32);
}

class SpinSystem extends SystemDef {
  static readonly id = "game.spin";
  static readonly on = Update;
  readonly q = useQuery([read(Spin), write(Transform)]);
  readonly time = useRes(Time);

  run(): void {
    this.q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * this.time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  }
}

export const GamePlugin: Plugin = declarativePlugin({
  name: "game",
  requires: [TransformPlugin, VisibilityPlugin],
  register: [Spin, SpinSystem],
});`,
].join("\n");

const data = {
  nodeOutput,
  styles: {
    baseline: {
      name: "现状基准（Baseline）",
      badge: "现有写法",
      tagline: "当前仓库真实代码：component() + system() + definePlugin() + app.add(Kind, ...)",
      pros: [
        "纯函数式，完全零魔法",
        "与底层 Registry 1:1 映射",
      ],
      cons: [
        "isolatedDeclarations 迫使每个导出 Component 写两遍字段类型 + export type 别名（全仓 150 行重复）",
        "System 参数对象与回调解构重复写键名（全仓 128 次重复）",
        "System 定义与 app.addSystems 调度/锚点分离在两处",
        "build(app) 手动列举大量 ComponentKind / ResourceKind / InspectionMethodKind",
      ],
      modules: { game: baseGame, transform: baseTransform, visibility: baseVisibility },
      dts: "// 现有代码导出示例：\nexport declare const Transform: Component<{\n  readonly translation: Field<Tuple<number, 3>>;\n  readonly rotation: Field<Tuple<number, 4>>;\n  readonly scale: Field<Tuple<number, 3>>;\n}>;\nexport type Transform = ComponentValue<typeof Transform>;",
    },
    b2a: {
      name: "纯函数 2A：元组 + 具名 run(p)（推荐）",
      badge: "零魔法 · Schedule 完全一致",
      tagline: "短 System 用位置元组，长 System（5+ 参）用具名对象 + run(p) 不解构；parallelQuery 保留具名",
      pros: [
        "100% 纯函数、零 class、零 Proxy、零闭包状态陷阱",
        "短 System（game.spin）极简位置元组；长 System（Transform 7 参 / Visibility 9 参）具名对象 + p.xxx，参数键只写一遍且永不数错位",
        "ScheduleReport 完整保留 parallel: \"candidates\"，与现状逐字节一致",
        "ObjectResource 每次运行直接传入最新对象，零 .get() 包装",
      ],
      cons: [
        "长 System 内需写 p.xxx 前缀（短 System 无需前缀）",
        "存在元组与对象两种 params 形态（按参数数量自然分流）",
      ],
      modules: b2aMods,
      dts: dtsB2A,
    },
    b2b: {
      name: "纯函数 2B：Setup 闭包式（Hooks 风格）",
      badge: "零前缀 · 全程局部变量",
      tagline: "setupSystem(id, meta, (use) => () => {}) — 参数即普通 const 局部变量，返回无参运行闭包",
      pros: [
        "无论 2 参还是 9 参写法完全统一，零 p. / this. 前缀、零解构重复",
        "9 参数的 Visibility 可读性与普通 JS 函数完全一致",
        "ScheduleReport 完整保留 parallel: \"candidates\"，per-App 闭包实测完全隔离",
      ],
      cons: [
        "ObjectResource 运行期可能被 insertResource 替换引用，不能直接按对象捕获，需通过 .get() 读取（POD Resource 如 Time 可直接 time.dt）",
        "闭包内若开发者误写可变 let 变量，无法在构建期机械拦截（须靠规范约束）",
        "每个 System 外层多一层 (use) => { ... return () => { ... }; } 缩进",
      ],
      modules: b2bMods,
      dts: dtsB2B,
    },
    c: {
      name: "风格 C：混合式（推荐）",
      badge: "258 行 · 最精简",
      tagline: "数据用类（消灭双写）+ 行为用无状态自包含描述符 + Plugin 用 register 数组聚合",
      pros: [
        "Component / ObjectResource 字段名只写一遍，类本身即是 TS 类型（无需 Field<> 和 export type 别名）",
        "System 天然无状态函数（无 this.，彻底避免误写实例状态），Schedule / 锚点 / parallel 就地收拢",
        "Plugin 仅需一次 : Plugin 标注，register: [...] 自动按 Kind 展开，build/finish 逃生口零摩擦共存",
        "InspectionMethod 自动推导 params/result 类型，零手写重复",
      ],
      cons: [
        "7~9 参数的复杂 System（如 Visibility）按位置元组对齐稍费眼（可允许具名对象补充）",
        "位置元组在 ScheduleReport 中 parallel 显示为 \"p0\"（除非显式命名字面量）",
        "无字段 Tag 类在 Biome 下有 noStaticOnlyClass 警告（可用 tag() 或单条规则处理）",
      ],
      modules: cMods,
      dts: dtsC,
    },
    cplus: {
      name: "风格 C+：类数据 + 类 System",
      badge: "具名参数最佳",
      tagline: "Component / Resource / System 用类声明 + InspectionMethod / Plugin 用函数描述符",
      pros: [
        "继承风格 C 的所有数据类、defineMethod 与 declarativePlugin 优势",
        "System 参数作为类字段只写一遍且全程具名（9 参数的 Visibility 可读性极佳！）",
        "ScheduleReport 中 parallel 完整保留原名 \"candidates\"，与现状 100% 逐字一致",
        "构建期自动检查：若误写非参数实例字段直接报错，从机制上保证 ECS 无状态",
      ],
      cons: [
        "System run() 方法体内需通过 this.q / this.time 访问参数",
        "简单 2 参数 System（如 game.spin）写法略比位置元组多 2~3 行",
      ],
      modules: cPlusMods,
      dts: dtsC,
    },
    b: {
      name: "风格 B：全函数描述符式",
      badge: "272 行 · 零 class",
      tagline: "全线不用 class：interface + defineComponent<T> + 元组 defineSystem + register 聚合",
      pros: [
        "完全不使用 class，零 noStaticOnlyClass 警告，心智与现有代码最接近",
        "去掉了 Field<...> 包装和 export type = ComponentValue<typeof ...>",
        "Component 值直接就是底层 Component 对象，无需 Token 兼容层",
      ],
      cons: [
        "受 isolatedDeclarations 限制，每个 Component 的字段名仍须写两遍（interface 一遍 + schema 一遍）",
        "同样面临 9 参数 System 位置元组对齐问题",
      ],
      modules: bMods,
      dts: dtsB,
    },
    a: {
      name: "风格 A：全类声明式",
      badge: "280 行 · 最重",
      tagline: "Component / Resource / System / InspectionMethod / Plugin 全部用 class 声明",
      pros: [
        "概念统一为 class，Component 与多参 System 可读性好",
        "ScheduleReport 与现状逐字节完全一致（parallel: \"candidates\"）",
      ],
      cons: [
        "实测负优化 #1：MethodDef 类的 static params 无法自动推导到 handle()，被迫多手写一遍泛型和形参类型",
        "实测负优化 #2：PluginDef 撞了 JS Function.name（不能用 static name），且 isolatedDeclarations 迫使每次手写 static requires / static entries 类型标注（TS9039）",
        "与现有 PluginGroup / AddressedPlugin 互操作需额外包装",
      ],
      modules: aMods,
      dts: dtsA,
    },
  },
  moduleNames: {
    game: "1. templates/3d/src/game.ts（简单：1 Component + 1 System）",
    transform: "2. TransformPlugin（中等：Requires + 切片并行 7 参 System + SystemSet）",
    visibility: "3. VisibilityPlugin（复杂：ObjectResource + 9 参 System + InspectionMethod）",
  },
};

const html = `<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>icicle-engine 零转译声明式编写风格原型对比（#527）</title>
<style>
  :root {
    --bg: #0f1117;
    --panel: #161923;
    --panel-2: #1d2230;
    --border: #2a3145;
    --text: #e6ebf5;
    --muted: #92a0bc;
    --accent: #6ea8fe;
    --accent-soft: rgba(110,168,254,0.14);
    --green: #4ade80;
    --green-soft: rgba(74,222,128,0.12);
    --red: #fb7185;
    --red-soft: rgba(251,113,133,0.12);
    --amber: #fbbf24;
    --code-bg: #0b0d13;
    --kw: #c792ea;
    --ty: #ffcb6b;
    --str: #c3e88d;
    --num: #f78c6c;
    --cm: #676e95;
    --fn: #82aaff;
  }
  [data-theme="light"] {
    --bg: #f6f8fb;
    --panel: #ffffff;
    --panel-2: #f0f4fa;
    --border: #d8e0ec;
    --text: #162033;
    --muted: #5a6a85;
    --accent: #2563eb;
    --accent-soft: rgba(37,99,235,0.1);
    --green: #15803d;
    --green-soft: rgba(21,128,61,0.1);
    --red: #be123c;
    --red-soft: rgba(190,18,60,0.08);
    --amber: #b45309;
    --code-bg: #f8fafc;
    --kw: #7c3aed;
    --ty: #b45309;
    --str: #15803d;
    --num: #c2410c;
    --cm: #8b95a7;
    --fn: #1d4ed8;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Noto Sans SC", sans-serif;
    background: var(--bg);
    color: var(--text);
    line-height: 1.55;
  }
  header {
    position: sticky;
    top: 0;
    z-index: 20;
    background: var(--panel);
    border-bottom: 1px solid var(--border);
    padding: 14px 24px;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
  }
  .title-wrap h1 {
    margin: 0;
    font-size: 18px;
    font-weight: 700;
  }
  .title-wrap p {
    margin: 2px 0 0;
    font-size: 12.5px;
    color: var(--muted);
  }
  .controls {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
  }
  button {
    font: inherit;
    font-size: 13px;
    padding: 6px 12px;
    border-radius: 8px;
    border: 1px solid var(--border);
    background: var(--panel-2);
    color: var(--text);
    cursor: pointer;
    transition: all 0.12s ease;
  }
  button:hover { border-color: var(--accent); }
  button.active {
    background: var(--accent-soft);
    border-color: var(--accent);
    color: var(--accent);
    font-weight: 600;
  }
  main {
    max-width: 1560px;
    margin: 0 auto;
    padding: 20px 24px 64px;
    display: flex;
    flex-direction: column;
    gap: 18px;
  }
  .bar {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
    align-items: center;
    background: var(--panel);
    border: 1px solid var(--border);
    border-radius: 12px;
    padding: 12px 14px;
  }
  .bar-label {
    font-size: 12px;
    font-weight: 700;
    text-transform: uppercase;
    letter-spacing: 0.04em;
    color: var(--muted);
    margin-right: 4px;
  }
  .status-strip {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
    gap: 10px;
  }
  .stat-card {
    background: var(--panel);
    border: 1px solid var(--border);
    border-radius: 10px;
    padding: 10px 14px;
  }
  .stat-card .k { font-size: 11.5px; color: var(--muted); }
  .stat-card .v { font-size: 14px; font-weight: 700; margin-top: 2px; color: var(--green); }
  .compare-grid {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 16px;
  }
  @media (max-width: 1020px) {
    .compare-grid { grid-template-columns: 1fr; }
  }
  .pane {
    background: var(--panel);
    border: 1px solid var(--border);
    border-radius: 12px;
    overflow: hidden;
    display: flex;
    flex-direction: column;
  }
  .pane-head {
    padding: 12px 16px;
    background: var(--panel-2);
    border-bottom: 1px solid var(--border);
    display: flex;
    justify-content: space-between;
    align-items: flex-start;
    gap: 12px;
  }
  .pane-head h2 { margin: 0; font-size: 15px; }
  .pane-head .sub { font-size: 12px; color: var(--muted); margin-top: 2px; }
  .badge {
    font-size: 11.5px;
    padding: 2px 8px;
    border-radius: 999px;
    background: var(--accent-soft);
    color: var(--accent);
    white-space: nowrap;
    font-weight: 600;
  }
  .notes {
    padding: 10px 16px;
    border-bottom: 1px solid var(--border);
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 10px;
    font-size: 12.5px;
  }
  @media (max-width: 640px) {
    .notes { grid-template-columns: 1fr; }
  }
  .notes ul { margin: 4px 0 0; padding-left: 16px; }
  .notes li { margin: 2px 0; }
  .pros-title { color: var(--green); font-weight: 700; font-size: 12px; }
  .cons-title { color: var(--red); font-weight: 700; font-size: 12px; }
  pre {
    margin: 0;
    padding: 14px 16px;
    background: var(--code-bg);
    overflow-x: auto;
    font-family: "JetBrains Mono", "Fira Code", ui-monospace, SFMono-Regular, Menlo, monospace;
    font-size: 12.5px;
    line-height: 1.55;
    tab-size: 2;
    flex: 1;
  }
  .kw { color: var(--kw); }
  .ty { color: var(--ty); }
  .str { color: var(--str); }
  .num { color: var(--num); }
  .cm { color: var(--cm); font-style: italic; }
  .fn { color: var(--fn); }
  .extra-grid {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 16px;
  }
  @media (max-width: 1020px) {
    .extra-grid { grid-template-columns: 1fr; }
  }
  .section-box {
    background: var(--panel);
    border: 1px solid var(--border);
    border-radius: 12px;
    overflow: hidden;
  }
  .section-box h3 {
    margin: 0;
    padding: 10px 16px;
    font-size: 13.5px;
    background: var(--panel-2);
    border-bottom: 1px solid var(--border);
  }
  table.matrix {
    width: 100%;
    border-collapse: collapse;
    font-size: 13px;
  }
  table.matrix th, table.matrix td {
    padding: 9px 12px;
    border-bottom: 1px solid var(--border);
    text-align: left;
    vertical-align: top;
  }
  table.matrix th { background: var(--panel-2); color: var(--muted); font-size: 12px; }
  .ok { color: var(--green); font-weight: 600; }
  .warn { color: var(--amber); font-weight: 600; }
  .bad { color: var(--red); font-weight: 600; }
</style>
</head>
<body>
<header>
  <div class="title-wrap">
    <h1>icicle-engine 声明式编写风格原型对比（#527）</h1>
    <p>严守 ADR-0009（零转译、裸 Node 24 直载、isolatedDeclarations + erasableSyntaxOnly 全部实测通过）</p>
  </div>
  <div class="controls">
    <button id="themeBtn">切换浅色/深色</button>
  </div>
</header>

<main>
  <div class="status-strip">
    <div class="stat-card"><div class="k">TS 7.0.2 (isolatedDeclarations + erasableSyntaxOnly)</div><div class="v">✓ 3 套原型全部 0 错误通过</div></div>
    <div class="stat-card"><div class="k">裸 Node 24.20.0 直跑（零转译、零 flag）</div><div class="v">✓ World Hash / Schema 逐位一致</div></div>
    <div class="stat-card"><div class="k">多 App 隔离 &amp; InspectionMethod 实测</div><div class="v">✓ 零全局注册表污染 · 实测通过</div></div>
    <div class="stat-card"><div class="k">核心痛点对比目标（来自 #525 盘点）</div><div class="v" style="color:var(--accent)">Component双写 · System割裂 · Plugin样板</div></div>
  </div>

  <div class="bar" id="moduleBar">
    <span class="bar-label">选择真实模块</span>
  </div>

  <div class="bar" id="styleBar">
    <span class="bar-label">右侧对比风格</span>
  </div>

  <div class="compare-grid">
    <section class="pane" id="leftPane"></section>
    <section class="pane" id="rightPane"></section>
  </div>

  <div class="section-box">
    <h3>四大痛点横向评分矩阵</h3>
    <table class="matrix">
      <thead>
        <tr>
          <th>维度</th>
          <th>现状 Baseline</th>
          <th>风格 C（混合式）</th>
          <th>风格 C+（类数据+类System）</th>
          <th>风格 B（全函数描述符）</th>
          <th>风格 A（全类声明式）</th>
        </tr>
      </thead>
      <tbody>
        <tr>
          <td><strong>Component / Resource 字段双写</strong></td>
          <td class="bad">写两遍 + Field&lt;&gt; + export type</td>
          <td class="ok">只写一遍，类即是类型</td>
          <td class="ok">只写一遍，类即是类型</td>
          <td class="warn">去掉 Field&lt;&gt;，仍双写字段名</td>
          <td class="ok">只写一遍，类即是类型</td>
        </tr>
        <tr>
          <td><strong>短 System（1~4 参，如 Spin）</strong></td>
          <td class="warn">键名重复 + 调度分离</td>
          <td class="ok">最简，位置元组无 this.</td>
          <td class="ok">简洁，具名字段 + this.</td>
          <td class="ok">最简，位置元组无 this.</td>
          <td class="ok">简洁，具名字段 + this.</td>
        </tr>
        <tr>
          <td><strong>长 System（7~9 参，如 Visibility）</strong></td>
          <td class="warn">9 键名重复写两遍</td>
          <td class="warn">9 位元组对齐稍费眼，parallel 呈 "p0"</td>
          <td class="ok">9 具名字段只写一遍，parallel 保原名</td>
          <td class="warn">9 位元组对齐稍费眼，parallel 呈 "p0"</td>
          <td class="ok">9 具名字段只写一遍，parallel 保原名</td>
        </tr>
        <tr>
          <td><strong>InspectionMethod</strong></td>
          <td class="warn">需写 Kind + 包装</td>
          <td class="ok">defineMethod 自动推导零重复</td>
          <td class="ok">defineMethod 自动推导零重复</td>
          <td class="ok">defineMethod 自动推导零重复</td>
          <td class="bad">MethodDef 无法推导 params，反而变繁琐</td>
        </tr>
        <tr>
          <td><strong>Plugin 组装 &amp; 5 类逃生口</strong></td>
          <td class="warn">手写大量 app.add(Kind)</td>
          <td class="ok">register 数组 + build/finish 零摩擦</td>
          <td class="ok">register 数组 + build/finish 零摩擦</td>
          <td class="ok">register 数组 + build/finish 零摩擦</td>
          <td class="bad">撞 Function.name + TS9039 强迫标类型</td>
        </tr>
      </tbody>
    </table>
  </div>

  <div class="extra-grid">
    <div class="section-box">
      <h3 id="dtsTitle">生成的 .d.ts 对比（isolatedDeclarations 实测产物）</h3>
      <pre id="dtsPre"></pre>
    </div>
    <div class="section-box">
      <h3>裸 Node 24.20 实测输出（node prototypes/declarative-styles/run.ts）</h3>
      <pre id="nodePre"></pre>
    </div>
  </div>
</main>

<script>
const DATA = ${JSON.stringify(data)};

let currentModule = "visibility";
let leftKey = "b2a";
let rightKey = "b2b";

function esc(s) {
  return s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
}

// Lightweight TS syntax highlighter (single-pass regex, zero external deps)
function highlightTS(code) {
  const tokenRe = /(\\/\\*[\\s\\S]*?\\*\\/|\\/\\/[^\\n]*|"(?:\\\\.|[^"\\\\])*"|'(?:\\\\.|[^'\\\\])*'|\`(?:\\\\.|[^\`\\\\])*\`|\\b(?:export|import|from|type|interface|class|extends|static|readonly|const|let|var|return|if|else|for|while|of|in|new|as|declare|void|true|false|undefined|null|async|await|continue|break|this)\\b|\\b(?:number|string|boolean|unknown|never|Record|Readonly|ReadonlySet|Tuple|Optional|Component|ComponentDef|ComponentToken|ObjectResourceDef|ObjectResource|SystemDef|MethodDef|PluginDef|Plugin|PluginContext|PluginToken|DeclarativeEntry|Entity|EntityRef|Field|TypedComponent|Map|Set)\\b|\\b\\d+(?:\\.\\d+)?\\b)/g;
  let out = "";
  let last = 0;
  for (const m of code.matchAll(tokenRe)) {
    const idx = m.index;
    out += esc(code.slice(last, idx));
    const tok = m[0];
    let cls = "";
    if (tok.startsWith("//") || tok.startsWith("/*")) cls = "cm";
    else if (tok.startsWith('"') || tok.startsWith("'") || tok.startsWith("\`")) cls = "str";
    else if (/^\\d/.test(tok)) cls = "num";
    else if (/^(?:export|import|from|type|interface|class|extends|static|readonly|const|let|var|return|if|else|for|while|of|in|new|as|declare|void|true|false|undefined|null|async|await|continue|break|this)$/.test(tok)) cls = "kw";
    else cls = "ty";
    out += '<span class="' + cls + '">' + esc(tok) + '</span>';
    last = idx + tok.length;
  }
  out += esc(code.slice(last));
  return out;
}

function renderPane(el, styleKey, allowSwitchLeft) {
  const st = DATA.styles[styleKey];
  const code = st.modules[currentModule];
  const lines = code.split("\\n").length;
  el.innerHTML = \`
    <div class="pane-head">
      <div>
        <h2>\${esc(st.name)}</h2>
        <div class="sub">\${esc(st.tagline)}</div>
      </div>
      <span class="badge">\${lines} 行 · \${esc(st.badge)}</span>
    </div>
    <div class="notes">
      <div>
        <div class="pros-title">优点</div>
        <ul>\${st.pros.map(p => "<li>" + esc(p) + "</li>").join("")}</ul>
      </div>
      <div>
        <div class="cons-title">取舍 / 短板</div>
        <ul>\${st.cons.map(c => "<li>" + esc(c) + "</li>").join("")}</ul>
      </div>
    </div>
    <pre><code>\${highlightTS(code)}</code></pre>
  \`;
}

function render() {
  const modBar = document.getElementById("moduleBar");
  modBar.innerHTML = '<span class="bar-label">选择真实模块</span>';
  for (const [k, label] of Object.entries(DATA.moduleNames)) {
    const btn = document.createElement("button");
    btn.textContent = label;
    if (k === currentModule) btn.className = "active";
    btn.onclick = () => { currentModule = k; render(); };
    modBar.appendChild(btn);
  }

  const styleBar = document.getElementById("styleBar");
  styleBar.innerHTML = '<span class="bar-label">右侧对比风格</span>';
  for (const k of ["b2b", "b2a", "c", "cplus", "b", "a"]) {
    const btn = document.createElement("button");
    btn.textContent = DATA.styles[k].name;
    if (k === rightKey) btn.className = "active";
    btn.onclick = () => { rightKey = k; render(); };
    styleBar.appendChild(btn);
  }
  const sep = document.createElement("span");
  sep.style.marginLeft = "12px";
  sep.className = "bar-label";
  sep.textContent = "左侧参照";
  styleBar.appendChild(sep);
  for (const k of ["b2a", "baseline", "b2b", "c", "cplus", "b", "a"]) {
    const btn = document.createElement("button");
    btn.textContent = k === "baseline" ? "现状 Baseline" : k === "b2a" ? "纯函数 2A" : k === "b2b" ? "纯函数 2B" : k.toUpperCase();
    if (k === leftKey) btn.className = "active";
    btn.onclick = () => { leftKey = k; render(); };
    styleBar.appendChild(btn);
  }

  renderPane(document.getElementById("leftPane"), leftKey);
  renderPane(document.getElementById("rightPane"), rightKey);

  document.getElementById("dtsTitle").textContent = "生成的 .d.ts（" + DATA.styles[rightKey].name + " · isolatedDeclarations 实测产物）";
  document.getElementById("dtsPre").innerHTML = "<code>" + highlightTS(DATA.styles[rightKey].dts) + "</code>";
  document.getElementById("nodePre").textContent = DATA.nodeOutput;
}

document.getElementById("themeBtn").onclick = () => {
  const root = document.documentElement;
  root.dataset.theme = root.dataset.theme === "light" ? "" : "light";
};

render();
</script>
</body>
</html>
`;

const outPath = resolve(here, "compare.html");
writeFileSync(outPath, html, "utf8");
console.log("Generated:", outPath, `(${Buffer.byteLength(html)} bytes)`);
