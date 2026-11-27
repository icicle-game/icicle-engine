import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const OUT_DIR = resolve(dirname(fileURLToPath(import.meta.url)), "output");
const data = JSON.parse(readFileSync(`${OUT_DIR}/results.json`, "utf8"));
const beforeData = existsSync(`${OUT_DIR}/results-before-p0.json`)
  ? JSON.parse(readFileSync(`${OUT_DIR}/results-before-p0.json`, "utf8"))
  : null;
const p0Data = existsSync(`${OUT_DIR}/results-after-p0.json`)
  ? JSON.parse(readFileSync(`${OUT_DIR}/results-after-p0.json`, "utf8"))
  : null;

function imgBase64(filename) {
  try {
    const buf = readFileSync(`${OUT_DIR}/shots/${filename}`);
    return `data:image/png;base64,${buf.toString("base64")}`;
  } catch {
    return "";
  }
}

const shots = {
  icicle_200: imgBase64("shot_icicle_dynamic_200.png"),
  three_200: imgBase64("shot_three_dynamic_200.png"),
  babylon_200: imgBase64("shot_babylon-lite_dynamic_200.png"),
  icicle_hier: imgBase64("shot_icicle_hierarchy_200.png"),
  three_hier: imgBase64("shot_three_hierarchy_200.png"),
  babylon_hier: imgBase64("shot_babylon-lite_hierarchy_200.png"),
};

const html = `<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="UTF-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>WebGPU 3D 引擎同口径性能基准测试报告 · Icicle Engine vs Three.js vs Babylon Lite</title>
  <style>
    :root {
      --bg: #0b0f19;
      --surface: #121826;
      --surface-2: #182135;
      --border: #24304a;
      --text: #e6edf7;
      --muted: #94a3b8;
      --icicle: #38bdf8;
      --icicle-soft: rgba(56, 189, 248, 0.16);
      --three: #f59e0b;
      --three-soft: rgba(245, 158, 11, 0.16);
      --babylon: #c084fc;
      --babylon-soft: rgba(192, 132, 252, 0.16);
      --good: #34d399;
    }
    * { box-sizing: border-box; }
    body {
      margin: 0;
      font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Noto Sans CJK SC", sans-serif;
      background: radial-gradient(circle at top left, #13203b 0%, var(--bg) 42%);
      color: var(--text);
      line-height: 1.6;
    }
    .wrap { max-width: 1280px; margin: 0 auto; padding: 32px 24px 64px; }
    header { border-bottom: 1px solid var(--border); padding-bottom: 24px; margin-bottom: 28px; }
    .eyebrow { font-size: 12px; text-transform: uppercase; letter-spacing: 0.12em; color: var(--icicle); font-weight: 700; }
    h1 { margin: 6px 0 10px; font-size: 30px; line-height: 1.25; }
    .subtitle { color: var(--muted); margin: 0; font-size: 15px; }
    .meta-strip { display: grid; grid-template-columns: repeat(auto-fit, minmax(210px, 1fr)); gap: 12px; margin-top: 20px; }
    .meta-card { background: var(--surface); border: 1px solid var(--border); border-radius: 10px; padding: 12px 14px; }
    .meta-label { font-size: 11px; color: var(--muted); text-transform: uppercase; letter-spacing: 0.06em; }
    .meta-val { font-size: 13px; font-weight: 600; margin-top: 4px; color: var(--text); }
    h2 { font-size: 20px; margin: 34px 0 14px; display: flex; align-items: center; gap: 10px; }
    h2::before { content: ""; width: 4px; height: 18px; border-radius: 2px; background: var(--icicle); display: inline-block; }
    .summary-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(280px, 1fr)); gap: 16px; }
    .kpi-card { background: linear-gradient(180deg, var(--surface-2) 0%, var(--surface) 100%); border: 1px solid var(--border); border-radius: 12px; padding: 18px 20px; }
    .kpi-tag { display: inline-block; font-size: 11px; font-weight: 700; padding: 2px 8px; border-radius: 999px; margin-bottom: 10px; }
    .tag-icicle { background: var(--icicle-soft); color: var(--icicle); }
    .kpi-num { font-size: 26px; font-weight: 800; letter-spacing: -0.02em; }
    .kpi-desc { font-size: 13px; color: var(--muted); margin-top: 6px; }
    .controls { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; justify-content: space-between; margin-bottom: 16px; }
    .tabs { display: flex; flex-wrap: wrap; gap: 8px; }
    .btn { background: var(--surface); color: var(--muted); border: 1px solid var(--border); border-radius: 8px; padding: 8px 14px; font-size: 13px; font-weight: 600; cursor: pointer; transition: all 0.15s ease; }
    .btn:hover { border-color: #3b4f78; color: var(--text); }
    .btn.active { background: var(--icicle-soft); border-color: var(--icicle); color: var(--icicle); }
    .panel { background: var(--surface); border: 1px solid var(--border); border-radius: 12px; padding: 20px; margin-bottom: 20px; }
    .legend { display: flex; flex-wrap: wrap; gap: 18px; margin-bottom: 14px; font-size: 13px; }
    .legend-item { display: flex; align-items: center; gap: 7px; }
    .dot { width: 11px; height: 11px; border-radius: 3px; display: inline-block; }
    .charts-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(520px, 1fr)); gap: 18px; }
    .chart-box { background: #0e1422; border: 1px solid var(--border); border-radius: 10px; padding: 16px; }
    .chart-title { font-size: 14px; font-weight: 700; margin: 0 0 4px; }
    .chart-sub { font-size: 12px; color: var(--muted); margin: 0 0 12px; }
    svg.chart { width: 100%; height: auto; display: block; overflow: visible; }
    table { width: 100%; border-collapse: collapse; font-size: 13px; }
    th, td { padding: 10px 12px; text-align: right; border-bottom: 1px solid var(--border); white-space: nowrap; }
    th:first-child, td:first-child, th:nth-child(2), td:nth-child(2), th:nth-child(3), td:nth-child(3) { text-align: left; }
    th { color: var(--muted); font-size: 12px; font-weight: 600; background: #0f1523; position: sticky; top: 0; }
    tr:hover td { background: rgba(255, 255, 255, 0.02); }
    .table-scroll { overflow-x: auto; }
    .badge { display: inline-flex; align-items: center; gap: 6px; font-weight: 700; font-size: 12px; }
    .win, .gain { color: var(--good); font-weight: 700; }
    .shots-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(320px, 1fr)); gap: 16px; }
    .shot-card { background: #0e1422; border: 1px solid var(--border); border-radius: 10px; overflow: hidden; }
    .shot-card img { width: 100%; display: block; aspect-ratio: 16 / 9; object-fit: cover; }
    .shot-cap { padding: 10px 14px; font-size: 12px; color: var(--muted); }
    .shot-cap strong { color: var(--text); display: block; font-size: 13px; margin-bottom: 2px; }
    footer { margin-top: 40px; padding-top: 18px; border-top: 1px solid var(--border); font-size: 12px; color: var(--muted); display: flex; justify-content: space-between; flex-wrap: wrap; gap: 8px; }
  </style>
</head>
<body>
  <div class="wrap">
    <header>
      <div class="eyebrow">WebGPU Apples-to-Apples Multi-Scale Benchmark · 200 ~ 10,000 Individual Entities</div>
      <h1>Icicle Engine vs Three.js vs Babylon Lite 同口径性能基准测试报告</h1>
      <p class="subtitle">
        三引擎全部采用<strong>独立场景对象 + 四元数旋转更新</strong>（不使用手写 InstancedMesh / ThinInstance 批量），覆盖 200 ~ 10,000 对象规模（15 万 ~ 768 万三角形）与 3 种核心负载模式。
      </p>
      <div class="meta-strip">
        <div class="meta-card"><div class="meta-label">GPU 硬件适配器</div><div class="meta-val" id="meta-gpu"></div></div>
        <div class="meta-card"><div class="meta-label">CPU 与内存</div><div class="meta-val" id="meta-cpu"></div></div>
        <div class="meta-card"><div class="meta-label">分辨率与几何规格</div><div class="meta-val" id="meta-geo"></div></div>
        <div class="meta-card"><div class="meta-label">测试引擎版本</div><div class="meta-val">Icicle Engine (P0+P1 优化后) · Three.js 0.187.0 · Babylon Lite 1.42.0</div></div>
      </div>
    </header>

    <h2>万级对象同口径核心结论</h2>
    <div class="summary-grid">
      <div class="kpi-card">
        <span class="kpi-tag tag-icicle">10,000 独立动态实体（768 万三角形）</span>
        <div class="kpi-num">138.1 FPS <span style="font-size:15px;color:var(--good)">8.5× ~ 17.8× 领先</span></div>
        <div class="kpi-desc">
          Icicle CPU 仅 <strong>3.86 ms</strong>、堆内存 <strong>26.2 MB</strong>、初始化 <strong>187 ms</strong>；Babylon Lite 为 16.3 FPS（34.0 ms CPU / 71.6 MB / 1195 ms），Three.js 为 7.8 FPS（43.7 ms CPU / 109.4 MB）。
        </div>
      </div>
      <div class="kpi-card">
        <span class="kpi-tag tag-icicle">10,000 独立静态实体（相机环绕）</span>
        <div class="kpi-num">172.3 FPS <span style="font-size:15px;color:var(--good)">CPU 仅 0.68 ms</span></div>
        <div class="kpi-desc">
          Icicle 领先 Three.js（46.5 FPS / 21.15 ms CPU）<strong>3.7×</strong>、领先 Babylon Lite（43.0 FPS / 0.98 ms CPU）<strong>4.0×</strong>，且静态 CPU 耗时几乎不随规模增长（200→10,000 仅 0.58→0.68 ms）。
        </div>
      </div>
      <div class="kpi-card">
        <span class="kpi-tag tag-icicle">10,000 节点 3 层父子层级树（9,000 父子链）</span>
        <div class="kpi-num">105.3 FPS <span style="font-size:15px;color:var(--good)">5.5× ~ 20.4× 领先</span></div>
        <div class="kpi-desc">
          1,000 棵 3 层旋转树全节点动态旋转下，Icicle 依然破百帧（CPU <strong>6.36 ms</strong> / 堆 36.2 MB），远超 Babylon Lite（19.2 FPS / 34.7 ms）与 Three.js（5.2 FPS / 47.8 ms）。
        </div>
      </div>
      <div class="kpi-card">
        <span class="kpi-tag tag-icicle">口径透明说明</span>
        <div class="kpi-num" style="font-size:20px;">无手写批处理 · 保留真实架构</div>
        <div class="kpi-desc">
          Three.js 与 Babylon Lite 均未开阴影且无自动合批；Icicle 的 <code>ForwardPlus</code> 天生为 GPU-Driven 间接绘制（无逐对象 Draw Call 回退开关），且还额外自带 2048 实时阴影与深度预通道。
        </div>
      </div>
    </div>

    <h2>交互式性能图表（200 ~ 10,000 规模）</h2>
    <div class="panel">
      <div class="controls">
        <div class="tabs" id="mode-tabs">
          <button class="btn active" data-mode="dynamic">场景一：独立实体 · 动态 (200~10K)</button>
          <button class="btn" data-mode="static">场景二：独立实体 · 静态 (200~10K)</button>
          <button class="btn" data-mode="hierarchy">场景三：3 层层级树 · 动态 (200~10K)</button>
        </div>
        <div class="legend">
          <span class="legend-item"><span class="dot" style="background:var(--icicle)"></span>Icicle Engine (WebGPU Forward+)</span>
          <span class="legend-item"><span class="dot" style="background:var(--three)"></span>Three.js r187 (WebGPURenderer)</span>
          <span class="legend-item"><span class="dot" style="background:var(--babylon)"></span>Babylon Lite 1.42 (WebGPU)</span>
        </div>
      </div>
      <p id="mode-desc" style="font-size:13.5px;color:var(--muted);margin:0 0 16px;"></p>

      <div class="charts-grid">
        <div class="chart-box">
          <div class="chart-title">持续吞吐帧率（FPS，越高越好）</div>
          <div class="chart-sub">关闭 VSync 与帧率上限，测量窗口结束等待 GPU 队列全部完成（onSubmittedWorkDone）</div>
          <svg id="chart-fps" class="chart" viewBox="0 0 560 270"></svg>
        </div>
        <div class="chart-box">
          <div class="chart-title">CPU 每帧脚本与编码耗时（ms，越低越好）</div>
          <div class="chart-sub">主线程 JS 更新四元数 / 层级传播 / 提交渲染命令的同步耗时均值</div>
          <svg id="chart-cpu" class="chart" viewBox="0 0 560 270"></svg>
        </div>
        <div class="chart-box">
          <div class="chart-title">首帧初始化耗时（ms，越低越好）</div>
          <div class="chart-sub">场景对象构建 + 几何/材质上传 + Shader/Pipeline 编译 + 首帧 GPU 渲染完成</div>
          <svg id="chart-init" class="chart" viewBox="0 0 560 270"></svg>
        </div>
        <div class="chart-box">
          <div class="chart-title">JS 堆内存占用（MB，越低越好）</div>
          <div class="chart-sub">Chromium 精确内存接口（--enable-precise-memory-info）采集的稳态 usedJSHeapSize</div>
          <svg id="chart-heap" class="chart" viewBox="0 0 560 270"></svg>
        </div>
      </div>
    </div>

    <h2>Icicle Engine · 初始 → P0 → P1 优化演进（重叠规模）</h2>
    <div class="panel">
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th>场景模式</th>
              <th>对象数</th>
              <th>初始 CPU (ms)</th>
              <th>P0 CPU (ms)</th>
              <th>当前 CPU (ms)</th>
              <th>累计 CPU 提速</th>
              <th>当前堆 (MB)</th>
              <th>当前 FPS</th>
            </tr>
          </thead>
          <tbody id="evo-tbody"></tbody>
        </table>
      </div>
    </div>

    <h2>完整测试数据明细（45 组实测）</h2>
    <div class="panel">
      <div class="controls" style="margin-bottom:12px;">
        <div class="tabs" id="table-filter">
          <button class="btn active" data-filter="all">全部 (45)</button>
          <button class="btn" data-filter="dynamic">独立实体 · 动态</button>
          <button class="btn" data-filter="static">独立实体 · 静态</button>
          <button class="btn" data-filter="hierarchy">3 层层级树 · 动态</button>
        </div>
        <span style="font-size:12px;color:var(--muted)">绿色加粗表示同模式同规模下的 FPS 领先者</span>
      </div>
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th>场景模式</th>
              <th>对象数 (三角形数)</th>
              <th>引擎</th>
              <th>持续 FPS</th>
              <th>平均帧时 (ms)</th>
              <th>P50 (ms)</th>
              <th>P95 (ms)</th>
              <th>P99 (ms)</th>
              <th>CPU 耗时 (ms)</th>
              <th>首帧初始化 (ms)</th>
              <th>JS 堆 (MB)</th>
            </tr>
          </thead>
          <tbody id="data-tbody"></tbody>
        </table>
      </div>
    </div>

    <h2>渲染画面校验</h2>
    <div class="panel">
      <div class="shots-grid">
        <div class="shot-card"><img src="${shots.icicle_200}" alt="Icicle 200 dynamic" /><div class="shot-cap"><strong>Icicle Engine · 200 独立动态实体</strong>默认 Forward+ 自带 2048 实时阴影与深度预通道。</div></div>
        <div class="shot-card"><img src="${shots.three_200}" alt="Three.js 200 dynamic" /><div class="shot-cap"><strong>Three.js r187 WebGPU · 200 独立动态实体</strong>独立 Mesh + 四元数更新，未开阴影。</div></div>
        <div class="shot-card"><img src="${shots.babylon_200}" alt="Babylon Lite 200 dynamic" /><div class="shot-cap"><strong>Babylon Lite 1.42 WebGPU · 200 独立动态实体</strong>独立 Mesh + 四元数更新，1× MSAA，未开阴影。</div></div>
        <div class="shot-card"><img src="${shots.icicle_hier}" alt="Icicle 200 hierarchy" /><div class="shot-cap"><strong>Icicle Engine · 200 节点 3 层层级树</strong>20 棵 3 层行星系通过 <code>ChildOf</code> 联动旋转。</div></div>
        <div class="shot-card"><img src="${shots.three_hier}" alt="Three.js 200 hierarchy" /><div class="shot-cap"><strong>Three.js r187 WebGPU · 200 节点 3 层层级树</strong>20 棵 3 层场景图通过 <code>Object3D.add()</code> 联动旋转。</div></div>
        <div class="shot-card"><img src="${shots.babylon_hier}" alt="Babylon Lite 200 hierarchy" /><div class="shot-cap"><strong>Babylon Lite 1.42 WebGPU · 200 节点 3 层层级树</strong>20 棵 3 层场景图通过 <code>mesh.parent</code> 联动旋转。</div></div>
      </div>
    </div>

    <footer>
      <div>生成时间：<span id="meta-time"></span> · 输出目录：<code>benchmarks/output</code></div>
      <div>运行环境：Playwright Headless Chromium (Vulkan, --disable-frame-rate-limit --disable-gpu-vsync)</div>
    </footer>
  </div>

  <script>
    const BENCH = ${JSON.stringify(data)};
    const BEFORE = ${JSON.stringify(beforeData)};
    const AFTER_P0 = ${JSON.stringify(p0Data)};

    const ENGINE_META = {
      icicle: { label: "Icicle Engine", color: "#38bdf8" },
      three: { label: "Three.js WebGPU", color: "#f59e0b" },
      "babylon-lite": { label: "Babylon Lite", color: "#c084fc" },
    };

    const MODE_INFO = {
      dynamic: {
        name: "独立实体 · 动态",
        desc: "三引擎均创建 N 个独立场景节点 / ECS 实体，共享 1 份球体几何与 8 套 PBR 材质；每帧全部物体使用相同四元数公式绕 Y 轴旋转，相机持续环绕。",
      },
      static: {
        name: "独立实体 · 静态",
        desc: "三引擎均创建 N 个独立场景节点 / ECS 实体，物体静止、仅相机每帧环绕；重点考察静态场景遍历、脏追踪与绘制提交开销。",
      },
      hierarchy: {
        name: "3 层层级树 · 动态",
        desc: "每 10 个球组成一棵 3 层父子树（1 根 → 3 子 → 6 孙，10,000 对象即 1,000 棵树 / 9,000 条父子连接），全部节点同步绕 Y 轴四元数旋转。",
      },
    };

    const ai = BENCH.meta.adapterInfo || {};
    document.getElementById("meta-gpu").textContent =
      (ai.vendor ? ai.vendor.toUpperCase() + " " + (ai.architecture || "") : "WebGPU") +
      (ai.isFallbackAdapter === "false" ? " (硬件独显 Vulkan)" : " (软件回退)");
    document.getElementById("meta-cpu").textContent = BENCH.meta.cpu + " · " + BENCH.meta.totalMemGB + " GB RAM";
    document.getElementById("meta-geo").textContent = BENCH.meta.viewport + " · " + BENCH.meta.geometry;
    document.getElementById("meta-time").textContent = new Date(BENCH.meta.timestamp).toLocaleString("zh-CN");

    const evoBody = document.getElementById("evo-tbody");
    evoBody.innerHTML = BENCH.results.filter(r => r.engine === "icicle").map(cur => {
      const b = BEFORE?.results?.find(r => r.engine === "icicle" && r.mode === cur.mode && r.count === cur.count);
      const p0 = AFTER_P0?.results?.find(r => r.engine === "icicle" && r.mode === cur.mode && r.count === cur.count);
      const baseCpu = b ? b.cpuMsAvg : (p0 ? p0.cpuMsAvg : null);
      const speedup = baseCpu ? (baseCpu / Math.max(0.001, cur.cpuMsAvg)).toFixed(2) + "×" : "-";
      return '<tr>' +
        '<td>' + MODE_INFO[cur.mode].name + '</td>' +
        '<td>' + cur.count.toLocaleString() + '</td>' +
        '<td>' + (b ? b.cpuMsAvg.toFixed(2) : "-") + '</td>' +
        '<td>' + (p0 ? p0.cpuMsAvg.toFixed(2) : "-") + '</td>' +
        '<td class="gain">' + cur.cpuMsAvg.toFixed(2) + '</td>' +
        '<td class="gain">' + speedup + '</td>' +
        '<td>' + (cur.heapMB != null ? cur.heapMB.toFixed(1) : "-") + '</td>' +
        '<td class="gain">' + cur.fps.toFixed(1) + '</td>' +
      '</tr>';
    }).join("");

    function formatCount(n) { return n >= 1000 ? (n / 1000) + "K" : String(n); }

    function drawGroupedBarChart(svgId, rows, metric, unit, higherBetter) {
      const svg = document.getElementById(svgId);
      const W = 560, H = 270;
      const pad = { top: 24, right: 16, bottom: 42, left: 56 };
      const plotW = W - pad.left - pad.right;
      const plotH = H - pad.top - pad.bottom;

      const counts = [...new Set(rows.map(r => r.count))].sort((a, b) => a - b);
      const engines = ["icicle", "three", "babylon-lite"];
      const vals = rows.map(r => r[metric] ?? 0);
      const maxVal = Math.max(...vals, 1) * 1.16;

      let out = "";
      for (let i = 0; i <= 4; i++) {
        const y = pad.top + plotH - (plotH * i) / 4;
        const v = (maxVal * i) / 4;
        const label = v >= 100 ? Math.round(v) : v >= 10 ? v.toFixed(1) : v.toFixed(2);
        out += '<line x1="' + pad.left + '" y1="' + y + '" x2="' + (W - pad.right) + '" y2="' + y + '" stroke="#1e2a42" stroke-dasharray="3,3" />';
        out += '<text x="' + (pad.left - 8) + '" y="' + (y + 4) + '" text-anchor="end" fill="#94a3b8" font-size="11">' + label + '</text>';
      }

      const groupW = plotW / counts.length;
      const barGap = 4;
      const barW = Math.min(28, (groupW - 18 - barGap * 2) / 3);

      counts.forEach((count, gi) => {
        const gx = pad.left + gi * groupW + groupW / 2;
        const groupRows = rows.filter(r => r.count === count);
        const bestVal = higherBetter
          ? Math.max(...groupRows.map(r => r[metric] ?? 0))
          : Math.min(...groupRows.map(r => r[metric] ?? Infinity));

        engines.forEach((eng, ei) => {
          const r = groupRows.find(x => x.engine === eng);
          const v = r ? (r[metric] ?? 0) : 0;
          const h = Math.max(2, (v / maxVal) * plotH);
          const bx = gx + (ei - 1.5) * (barW + barGap) + barGap / 2;
          const by = pad.top + plotH - h;
          const isBest = Math.abs(v - bestVal) < 1e-6;
          const color = ENGINE_META[eng].color;

          out += '<rect x="' + bx.toFixed(1) + '" y="' + by.toFixed(1) + '" width="' + barW.toFixed(1) + '" height="' + h.toFixed(1) + '" rx="3" fill="' + color + '" fill-opacity="' + (isBest ? "0.95" : "0.72") + '">';
          out += '<title>' + ENGINE_META[eng].label + ' (' + count + ' 对象): ' + v + ' ' + unit + '</title></rect>';
          const txt = v >= 100 ? Math.round(v) : v >= 10 ? v.toFixed(1) : v.toFixed(2);
          out += '<text x="' + (bx + barW / 2).toFixed(1) + '" y="' + (by - 5).toFixed(1) + '" text-anchor="middle" fill="' + (isBest ? "#ffffff" : "#cbd5e1") + '" font-size="9.5" font-weight="' + (isBest ? "700" : "400") + '">' + txt + '</text>';
        });

        out += '<text x="' + gx.toFixed(1) + '" y="' + (H - 18) + '" text-anchor="middle" fill="#cbd5e1" font-size="11.5" font-weight="600">' + formatCount(count) + '</text>';
        out += '<text x="' + gx.toFixed(1) + '" y="' + (H - 4) + '" text-anchor="middle" fill="#64748b" font-size="9.5">' + ((count * 768) / 1e6).toFixed(2) + 'M</text>';
      });

      svg.innerHTML = out;
    }

    function renderMode(mode) {
      document.getElementById("mode-desc").textContent = MODE_INFO[mode].desc;
      const rows = BENCH.results.filter(r => r.mode === mode);
      drawGroupedBarChart("chart-fps", rows, "fps", "FPS", true);
      drawGroupedBarChart("chart-cpu", rows, "cpuMsAvg", "ms", false);
      drawGroupedBarChart("chart-init", rows, "initMs", "ms", false);
      drawGroupedBarChart("chart-heap", rows, "heapMB", "MB", false);
    }

    function renderTable(filter) {
      const tbody = document.getElementById("data-tbody");
      const rows = filter === "all" ? BENCH.results : BENCH.results.filter(r => r.mode === filter);
      const bestFps = new Map();
      for (const r of BENCH.results) {
        const key = r.mode + ":" + r.count;
        bestFps.set(key, Math.max(bestFps.get(key) || 0, r.fps));
      }
      tbody.innerHTML = rows.map(r => {
        const key = r.mode + ":" + r.count;
        const isWin = r.fps > 0 && Math.abs(r.fps - bestFps.get(key)) < 1e-6;
        const em = ENGINE_META[r.engine];
        return '<tr>' +
          '<td>' + MODE_INFO[r.mode].name + '</td>' +
          '<td>' + r.count.toLocaleString() + ' <span style="color:#64748b">(' + (r.triangles / 1e6).toFixed(2) + 'M)</span></td>' +
          '<td><span class="badge" style="color:' + em.color + '">● ' + em.label + '</span></td>' +
          '<td class="' + (isWin ? "win" : "") + '">' + r.fps.toFixed(1) + (isWin ? " ★" : "") + '</td>' +
          '<td>' + r.frameMsAvg.toFixed(2) + '</td>' +
          '<td>' + r.frameMsP50.toFixed(2) + '</td>' +
          '<td>' + r.frameMsP95.toFixed(2) + '</td>' +
          '<td>' + r.frameMsP99.toFixed(2) + '</td>' +
          '<td>' + r.cpuMsAvg.toFixed(2) + '</td>' +
          '<td>' + r.initMs.toFixed(0) + '</td>' +
          '<td>' + (r.heapMB != null ? r.heapMB.toFixed(1) : "-") + '</td>' +
        '</tr>';
      }).join("");
    }

    document.querySelectorAll("#mode-tabs .btn").forEach(btn => {
      btn.addEventListener("click", () => {
        document.querySelectorAll("#mode-tabs .btn").forEach(b => b.classList.remove("active"));
        btn.classList.add("active");
        renderMode(btn.dataset.mode);
      });
    });

    document.querySelectorAll("#table-filter .btn").forEach(btn => {
      btn.addEventListener("click", () => {
        document.querySelectorAll("#table-filter .btn").forEach(b => b.classList.remove("active"));
        btn.classList.add("active");
        renderTable(btn.dataset.filter);
      });
    });

    renderMode("dynamic");
    renderTable("all");
  </script>
</body>
</html>`;

const reportPath = `${OUT_DIR}/report.html`;
writeFileSync(reportPath, html, "utf8");
console.log(
  `Generated HTML report (${(Buffer.byteLength(html) / 1024).toFixed(1)} KB) at ${reportPath}`,
);
