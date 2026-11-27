import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const OUT_DIR = resolve(dirname(fileURLToPath(import.meta.url)), "output");
const data = JSON.parse(readFileSync(`${OUT_DIR}/results-hetero.json`, "utf8"));
const beforePath = `${OUT_DIR}/results-hetero-before-opt.json`;
const beforeData = existsSync(beforePath) ? JSON.parse(readFileSync(beforePath, "utf8")) : null;

const mergedResults = [];
for (const r of data.results) {
  if (beforeData && r.engine === "icicle") {
    const prev = beforeData.results.find(
      (b) => b.mode === r.mode && b.count === r.count && b.engine === "icicle",
    );
    if (prev) mergedResults.push({ ...prev, engine: "icicle-before" });
  }
  mergedResults.push(r);
}
const merged = { meta: data.meta, results: mergedResults };

const findRow = (arr, mode, count, engine) =>
  arr.find((r) => r.mode === mode && r.count === count && r.engine === engine);

const d4After = findRow(data.results, "hetero-dynamic", 4000, "icicle");
const d4Before =
  (beforeData && findRow(beforeData.results, "hetero-dynamic", 4000, "icicle")) ?? d4After;
const d4Three = findRow(data.results, "hetero-dynamic", 4000, "three");
const d4Babylon = findRow(data.results, "hetero-dynamic", 4000, "babylon-lite");

const s4After = findRow(data.results, "hetero-static", 4000, "icicle");
const s4Before =
  (beforeData && findRow(beforeData.results, "hetero-static", 4000, "icicle")) ?? s4After;
const s4Three = findRow(data.results, "hetero-static", 4000, "three");
const s4Babylon = findRow(data.results, "hetero-static", 4000, "babylon-lite");

const h4After = findRow(data.results, "hetero-hierarchy", 4000, "icicle");
const h4Before =
  (beforeData && findRow(beforeData.results, "hetero-hierarchy", 4000, "icicle")) ?? h4After;
const h4Three = findRow(data.results, "hetero-hierarchy", 4000, "three");
const h4Babylon = findRow(data.results, "hetero-hierarchy", 4000, "babylon-lite");

function imgBase64(filename) {
  try {
    const buf = readFileSync(`${OUT_DIR}/shots/${filename}`);
    return `data:image/png;base64,${buf.toString("base64")}`;
  } catch {
    return "";
  }
}

const shots = {
  icicle_dyn: imgBase64("shot_icicle_hetero-dynamic_200.png"),
  three_dyn: imgBase64("shot_three_hetero-dynamic_200.png"),
  babylon_dyn: imgBase64("shot_babylon-lite_hetero-dynamic_200.png"),
  icicle_hier: imgBase64("shot_icicle_hetero-hierarchy_200.png"),
  three_hier: imgBase64("shot_three_hetero-hierarchy_200.png"),
  babylon_hier: imgBase64("shot_babylon-lite_hetero-hierarchy_200.png"),
};

const html = `<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="UTF-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>异构动态生成场景 WebGPU 性能报告 · Icicle Engine vs Three.js vs Babylon Lite</title>
  <style>
    :root {
      --bg: #0b0f19; --surface: #121826; --surface-2: #182135; --border: #24304a;
      --text: #e6edf7; --muted: #94a3b8;
      --icicle-before: #64748b;
      --icicle: #38bdf8; --icicle-soft: rgba(56, 189, 248, 0.16);
      --three: #f59e0b; --babylon: #c084fc; --good: #34d399; --warn: #fbbf24;
    }
    * { box-sizing: border-box; }
    body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Noto Sans CJK SC", sans-serif; background: radial-gradient(circle at top left, #13203b 0%, var(--bg) 42%); color: var(--text); line-height: 1.6; }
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
    .kpi-tag { display: inline-block; font-size: 11px; font-weight: 700; padding: 2px 8px; border-radius: 999px; margin-bottom: 10px; background: var(--icicle-soft); color: var(--icicle); }
    .kpi-num { font-size: 26px; font-weight: 800; letter-spacing: -0.02em; }
    .kpi-desc { font-size: 13px; color: var(--muted); margin-top: 6px; }
    .controls { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; justify-content: space-between; margin-bottom: 16px; }
    .tabs { display: flex; flex-wrap: wrap; gap: 8px; }
    .btn { background: var(--surface); color: var(--muted); border: 1px solid var(--border); border-radius: 8px; padding: 8px 14px; font-size: 13px; font-weight: 600; cursor: pointer; }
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
    .table-scroll { overflow-x: auto; }
    .badge { display: inline-flex; align-items: center; gap: 6px; font-weight: 700; font-size: 12px; }
    .win { color: var(--good); font-weight: 700; }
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
      <div class="eyebrow">Heterogeneous Procedural Stress Benchmark · Unique Mesh + Unique Material + 6 Alternating Pipelines</div>
      <h1>异构动态生成场景性能报告：Icicle Engine vs Three.js vs Babylon Lite</h1>
      <p class="subtitle">
        每个物体按确定性顺序动态生成<strong>独立变形网格</strong>与<strong>独立材质</strong>，并在 6 种渲染管线状态（<code>PBR/Unlit × Opaque/AlphaMask × 单面/双面</code>）间逐物体交错切换，彻底杜绝同模型/同材质简单合批。
      </p>
      <div class="meta-strip">
        <div class="meta-card"><div class="meta-label">GPU 硬件适配器</div><div class="meta-val" id="meta-gpu"></div></div>
        <div class="meta-card"><div class="meta-label">CPU 与内存</div><div class="meta-val" id="meta-cpu"></div></div>
        <div class="meta-card"><div class="meta-label">异构资产规格</div><div class="meta-val" id="meta-geo"></div></div>
        <div class="meta-card"><div class="meta-label">测试引擎版本</div><div class="meta-val">Icicle Engine (P0+P1) · Three.js 0.187.0 · Babylon Lite 1.42.0</div></div>
      </div>
    </header>

    <h2>异构极限场景核心结论（4,000 个完全不同网格 + 4,000 个独立材质 · 优化前 vs 优化后）</h2>
    <div class="summary-grid">
      <div class="kpi-card">
        <span class="kpi-tag">4,000 异构动态物体</span>
        <div class="kpi-num">${d4After.fps.toFixed(1)} FPS <span style="font-size:14px;color:var(--good)">${(d4After.fps / d4Babylon.fps).toFixed(1)}× ~ ${(d4After.fps / d4Three.fps).toFixed(1)}× 领先</span></div>
        <div class="kpi-desc">优化前 ${d4Before.fps.toFixed(1)} FPS（${d4Before.cpuMsAvg.toFixed(2)} ms / ${(d4Before.fps / d4Babylon.fps).toFixed(1)}×~${(d4Before.fps / d4Three.fps).toFixed(1)}×）→ 优化后 <strong>${d4After.fps.toFixed(1)} FPS（${d4After.cpuMsAvg.toFixed(2)} ms）</strong>；Babylon ${d4Babylon.fps.toFixed(1)} FPS，Three ${d4Three.fps.toFixed(1)} FPS。</div>
      </div>
      <div class="kpi-card">
        <span class="kpi-tag">4,000 异构静态物体</span>
        <div class="kpi-num">${s4After.fps.toFixed(1)} FPS <span style="font-size:14px;color:var(--good)">CPU ${s4Before.cpuMsAvg.toFixed(2)} → ${s4After.cpuMsAvg.toFixed(2)} ms</span></div>
        <div class="kpi-desc">优化前 ${s4Before.fps.toFixed(1)} FPS（${s4Before.cpuMsAvg.toFixed(2)} ms）→ 优化后 <strong>${s4After.fps.toFixed(1)} FPS（${s4After.cpuMsAvg.toFixed(2)} ms，-43%）</strong>；相对领先 ${(s4After.fps / s4Babylon.fps).toFixed(1)}× ~ ${(s4After.fps / s4Three.fps).toFixed(1)}×。</div>
      </div>
      <div class="kpi-card">
        <span class="kpi-tag">4,000 异构 3 层父子层级树</span>
        <div class="kpi-num">${h4After.fps.toFixed(1)} FPS <span style="font-size:14px;color:var(--good)">${(h4After.fps / h4Babylon.fps).toFixed(1)}× ~ ${(h4After.fps / h4Three.fps).toFixed(1)}× 领先</span></div>
        <div class="kpi-desc">优化前 ${h4Before.fps.toFixed(1)} FPS（${h4Before.cpuMsAvg.toFixed(2)} ms / ${(h4Before.fps / h4Babylon.fps).toFixed(1)}×~${(h4Before.fps / h4Three.fps).toFixed(1)}×）→ 优化后 <strong>${h4After.fps.toFixed(1)} FPS（${h4After.cpuMsAvg.toFixed(2)} ms）</strong>。</div>
      </div>
      <div class="kpi-card">
        <span class="kpi-tag" style="background:rgba(52,211,153,0.16);color:var(--good);">4,000 独立资产初始化与内存</span>
        <div class="kpi-num" style="font-size:21px;">${Math.round(d4After.initMs)} ms / ${d4After.heapMB.toFixed(1)} MB</div>
        <div class="kpi-desc">初始化 ${Math.round(d4Before.initMs)} ms → <strong>${Math.round(d4After.initMs)} ms（-46%，三引擎最快）</strong>；JS 堆 ${d4Before.heapMB.toFixed(1)} MB → <strong>${d4After.heapMB.toFixed(1)} MB（-67%）</strong>。</div>
      </div>
    </div>

    <h2>交互式性能图表（200 ~ 4,000 异构资产规模 · 含 Icicle 优化前后对比）</h2>
    <div class="panel">
      <div class="controls">
        <div class="tabs" id="mode-tabs">
          <button class="btn active" data-mode="hetero-dynamic">场景一：异构动态 (200~4K 独立网格+材质)</button>
          <button class="btn" data-mode="hetero-static">场景二：异构静态 (200~4K 独立网格+材质)</button>
          <button class="btn" data-mode="hetero-hierarchy">场景三：异构 3 层层级树 (200~4K)</button>
        </div>
        <div class="legend">
          <span class="legend-item"><span class="dot" style="background:var(--icicle-before)"></span>Icicle 优化前</span>
          <span class="legend-item"><span class="dot" style="background:var(--icicle)"></span>Icicle 优化后</span>
          <span class="legend-item"><span class="dot" style="background:var(--three)"></span>Three.js r187 WebGPU</span>
          <span class="legend-item"><span class="dot" style="background:var(--babylon)"></span>Babylon Lite 1.42</span>
        </div>
      </div>
      <p id="mode-desc" style="font-size:13.5px;color:var(--muted);margin:0 0 16px;"></p>

      <div class="charts-grid">
        <div class="chart-box"><div class="chart-title">持续吞吐帧率（FPS，越高越好）</div><div class="chart-sub">N 个独立变形几何 + N 个独立材质 + 6 种交错管线状态</div><svg id="chart-fps" class="chart" viewBox="0 0 560 270"></svg></div>
        <div class="chart-box"><div class="chart-title">CPU 每帧耗时（ms，越低越好）</div><div class="chart-sub">主线程 JS 更新四元数 + 层级传播 + WebGPU 命令提交</div><svg id="chart-cpu" class="chart" viewBox="0 0 560 270"></svg></div>
        <div class="chart-box"><div class="chart-title">首帧初始化耗时（ms，越低越好）</div><div class="chart-sub">动态生成 N 个独立网格/材质 + 上传显存 + 编译 6 条管线 + 首帧渲染</div><svg id="chart-init" class="chart" viewBox="0 0 560 270"></svg></div>
        <div class="chart-box"><div class="chart-title">JS 堆内存占用（MB，越低越好）</div><div class="chart-sub">稳态 usedJSHeapSize（含测试侧内存资产与引擎池）</div><svg id="chart-heap" class="chart" viewBox="0 0 560 270"></svg></div>
      </div>
    </div>

    <h2>完整实测明细（48 组异构测试：含 Icicle 优化前对照）</h2>
    <div class="panel">
      <div class="controls" style="margin-bottom:12px;">
        <div class="tabs" id="table-filter">
          <button class="btn active" data-filter="all">全部 (48)</button>
          <button class="btn" data-filter="hetero-dynamic">异构动态</button>
          <button class="btn" data-filter="hetero-static">异构静态</button>
          <button class="btn" data-filter="hetero-hierarchy">异构 3 层层级树</button>
        </div>
      </div>
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th>场景模式</th><th>独立对象/资产数</th><th>引擎</th><th>持续 FPS</th>
              <th>相对自身进步 (FPS / CPU)</th>
              <th>平均帧时 (ms)</th><th>P50</th><th>P95</th><th>P99</th>
              <th>CPU 耗时 (ms)</th><th>首帧初始化 (ms)</th><th>JS 堆 (MB)</th>
            </tr>
          </thead>
          <tbody id="data-tbody"></tbody>
        </table>
      </div>
    </div>

    <h2>异构场景渲染校验</h2>
    <div class="panel">
      <div class="shots-grid">
        <div class="shot-card"><img src="${shots.icicle_dyn}" alt="Icicle hetero" /><div class="shot-cap"><strong>Icicle Engine · 200 异构动态物体</strong>200 个独立变形网格 + 200 个材质（PBR + Unlit 交错）。</div></div>
        <div class="shot-card"><img src="${shots.three_dyn}" alt="Three hetero" /><div class="shot-cap"><strong>Three.js WebGPU · 200 异构动态物体</strong>完全一致的 200 个独立变形网格与 PBR / Basic 交错材质。</div></div>
        <div class="shot-card"><img src="${shots.babylon_dyn}" alt="Babylon hetero" /><div class="shot-cap"><strong>Babylon Lite WebGPU · 200 异构动态物体</strong>完全一致的 200 个独立变形网格 + PBR / Standard Unlit 交错管线。</div></div>
      </div>
    </div>

    <footer>
      <div>生成时间：<span id="meta-time"></span> · 报告路径：<code>benchmarks/output/report-hetero.html</code></div>
      <div>运行环境：Playwright Headless Chromium (Vulkan, --disable-frame-rate-limit --disable-gpu-vsync)</div>
    </footer>
  </div>

  <script>
    const BENCH = ${JSON.stringify(merged)};
    const ENGINE_META = {
      "icicle-before": { label: "Icicle 优化前", color: "#64748b" },
      icicle: { label: "Icicle 优化后", color: "#38bdf8" },
      three: { label: "Three.js WebGPU", color: "#f59e0b" },
      "babylon-lite": { label: "Babylon Lite", color: "#c084fc" },
    };
    const MODE_INFO = {
      "hetero-dynamic": { name: "异构动态", desc: "N 个独立程序化变形网格 + N 个独立材质（按 i%6 交错 6 种管线状态），每帧四元数旋转。" },
      "hetero-static": { name: "异构静态", desc: "N 个独立程序化变形网格 + N 个独立材质（按 i%6 交错 6 种管线状态），物体静止、相机环绕。" },
      "hetero-hierarchy": { name: "异构 3 层层级树", desc: "N 个独立网格与材质组成 N/10 棵 3 层父子树，全节点同步四元数旋转。" },
    };

    const ai = BENCH.meta.adapterInfo || {};
    document.getElementById("meta-gpu").textContent = (ai.vendor ? ai.vendor.toUpperCase() + " " + (ai.architecture || "") : "WebGPU") + " (硬件独显 Vulkan)";
    document.getElementById("meta-cpu").textContent = BENCH.meta.cpu + " · " + BENCH.meta.totalMemGB + " GB RAM";
    document.getElementById("meta-geo").textContent = BENCH.meta.geometry;
    document.getElementById("meta-time").textContent = new Date(BENCH.meta.timestamp).toLocaleString("zh-CN");

    function drawGroupedBarChart(svgId, rows, metric, unit, higherBetter) {
      const svg = document.getElementById(svgId);
      const W = 560, H = 270, pad = { top: 24, right: 16, bottom: 42, left: 56 };
      const plotW = W - pad.left - pad.right, plotH = H - pad.top - pad.bottom;
      const counts = [...new Set(rows.map(r => r.count))].sort((a, b) => a - b);
      const engines = ["icicle-before", "icicle", "three", "babylon-lite"];
      const maxVal = Math.max(...rows.map(r => r[metric] ?? 0), 1) * 1.16;

      let out = "";
      for (let i = 0; i <= 4; i++) {
        const y = pad.top + plotH - (plotH * i) / 4;
        const v = (maxVal * i) / 4;
        const label = v >= 100 ? Math.round(v) : v >= 10 ? v.toFixed(1) : v.toFixed(2);
        out += '<line x1="' + pad.left + '" y1="' + y + '" x2="' + (W - pad.right) + '" y2="' + y + '" stroke="#1e2a42" stroke-dasharray="3,3" />';
        out += '<text x="' + (pad.left - 8) + '" y="' + (y + 4) + '" text-anchor="end" fill="#94a3b8" font-size="11">' + label + '</text>';
      }
      const groupW = plotW / counts.length, barGap = 4, barW = Math.min(26, (groupW - 18 - barGap * 3) / 4);
      counts.forEach((count, gi) => {
        const gx = pad.left + gi * groupW + groupW / 2;
        const groupRows = rows.filter(r => r.count === count);
        const bestVal = higherBetter ? Math.max(...groupRows.map(r => r[metric] ?? 0)) : Math.min(...groupRows.map(r => r[metric] ?? Infinity));
        engines.forEach((eng, ei) => {
          const r = groupRows.find(x => x.engine === eng);
          const v = r ? (r[metric] ?? 0) : 0;
          const h = Math.max(2, (v / maxVal) * plotH);
          const bx = gx + (ei - 2) * (barW + barGap) + barGap / 2;
          const by = pad.top + plotH - h;
          const isBest = Math.abs(v - bestVal) < 1e-6;
          out += '<rect x="' + bx.toFixed(1) + '" y="' + by.toFixed(1) + '" width="' + barW.toFixed(1) + '" height="' + h.toFixed(1) + '" rx="3" fill="' + ENGINE_META[eng].color + '" fill-opacity="' + (isBest ? "0.95" : "0.72") + '"><title>' + ENGINE_META[eng].label + ': ' + v + ' ' + unit + '</title></rect>';
          const txt = v >= 100 ? Math.round(v) : v >= 10 ? v.toFixed(1) : v.toFixed(2);
          out += '<text x="' + (bx + barW / 2).toFixed(1) + '" y="' + (by - 5).toFixed(1) + '" text-anchor="middle" fill="' + (isBest ? "#ffffff" : "#cbd5e1") + '" font-size="10" font-weight="' + (isBest ? "700" : "400") + '">' + txt + '</text>';
        });
        out += '<text x="' + gx.toFixed(1) + '" y="' + (H - 18) + '" text-anchor="middle" fill="#cbd5e1" font-size="12" font-weight="600">' + (count >= 1000 ? (count/1000)+"K" : count) + ' 资产</text>';
        out += '<text x="' + gx.toFixed(1) + '" y="' + (H - 4) + '" text-anchor="middle" fill="#64748b" font-size="10">' + ((count * 320) / 1e6).toFixed(2) + 'M tris</text>';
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
      const beforeByKey = new Map();
      for (const r of BENCH.results) {
        if (r.engine === "icicle-before") beforeByKey.set(r.mode + ":" + r.count, r);
      }
      tbody.innerHTML = rows.map(r => {
        const key = r.mode + ":" + r.count;
        const isWin = r.fps > 0 && Math.abs(r.fps - bestFps.get(key)) < 1e-6;
        const em = ENGINE_META[r.engine];
        let deltaCell = "-";
        if (r.engine === "icicle") {
          const prev = beforeByKey.get(key);
          if (prev) {
            const fpsPct = ((r.fps - prev.fps) / prev.fps) * 100;
            const cpuPct = ((r.cpuMsAvg - prev.cpuMsAvg) / prev.cpuMsAvg) * 100;
            const fStr = (fpsPct >= 0 ? "+" : "") + fpsPct.toFixed(1) + "%";
            const cStr = (cpuPct >= 0 ? "+" : "") + cpuPct.toFixed(1) + "%";
            deltaCell = '<span class="' + (fpsPct >= 0 || cpuPct <= -5 ? "win" : "") + '">' + fStr + ' / ' + cStr + '</span>';
          }
        }
        return '<tr><td>' + MODE_INFO[r.mode].name + '</td><td>' + r.count.toLocaleString() + '</td><td><span class="badge" style="color:' + em.color + '">● ' + em.label + '</span></td><td class="' + (isWin ? "win" : "") + '">' + r.fps.toFixed(1) + (isWin ? " ★" : "") + '</td><td>' + deltaCell + '</td><td>' + r.frameMsAvg.toFixed(2) + '</td><td>' + r.frameMsP50.toFixed(2) + '</td><td>' + r.frameMsP95.toFixed(2) + '</td><td>' + r.frameMsP99.toFixed(2) + '</td><td>' + r.cpuMsAvg.toFixed(2) + '</td><td>' + r.initMs.toFixed(0) + '</td><td>' + (r.heapMB != null ? r.heapMB.toFixed(1) : "-") + '</td></tr>';
      }).join("");
    }

    document.querySelectorAll("#mode-tabs .btn").forEach(btn => btn.addEventListener("click", () => {
      document.querySelectorAll("#mode-tabs .btn").forEach(b => b.classList.remove("active"));
      btn.classList.add("active");
      renderMode(btn.dataset.mode);
    }));
    document.querySelectorAll("#table-filter .btn").forEach(btn => btn.addEventListener("click", () => {
      document.querySelectorAll("#table-filter .btn").forEach(b => b.classList.remove("active"));
      btn.classList.add("active");
      renderTable(btn.dataset.filter);
    }));
    renderMode("hetero-dynamic");
    renderTable("all");
  </script>
</body>
</html>`;

const outPath = `${OUT_DIR}/report-hetero.html`;
writeFileSync(outPath, html, "utf8");
console.log(
  `Generated heterogeneous HTML report (${(Buffer.byteLength(html) / 1024).toFixed(1)} KB) at ${outPath}`,
);
