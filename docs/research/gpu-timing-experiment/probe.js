// Shared probe: runs in Node (dawn.node), a page, or a Worker.
const now = () => performance.now();
function stats(arr) {
  const s = [...arr].sort((a, b) => a - b);
  const q = (p) => s[Math.min(s.length - 1, Math.floor(p * s.length))];
  const r = (x) => (x === undefined ? x : +x.toFixed(3));
  return { n: s.length, min: r(s[0]), p50: r(q(0.5)), p90: r(q(0.9)), max: r(s[s.length - 1]) };
}
function granularity(values) {
  let tz = 64;
  for (const v of values)
    if (v !== 0n) {
      let t = 0;
      let x = v;
      while ((x & 1n) === 0n && t < 64) {
        x >>= 1n;
        t++;
      }
      tz = Math.min(tz, t);
    }
  return {
    trailingZeroBits: tz,
    allMultipleOf100us: values.every((v) => v % 100000n === 0n),
    allMultipleOf1us: values.every((v) => v % 1000n === 0n),
  };
}
const WGSL = `
  @group(0) @binding(0) var<uniform> k: vec4u;
  @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
    let p = array(vec2f(-1,-1), vec2f(3,-1), vec2f(-1,3)); return vec4f(p[i], 0, 1); }
  @fragment fn fs(@builtin(position) p: vec4f) -> @location(0) vec4f {
    var a = p.x * 0.001; for (var i = 0u; i < k.x; i++) { a = fract(sin(a) * 43758.5453 + p.y); } return vec4f(a, a, a, 1); }
  @group(0) @binding(1) var<storage, read_write> buf: array<f32>;
  @compute @workgroup_size(64) fn cs(@builtin(global_invocation_id) g: vec3u) {
    var a = f32(g.x); for (var i = 0u; i < k.x; i++) { a = fract(sin(a) * 43758.5453); } buf[g.x] = a; }`;

export async function probe(gpu, label, { frames = 0, canvasCtx = null, raf = null } = {}) {
  const adapter = await gpu.requestAdapter();
  if (!adapter) return { label, error: "no adapter" };
  const info = adapter.info ?? {};
  const out = {
    label,
    adapter: `${info.vendor}/${info.architecture}/${info.description}`,
    timestampQuery: adapter.features.has("timestamp-query"),
    otherTimestampFeatures: [...adapter.features].filter((f) => /timestamp/.test(f) && f !== "timestamp-query"),
  };
  const device = await adapter.requestDevice({
    requiredFeatures: out.timestampQuery ? ["timestamp-query"] : [],
  });
  const errors = [];
  device.addEventListener?.("uncapturederror", (e) => errors.push(e.error.message));
  const shader = device.createShaderModule({ code: WGSL });
  const fmt = "rgba8unorm";
  const rp = device.createRenderPipeline({
    layout: "auto",
    vertex: { module: shader },
    fragment: { module: shader, targets: [{ format: fmt }] },
  });
  const cp = device.createComputePipeline({ layout: "auto", compute: { module: shader } });
  const target = device.createTexture({ size: [1024, 1024], format: fmt, usage: GPUTextureUsage.RENDER_ATTACHMENT });
  const storage = device.createBuffer({ size: 65536 * 4, usage: GPUBufferUsage.STORAGE });
  const ks = [1, 16, 64, 256];
  const ubufs = ks.map((k) => {
    const b = device.createBuffer({ size: 16, usage: GPUBufferUsage.UNIFORM, mappedAtCreation: true });
    new Uint32Array(b.getMappedRange())[0] = k;
    b.unmap();
    return b;
  });
  const rbg = ubufs.map((b) =>
    device.createBindGroup({ layout: rp.getBindGroupLayout(0), entries: [{ binding: 0, resource: { buffer: b } }] }),
  );
  const cbg = ubufs.map((b) =>
    device.createBindGroup({
      layout: cp.getBindGroupLayout(0),
      entries: [
        { binding: 0, resource: { buffer: b } },
        { binding: 1, resource: { buffer: storage } },
      ],
    }),
  );
  if (out.timestampQuery) {
    const N = ks.length * 2 * 2 * 4;
    const qs = device.createQuerySet({ type: "timestamp", count: N });
    const resolve = device.createBuffer({ size: N * 8, usage: GPUBufferUsage.QUERY_RESOLVE | GPUBufferUsage.COPY_SRC });
    const read = device.createBuffer({ size: N * 8, usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ });
    {
      const e = device.createCommandEncoder();
      const p = e.beginRenderPass({ colorAttachments: [{ view: target.createView(), loadOp: "clear", storeOp: "store" }] });
      p.setPipeline(rp);
      p.setBindGroup(0, rbg[0]);
      p.draw(3);
      p.end();
      device.queue.submit([e.finish()]);
      await device.queue.onSubmittedWorkDone();
    }
    const e = device.createCommandEncoder();
    let q = 0;
    const labels = [];
    for (let rep = 0; rep < 4; rep++)
      for (let i = 0; i < ks.length; i++) {
        const r = e.beginRenderPass({
          colorAttachments: [{ view: target.createView(), loadOp: "clear", storeOp: "store" }],
          timestampWrites: { querySet: qs, beginningOfPassWriteIndex: q, endOfPassWriteIndex: q + 1 },
        });
        r.setPipeline(rp);
        r.setBindGroup(0, rbg[i]);
        r.draw(3);
        r.end();
        labels.push(`render1024^2 k=${ks[i]}`);
        q += 2;
        const c = e.beginComputePass({
          timestampWrites: { querySet: qs, beginningOfPassWriteIndex: q, endOfPassWriteIndex: q + 1 },
        });
        c.setPipeline(cp);
        c.setBindGroup(0, cbg[i]);
        c.dispatchWorkgroups(1024);
        c.end();
        labels.push(`compute65536 k=${ks[i]}`);
        q += 2;
      }
    e.resolveQuerySet(qs, 0, N, resolve, 0);
    e.copyBufferToBuffer(resolve, 0, read, 0, N * 8);
    const t0 = now();
    device.queue.submit([e.finish()]);
    const done = device.queue.onSubmittedWorkDone().then(() => now() - t0);
    await read.mapAsync(GPUMapMode.READ);
    out.batchMapAsyncMs = +(now() - t0).toFixed(2);
    out.batchWorkDoneMs = +(await done).toFixed(2);
    const vals = [...new BigUint64Array(read.getMappedRange().slice(0))];
    read.unmap();
    out.granularity = granularity(vals);
    out.zeros = vals.filter((x) => x === 0n).length;
    out.firstRaw = vals.slice(0, 4).map(String);
    out.monotonic = vals.every((x, j) => j === 0 || x >= vals[j - 1]);
    const per = {};
    for (let j = 0; j < labels.length; j++) {
      (per[labels[j]] ??= []).push(+(Number(vals[2 * j + 1] - vals[2 * j]) / 1e3).toFixed(1));
    }
    out.passMicros = per;
    const lat = [];
    for (let f = 0; f < 10; f++) {
      const e2 = device.createCommandEncoder();
      const r = e2.beginRenderPass({
        colorAttachments: [{ view: target.createView(), loadOp: "clear", storeOp: "store" }],
        timestampWrites: { querySet: qs, beginningOfPassWriteIndex: 0, endOfPassWriteIndex: 1 },
      });
      r.setPipeline(rp);
      r.setBindGroup(0, rbg[1]);
      r.draw(3);
      r.end();
      e2.resolveQuerySet(qs, 0, 2, resolve, 0);
      e2.copyBufferToBuffer(resolve, 0, read, 0, 16);
      const s = now();
      device.queue.submit([e2.finish()]);
      await read.mapAsync(GPUMapMode.READ);
      lat.push(now() - s);
      read.unmap();
    }
    out.smallReadbackLatencyMs = stats(lat);
  }
  if (canvasCtx && raf) {
    const cf = navigator.gpu.getPreferredCanvasFormat();
    canvasCtx.configure({ device, format: cf, alphaMode: "opaque" });
    const crp = device.createRenderPipeline({
      layout: "auto",
      vertex: { module: shader },
      fragment: { module: shader, targets: [{ format: cf }] },
    });
    const cbg2 = device.createBindGroup({ layout: crp.getBindGroupLayout(0), entries: [{ binding: 0, resource: { buffer: ubufs[1] } }] });
    for (const heavy of [0, info.vendor === "google" ? 64 : 16384]) {
      const hb = device.createBuffer({ size: 16, usage: GPUBufferUsage.UNIFORM, mappedAtCreation: true });
      new Uint32Array(hb.getMappedRange())[0] = heavy;
      hb.unmap();
      const hbg = device.createBindGroup({ layout: rp.getBindGroupLayout(0), entries: [{ binding: 0, resource: { buffer: hb } }] });
      const tq = out.timestampQuery;
      const RING = 3;
      const fqs = tq ? device.createQuerySet({ type: "timestamp", count: 4 * RING }) : null;
      const fres = tq ? device.createBuffer({ size: 256 * RING, usage: GPUBufferUsage.QUERY_RESOLVE | GPUBufferUsage.COPY_SRC }) : null;
      const ring = tq
        ? Array.from({ length: RING }, () => ({ buf: device.createBuffer({ size: 32, usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ }), busy: false }))
        : [];
      const rafDt = [];
      const workDone = [];
      const tsMinusNow = [];
      const gpuFrame = [];
      const doneAt = [];
      const lagFrames = [];
      let skipped = 0;
      let last;
      await new Promise((res) => {
        let n = 0;
        const tick = (ts) => {
          tsMinusNow.push(now() - ts);
          if (last !== undefined) rafDt.push(ts - last);
          last = ts;
          const frame = n;
          const slot = ring[frame % RING];
          const timed = tq && !slot.busy;
          if (tq && !timed) skipped++;
          const base = (frame % RING) * 4;
          const e = device.createCommandEncoder();
          if (heavy) {
            const h = e.beginRenderPass({
              colorAttachments: [{ view: target.createView(), loadOp: "clear", storeOp: "store" }],
              ...(timed ? { timestampWrites: { querySet: fqs, beginningOfPassWriteIndex: base } } : {}),
            });
            h.setPipeline(rp);
            h.setBindGroup(0, hbg);
            h.draw(3);
            h.end();
          }
          const r = e.beginRenderPass({
            colorAttachments: [{ view: canvasCtx.getCurrentTexture().createView(), loadOp: "clear", storeOp: "store" }],
            ...(timed
              ? { timestampWrites: heavy ? { querySet: fqs, endOfPassWriteIndex: base + 1 } : { querySet: fqs, beginningOfPassWriteIndex: base, endOfPassWriteIndex: base + 1 } }
              : {}),
          });
          r.setPipeline(crp);
          r.setBindGroup(0, cbg2);
          r.draw(3);
          r.end();
          if (timed) {
            e.resolveQuerySet(fqs, base, 2, fres, (frame % RING) * 256);
            e.copyBufferToBuffer(fres, (frame % RING) * 256, slot.buf, 0, 16);
          }
          const s = now();
          device.queue.submit([e.finish()]);
          device.queue.onSubmittedWorkDone().then(() => { workDone.push(now() - s); doneAt.push(now()); });
          if (timed) {
            slot.busy = true;
            slot.buf.mapAsync(GPUMapMode.READ).then(() => {
              const v = new BigUint64Array(slot.buf.getMappedRange(0, 16));
              gpuFrame.push(Number(v[1] - v[0]) / 1e6);
              slot.buf.unmap();
              slot.busy = false;
              lagFrames.push(n - frame);
            });
          }
          if (++n < frames) raf(tick);
          else setTimeout(res, 300);
        };
        raf(tick);
      });
      out[`frameLoop heavy=${heavy}`] = {
        rafIntervalMs: stats(rafDt),
        rafCallbackDelayAfterTsMs: stats(tsMinusNow),
        workDoneAfterSubmitMs: stats(workDone),
        workDoneIntervalMs: stats(doneAt.slice(1).map((t, i) => t - doneAt[i])),
        rafFps: +(1000 / stats(rafDt).p50).toFixed(1),
        completedFps: +((doneAt.length - 1) / ((doneAt.at(-1) - doneAt[0]) / 1000)).toFixed(1),
        ...(tq ? { gpuFrameMs: stats(gpuFrame), readbackLagFrames: stats(lagFrames), skippedForBusyRing: skipped } : {}),
      };
    }
  }
  out.perfNowGranularityUs = (() => {
    let m = Infinity;
    let p = now();
    for (let i = 0; i < 300000; i++) {
      const x = now();
      if (x !== p) {
        m = Math.min(m, x - p);
        p = x;
      }
    }
    return +(m * 1000).toFixed(2);
  })();
  out.crossOriginIsolated = globalThis.crossOriginIsolated;
  out.errors = errors;
  device.destroy();
  return out;
}
