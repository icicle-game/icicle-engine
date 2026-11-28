import type { Optional } from "@icicle-engine/core";
import type {
  Access,
  GpuSession,
  GraphBuffer,
  GraphBuilder,
  PassResources,
} from "@icicle-engine/gpu";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import { EMITTER_DISPATCH_STRIDE, particleSimLibrary } from "./sim.ts";

export const SORT_ENTRY_BYTES = 16;
export const SORT_WORKGROUP_SIZE = 256;
export const SORT_LOCAL_BLOCK = 512;

const SORT_STEP_STRIDE = EMITTER_DISPATCH_STRIDE; // 256B dynamic uniform alignment
const SORT_VIEW_BYTES = 48; // 3 * vec4f
const BATCH_DESC_WORDS = 8; // 32B
const INDIRECT_WORDS = 4; // 16B: vertexCount, instanceCount, firstVertex, firstInstance
const computeStage = 4;

const SORT_MODE_INDEX = {
  byDistance: 1,
  byAge: 2,
} as const;

export interface SortBatchSpec {
  readonly emitters: readonly { readonly emitterSlot: number; readonly capacity: number }[];
  readonly sortMode: "byDistance" | "byAge";
  readonly vertexCount: number;
  readonly clusterCount: number;
}

export interface PlannedSortBatch {
  readonly batchIndex: number;
  readonly sortOffset: number;
  readonly paddedN: number;
  readonly indirectByteOffset: number;
  readonly emitters: readonly number[];
}

export interface SortCamera {
  readonly cameraPos: readonly [number, number, number];
  readonly cameraForward: readonly [number, number, number];
  readonly isOrtho: boolean;
}

export interface ParticleBitonicSorter {
  readonly dummySortEntries: GPUBuffer;
  encode(
    graph: GraphBuilder,
    passName: string,
    batches: readonly SortBatchSpec[],
    camera: SortCamera,
    handles: {
      readonly particles: GraphBuffer;
      readonly lists: GraphBuffer;
      readonly configs: GraphBuffer;
      readonly counters: GraphBuffer;
    },
  ): Optional<{
    readonly sortEntries: GraphBuffer;
    readonly sortIndirect: GraphBuffer;
    readonly batches: readonly PlannedSortBatch[];
  }>;
  ready(): Promise<void>;
  destroy(): void;
}

function nextPow2(n: number): number {
  let p = 2;
  while (p < n) p <<= 1;
  return p;
}

const sortCommonWesl = /* wgsl */ `
struct SortViewUniform {
  camera_pos_ortho: vec4f,
  camera_fwd_pad: vec4f,
  counts: vec4u,
}

struct SortBatchDesc {
  emitter_list_offset: u32,
  emitter_count: u32,
  sort_offset: u32,
  padded_n: u32,
  sort_mode: u32,
  vertex_count: u32,
  cluster_count: u32,
  prefix_offset: u32,
}

struct SortStepUniform {
  sort_offset: u32,
  padded_n: u32,
  k_or_mode: u32,
  j: u32,
  emitter_list_offset: u32,
  emitter_count: u32,
  prefix_offset: u32,
  pad: u32,
}

fn float_to_ordered_u32(v: f32) -> u32 {
  let bits = bitcast<u32>(v);
  let mask = select(0x80000000u, 0xffffffffu, (bits & 0x80000000u) != 0u);
  return bits ^ mask;
}

fn float_to_desc_key(v: f32) -> u32 {
  // Larger value -> smaller key (back-to-front); strictly < 0xffffffffu sentinel.
  return min(0xffffffffu - float_to_ordered_u32(v), 0xfffffffeu);
}

fn sort_less(ka: u32, ea: u32, sa: u32, kb: u32, eb: u32, sb: u32) -> bool {
  if (ka != kb) { return ka < kb; }
  if (ea != eb) { return ea < eb; }
  return sa < sb;
}
`;

const prepareBatchesWesl = /* wgsl */ `
import icicle_particles_common::{EmitterCountersRead};
import icicle_particles_sort::{SortViewUniform, SortBatchDesc};

@group(0) @binding(0) var<uniform> sort_view: SortViewUniform;
@group(0) @binding(1) var<storage, read> counters: array<EmitterCountersRead>;
@group(0) @binding(2) var<storage, read> batch_descs: array<SortBatchDesc>;
@group(0) @binding(3) var<storage, read_write> batch_runtime: array<u32>;
@group(0) @binding(4) var<storage, read_write> sort_indirect: array<u32>;

@compute @workgroup_size(64)
fn prepare_batches(@builtin(global_invocation_id) id: vec3u) {
  let b = id.x;
  if (b >= sort_view.counts.x) { return; }
  let desc = batch_descs[b];
  var acc = 0u;
  batch_runtime[desc.prefix_offset] = 0u;
  for (var i = 0u; i < desc.emitter_count; i++) {
    let em = batch_runtime[desc.emitter_list_offset + i];
    acc += counters[em].alive_in;
    batch_runtime[desc.prefix_offset + i + 1u] = acc;
  }
  let base = b * 4u;
  sort_indirect[base + 0u] = desc.vertex_count;
  sort_indirect[base + 1u] = acc * max(desc.cluster_count, 1u);
  sort_indirect[base + 2u] = 0u;
  sort_indirect[base + 3u] = 0u;
}
`;

const initLocalWesl = /* wgsl */ `
import icicle_particles_common::{
  Particle, SortEntry, EmitterCountersRead, EmitterGpuConfig,
  PARTICLE_FLAG_LOCAL_SPACE, transform_point
};
import icicle_particles_sort::{
  SortViewUniform, SortStepUniform, float_to_desc_key, sort_less
};

@group(0) @binding(0) var<uniform> sort_view: SortViewUniform;
@group(0) @binding(1) var<storage, read> particles: array<Particle>;
@group(0) @binding(2) var<storage, read> lists: array<u32>;
@group(0) @binding(3) var<storage, read> configs: array<EmitterGpuConfig>;
@group(0) @binding(4) var<storage, read> counters: array<EmitterCountersRead>;
@group(0) @binding(5) var<storage, read> batch_runtime: array<u32>;
@group(0) @binding(6) var<storage, read_write> sort_entries: array<SortEntry>;

@group(1) @binding(0) var<uniform> step: SortStepUniform;

var<workgroup> s_keys: array<u32, ${SORT_LOCAL_BLOCK}>;
var<workgroup> s_slots: array<u32, ${SORT_LOCAL_BLOCK}>;
var<workgroup> s_emitters: array<u32, ${SORT_LOCAL_BLOCK}>;

fn compute_sort_key(cfg: EmitterGpuConfig, p: Particle, sort_mode: u32) -> u32 {
  if (sort_mode == 2u) {
    // byAge: older particles have larger age -> smaller key -> drawn first (behind younger).
    return float_to_desc_key(p.pos_age.w);
  }
  let local_space = (cfg.pool.z & PARTICLE_FLAG_LOCAL_SPACE) != 0u;
  let wp = select(p.pos_age.xyz, transform_point(cfg, p.pos_age.xyz), local_space);
  let delta = wp - sort_view.camera_pos_ortho.xyz;
  if (sort_view.camera_pos_ortho.w > 0.5) {
    return float_to_desc_key(dot(delta, sort_view.camera_fwd_pad.xyz));
  }
  return float_to_desc_key(dot(delta, delta));
}

@compute @workgroup_size(${SORT_WORKGROUP_SIZE})
fn bitonic_init_local(
  @builtin(workgroup_id) wg_id: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
) {
  let tid = lid.x;
  let sort_offset = step.sort_offset;
  let padded_n = step.padded_n;
  let sort_mode = step.k_or_mode;
  let emitter_list_offset = step.emitter_list_offset;
  let emitter_count = step.emitter_count;
  let prefix_offset = step.prefix_offset;

  let block_base = wg_id.x * ${SORT_LOCAL_BLOCK}u;
  let total_alive = batch_runtime[prefix_offset + emitter_count];

  for (var half = 0u; half < 2u; half++) {
    let local_i = tid + half * ${SORT_WORKGROUP_SIZE}u;
    let g = block_base + local_i;
    var key = 0xffffffffu;
    var slot = 0u;
    var em = 0u;
    if (g < total_alive && g < padded_n) {
      var lo = 0u;
      var hi = emitter_count;
      while (lo + 1u < hi) {
        let mid = (lo + hi) >> 1u;
        if (batch_runtime[prefix_offset + mid] <= g) {
          lo = mid;
        } else {
          hi = mid;
        }
      }
      em = batch_runtime[emitter_list_offset + lo];
      let local_idx = g - batch_runtime[prefix_offset + lo];
      let cfg = configs[em];
      let cnt = counters[em];
      let base = cfg.pool.x;
      let cap = cfg.pool.y;
      let alive_base = select(3u * base + cap, 3u * base + 2u * cap, cnt.ping_pong != 0u);
      slot = lists[alive_base + local_idx];
      let p = particles[slot];
      key = compute_sort_key(cfg, p, sort_mode);
    }
    s_keys[local_i] = key;
    s_slots[local_i] = slot;
    s_emitters[local_i] = em;
  }
  workgroupBarrier();

  for (var k = 2u; k <= ${SORT_LOCAL_BLOCK}u; k <<= 1u) {
    for (var j = k >> 1u; j >= 1u; j >>= 1u) {
      let low_mask = j - 1u;
      let li = ((tid & ~low_mask) << 1u) | (tid & low_mask);
      let lixj = li | j;
      let gi = block_base + li;
      let asc = (gi & k) == 0u;

      let ka = s_keys[li];
      let ea = s_emitters[li];
      let sa = s_slots[li];
      let kb = s_keys[lixj];
      let eb = s_emitters[lixj];
      let sb = s_slots[lixj];

      let a_lt_b = sort_less(ka, ea, sa, kb, eb, sb);
      let do_swap = select(a_lt_b, !a_lt_b, asc);
      if (do_swap) {
        s_keys[li] = kb;
        s_slots[li] = sb;
        s_emitters[li] = eb;
        s_keys[lixj] = ka;
        s_slots[lixj] = sa;
        s_emitters[lixj] = ea;
      }
      workgroupBarrier();
    }
  }

  for (var half = 0u; half < 2u; half++) {
    let local_i = tid + half * ${SORT_WORKGROUP_SIZE}u;
    let g = block_base + local_i;
    if (g < padded_n) {
      sort_entries[sort_offset + g] = SortEntry(s_keys[local_i], s_slots[local_i], s_emitters[local_i], 0u);
    }
  }
}
`;

const mergeWesl = /* wgsl */ `
import icicle_particles_common::{SortEntry};
import icicle_particles_sort::{SortStepUniform, sort_less};

@group(0) @binding(0) var<storage, read_write> sort_entries: array<SortEntry>;
@group(1) @binding(0) var<uniform> step: SortStepUniform;

var<workgroup> s_keys: array<u32, ${SORT_LOCAL_BLOCK}>;
var<workgroup> s_slots: array<u32, ${SORT_LOCAL_BLOCK}>;
var<workgroup> s_emitters: array<u32, ${SORT_LOCAL_BLOCK}>;

@compute @workgroup_size(${SORT_WORKGROUP_SIZE})
fn bitonic_global_step(@builtin(global_invocation_id) id: vec3u) {
  let sort_offset = step.sort_offset;
  let padded_n = step.padded_n;
  let k = step.k_or_mode;
  let j = step.j;

  let t = id.x;
  if (t >= (padded_n >> 1u)) { return; }
  let low_mask = j - 1u;
  let i = ((t & ~low_mask) << 1u) | (t & low_mask);
  let ixj = i | j;
  let asc = (i & k) == 0u;

  let a = sort_entries[sort_offset + i];
  let b = sort_entries[sort_offset + ixj];
  let a_lt_b = sort_less(a.key, a.emitter, a.slot, b.key, b.emitter, b.slot);
  let do_swap = select(a_lt_b, !a_lt_b, asc);
  if (do_swap) {
    sort_entries[sort_offset + i] = b;
    sort_entries[sort_offset + ixj] = a;
  }
}

@compute @workgroup_size(${SORT_WORKGROUP_SIZE})
fn bitonic_local_merge(
  @builtin(workgroup_id) wg_id: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
) {
  let tid = lid.x;
  let sort_offset = step.sort_offset;
  let padded_n = step.padded_n;
  let k = step.k_or_mode;
  let block_base = wg_id.x * ${SORT_LOCAL_BLOCK}u;
  let asc = (block_base & k) == 0u;

  for (var half = 0u; half < 2u; half++) {
    let local_i = tid + half * ${SORT_WORKGROUP_SIZE}u;
    let g = block_base + local_i;
    var key = 0xffffffffu;
    var slot = 0u;
    var em = 0u;
    if (g < padded_n) {
      let entry = sort_entries[sort_offset + g];
      key = entry.key;
      slot = entry.slot;
      em = entry.emitter;
    }
    s_keys[local_i] = key;
    s_slots[local_i] = slot;
    s_emitters[local_i] = em;
  }
  workgroupBarrier();

  for (var j = ${SORT_WORKGROUP_SIZE}u; j >= 1u; j >>= 1u) {
    let low_mask = j - 1u;
    let li = ((tid & ~low_mask) << 1u) | (tid & low_mask);
    let lixj = li | j;

    let ka = s_keys[li];
    let ea = s_emitters[li];
    let sa = s_slots[li];
    let kb = s_keys[lixj];
    let eb = s_emitters[lixj];
    let sb = s_slots[lixj];

    let a_lt_b = sort_less(ka, ea, sa, kb, eb, sb);
    let do_swap = select(a_lt_b, !a_lt_b, asc);
    if (do_swap) {
      s_keys[li] = kb;
      s_slots[li] = sb;
      s_emitters[li] = eb;
      s_keys[lixj] = ka;
      s_slots[lixj] = sa;
      s_emitters[lixj] = ea;
    }
    workgroupBarrier();
  }

  for (var half = 0u; half < 2u; half++) {
    let local_i = tid + half * ${SORT_WORKGROUP_SIZE}u;
    let g = block_base + local_i;
    if (g < padded_n) {
      sort_entries[sort_offset + g] = SortEntry(s_keys[local_i], s_slots[local_i], s_emitters[local_i], 0u);
    }
  }
}
`;

const sortLibrary: ShaderLibrary = {
  name: "icicle_particles_sort",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": sortCommonWesl,
    "./prepare.wesl": prepareBatchesWesl,
    "./init.wesl": initLocalWesl,
    "./merge.wesl": mergeWesl,
  },
};

interface StepDispatch {
  readonly kind: "init" | "global" | "localMerge";
  readonly stepSlot: number;
  readonly workgroups: number;
}

/** Creates a deterministic GPU Compute Bitonic Sorter for per-View particle depth/age ordering. */
export function createParticleBitonicSorter(session: GpuSession): ParticleBitonicSorter {
  const { device, tier } = session;

  const libraries = new ShaderLibraries();
  libraries.register(particleSimLibrary);
  libraries.register(sortLibrary);
  const link = (root: string) => libraries.link({ root, tier, features: device.features });

  const dummySortEntries = session.createBuffer({
    label: "icicle.particles.dummySortEntries",
    size: SORT_ENTRY_BYTES,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
  });
  device.queue.writeBuffer(dummySortEntries, 0, new Uint32Array([0xffffffff, 0, 0, 0]));

  const prepareGroup0Layout = device.createBindGroupLayout({
    label: "icicle.particles.sort.prepare.g0",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      { binding: 1, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 2, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 3, visibility: computeStage, buffer: { type: "storage" } },
      { binding: 4, visibility: computeStage, buffer: { type: "storage" } },
    ],
  });
  const initGroup0Layout = device.createBindGroupLayout({
    label: "icicle.particles.sort.init.g0",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      { binding: 1, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 2, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 3, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 4, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 5, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 6, visibility: computeStage, buffer: { type: "storage" } },
    ],
  });
  const mergeGroup0Layout = device.createBindGroupLayout({
    label: "icicle.particles.sort.merge.g0",
    entries: [{ binding: 0, visibility: computeStage, buffer: { type: "storage" } }],
  });
  const stepGroup1Layout = device.createBindGroupLayout({
    label: "icicle.particles.sort.step.g1",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform", hasDynamicOffset: true } },
    ],
  });

  const pipePrepare = session.pipelines.compute(`icicle.particles.sort.prepare/${tier}`, {
    shader: () => link("icicle_particles_sort::prepare"),
    descriptor: {
      layout: device.createPipelineLayout({
        label: "icicle.particles.sort.prepareLayout",
        bindGroupLayouts: [prepareGroup0Layout],
      }),
      compute: { entryPoint: "prepare_batches" },
    },
  });
  const pipeInit = session.pipelines.compute(`icicle.particles.sort.init/${tier}`, {
    shader: () => link("icicle_particles_sort::init"),
    descriptor: {
      layout: device.createPipelineLayout({
        label: "icicle.particles.sort.initLayout",
        bindGroupLayouts: [initGroup0Layout, stepGroup1Layout],
      }),
      compute: { entryPoint: "bitonic_init_local" },
    },
  });
  const pipeGlobal = session.pipelines.compute(`icicle.particles.sort.global/${tier}`, {
    shader: () => link("icicle_particles_sort::merge"),
    descriptor: {
      layout: device.createPipelineLayout({
        label: "icicle.particles.sort.mergeLayout",
        bindGroupLayouts: [mergeGroup0Layout, stepGroup1Layout],
      }),
      compute: { entryPoint: "bitonic_global_step" },
    },
  });
  const pipeLocalMerge = session.pipelines.compute(`icicle.particles.sort.localMerge/${tier}`, {
    shader: () => link("icicle_particles_sort::merge"),
    descriptor: {
      layout: device.createPipelineLayout({
        label: "icicle.particles.sort.mergeLayout",
        bindGroupLayouts: [mergeGroup0Layout, stepGroup1Layout],
      }),
      compute: { entryPoint: "bitonic_local_merge" },
    },
  });

  const allPipelines = [pipePrepare, pipeInit, pipeGlobal, pipeLocalMerge];

  return {
    dummySortEntries,
    encode(graph, passName, batches, camera, handles) {
      if (batches.length === 0) return undefined;

      // Pack batch descriptors, emitter lists, prefix space, and dynamic step records.
      const planned: PlannedSortBatch[] = [];
      const descData = new Uint32Array(batches.length * BATCH_DESC_WORDS);
      const emitterIds: number[] = [];
      const prefixOffsets: number[] = [];

      let totalPaddedN = 0;
      let totalPrefixWords = 0;
      for (let b = 0; b < batches.length; b++) {
        const spec = batches[b] as SortBatchSpec;
        const emitterListOffset = emitterIds.length;
        let capSum = 0;
        for (const em of spec.emitters) {
          emitterIds.push(em.emitterSlot >>> 0);
          capSum += Math.max(1, em.capacity);
        }
        const paddedN = nextPow2(Math.max(2, capSum));
        const sortOffset = totalPaddedN;
        totalPaddedN += paddedN;
        prefixOffsets.push(totalPrefixWords);
        totalPrefixWords += spec.emitters.length + 1;

        planned.push({
          batchIndex: b,
          sortOffset,
          paddedN,
          indirectByteOffset: b * INDIRECT_WORDS * 4,
          emitters: spec.emitters.map((e) => e.emitterSlot),
        });
        const o = b * BATCH_DESC_WORDS;
        descData[o + 0] = emitterListOffset >>> 0;
        descData[o + 1] = spec.emitters.length >>> 0;
        descData[o + 2] = sortOffset >>> 0;
        descData[o + 3] = paddedN >>> 0;
        descData[o + 4] = SORT_MODE_INDEX[spec.sortMode];
        descData[o + 5] = spec.vertexCount >>> 0;
        descData[o + 6] = Math.max(1, spec.clusterCount) >>> 0;
        descData[o + 7] = 0; // filled after emitterIds.length is finalized
      }

      const prefixBase = emitterIds.length;
      for (let b = 0; b < batches.length; b++) {
        descData[b * BATCH_DESC_WORDS + 7] = (prefixBase + (prefixOffsets[b] as number)) >>> 0;
      }

      const runtimeWords = Math.max(4, prefixBase + totalPrefixWords);
      const runtimeInitData = new Uint32Array(runtimeWords);
      for (let i = 0; i < emitterIds.length; i++) {
        runtimeInitData[i] = emitterIds[i] as number;
      }

      // Build dynamic step uniform records for all batches.
      interface StepRecord {
        readonly sortOffset: number;
        readonly paddedN: number;
        readonly kOrMode: number;
        readonly j: number;
        readonly emitterListOffset: number;
        readonly emitterCount: number;
        readonly prefixOffset: number;
      }
      const dispatches: StepDispatch[] = [];
      const stepRecords: StepRecord[] = [];
      const pushStep = (kind: StepDispatch["kind"], workgroups: number, record: StepRecord) => {
        dispatches.push({ kind, stepSlot: stepRecords.length, workgroups });
        stepRecords.push(record);
      };

      for (let b = 0; b < batches.length; b++) {
        const spec = batches[b] as SortBatchSpec;
        const plan = planned[b] as PlannedSortBatch;
        const o = b * BATCH_DESC_WORDS;
        const initBlocks = Math.ceil(plan.paddedN / SORT_LOCAL_BLOCK);
        pushStep("init", initBlocks, {
          sortOffset: plan.sortOffset,
          paddedN: plan.paddedN,
          kOrMode: SORT_MODE_INDEX[spec.sortMode],
          j: 0,
          emitterListOffset: descData[o + 0] as number,
          emitterCount: spec.emitters.length,
          prefixOffset: descData[o + 7] as number,
        });

        if (plan.paddedN > SORT_LOCAL_BLOCK) {
          const halfThreads = plan.paddedN >> 1;
          const globalWgs = Math.ceil(halfThreads / SORT_WORKGROUP_SIZE);
          const mergeBlocks = plan.paddedN / SORT_LOCAL_BLOCK;
          for (let k = SORT_LOCAL_BLOCK * 2; k <= plan.paddedN; k <<= 1) {
            for (let j = k >> 1; j >= SORT_LOCAL_BLOCK; j >>= 1) {
              pushStep("global", globalWgs, {
                sortOffset: plan.sortOffset,
                paddedN: plan.paddedN,
                kOrMode: k,
                j,
                emitterListOffset: 0,
                emitterCount: 0,
                prefixOffset: 0,
              });
            }
            pushStep("localMerge", mergeBlocks, {
              sortOffset: plan.sortOffset,
              paddedN: plan.paddedN,
              kOrMode: k,
              j: 0,
              emitterListOffset: 0,
              emitterCount: 0,
              prefixOffset: 0,
            });
          }
        }
      }

      const viewData = new ArrayBuffer(SORT_VIEW_BYTES);
      const viewF32 = new Float32Array(viewData);
      const viewU32 = new Uint32Array(viewData);
      viewF32[0] = camera.cameraPos[0];
      viewF32[1] = camera.cameraPos[1];
      viewF32[2] = camera.cameraPos[2];
      viewF32[3] = camera.isOrtho ? 1 : 0;
      viewF32[4] = camera.cameraForward[0];
      viewF32[5] = camera.cameraForward[1];
      viewF32[6] = camera.cameraForward[2];
      viewF32[7] = 0;
      viewU32[8] = batches.length >>> 0;

      const stepData = new Uint32Array((stepRecords.length * SORT_STEP_STRIDE) / 4);
      for (let i = 0; i < stepRecords.length; i++) {
        const w = (i * SORT_STEP_STRIDE) / 4;
        const r = stepRecords[i] as StepRecord;
        stepData[w + 0] = r.sortOffset >>> 0;
        stepData[w + 1] = r.paddedN >>> 0;
        stepData[w + 2] = r.kOrMode >>> 0;
        stepData[w + 3] = r.j >>> 0;
        stepData[w + 4] = r.emitterListOffset >>> 0;
        stepData[w + 5] = r.emitterCount >>> 0;
        stepData[w + 6] = r.prefixOffset >>> 0;
        stepData[w + 7] = 0;
      }

      const sortViewBuf = graph.createBuffer(`${passName}.view`, { size: SORT_VIEW_BYTES });
      const batchDescsBuf = graph.createBuffer(`${passName}.descs`, { size: descData.byteLength });
      const batchRuntimeBuf = graph.createBuffer(`${passName}.runtime`, {
        size: runtimeInitData.byteLength,
      });
      const stepBuf = graph.createBuffer(`${passName}.steps`, { size: stepData.byteLength });
      const sortEntriesBuf = graph.createBuffer(`${passName}.entries`, {
        size: totalPaddedN * SORT_ENTRY_BYTES,
      });
      const sortIndirectBuf = graph.createBuffer(`${passName}.indirect`, {
        size: batches.length * INDIRECT_WORDS * 4,
      });

      graph.copyPass(
        `${passName}.upload`,
        {
          writes: [
            [sortViewBuf, "copy-dst"],
            [batchDescsBuf, "copy-dst"],
            [batchRuntimeBuf, "copy-dst"],
            [stepBuf, "copy-dst"],
          ],
        },
        (_, resources) => {
          device.queue.writeBuffer(resources.buffer(sortViewBuf), 0, viewData);
          device.queue.writeBuffer(resources.buffer(batchDescsBuf), 0, descData);
          device.queue.writeBuffer(resources.buffer(batchRuntimeBuf), 0, runtimeInitData);
          device.queue.writeBuffer(resources.buffer(stepBuf), 0, stepData);
        },
      );

      const reads: Access[] = [
        [sortViewBuf, "uniform"],
        [batchDescsBuf, "storage"],
        [stepBuf, "uniform"],
        [handles.particles, "storage"],
        [handles.lists, "storage"],
        [handles.configs, "storage"],
        [handles.counters, "storage"],
      ];
      const writes: Access[] = [
        [batchRuntimeBuf, "storage"],
        [sortEntriesBuf, "storage"],
        [sortIndirectBuf, "storage"],
      ];

      graph.computePass(
        passName,
        { reads, writes },
        (pass: GPUComputePassEncoder, resources: PassResources) => {
          const pPrep = pipePrepare.pipeline;
          const pInit = pipeInit.pipeline;
          const pGlob = pipeGlobal.pipeline;
          const pMerge = pipeLocalMerge.pipeline;
          if (!pPrep || !pInit || !pGlob || !pMerge) return;

          const vBuf = resources.buffer(sortViewBuf);
          const dBuf = resources.buffer(batchDescsBuf);
          const rBuf = resources.buffer(batchRuntimeBuf);
          const sBuf = resources.buffer(stepBuf);
          const eBuf = resources.buffer(sortEntriesBuf);
          const indBuf = resources.buffer(sortIndirectBuf);

          const prepareBg0 = device.createBindGroup({
            label: "icicle.particles.sort.prepare.bg0",
            layout: prepareGroup0Layout,
            entries: [
              { binding: 0, resource: { buffer: vBuf } },
              { binding: 1, resource: { buffer: resources.buffer(handles.counters) } },
              { binding: 2, resource: { buffer: dBuf } },
              { binding: 3, resource: { buffer: rBuf } },
              { binding: 4, resource: { buffer: indBuf } },
            ],
          });
          const initBg0 = device.createBindGroup({
            label: "icicle.particles.sort.init.bg0",
            layout: initGroup0Layout,
            entries: [
              { binding: 0, resource: { buffer: vBuf } },
              { binding: 1, resource: { buffer: resources.buffer(handles.particles) } },
              { binding: 2, resource: { buffer: resources.buffer(handles.lists) } },
              { binding: 3, resource: { buffer: resources.buffer(handles.configs) } },
              { binding: 4, resource: { buffer: resources.buffer(handles.counters) } },
              { binding: 5, resource: { buffer: rBuf } },
              { binding: 6, resource: { buffer: eBuf } },
            ],
          });
          const mergeBg0 = device.createBindGroup({
            label: "icicle.particles.sort.merge.bg0",
            layout: mergeGroup0Layout,
            entries: [{ binding: 0, resource: { buffer: eBuf } }],
          });
          const stepBg1 = device.createBindGroup({
            label: "icicle.particles.sort.step.bg1",
            layout: stepGroup1Layout,
            entries: [{ binding: 0, resource: { buffer: sBuf, offset: 0, size: 32 } }],
          });

          // Pass 1: compute per-batch prefix sums and indirect draw args on GPU.
          pass.setPipeline(pPrep);
          pass.setBindGroup(0, prepareBg0);
          pass.dispatchWorkgroups(Math.ceil(batches.length / 64));

          // Pass 2: run local init + optional global/local merge bitonic dispatches.
          let currentKind: Optional<StepDispatch["kind"]>;
          for (const d of dispatches) {
            if (d.kind !== currentKind) {
              if (d.kind === "init") {
                pass.setPipeline(pInit);
                pass.setBindGroup(0, initBg0);
              } else if (d.kind === "global") {
                pass.setPipeline(pGlob);
                pass.setBindGroup(0, mergeBg0);
              } else {
                pass.setPipeline(pMerge);
                pass.setBindGroup(0, mergeBg0);
              }
              currentKind = d.kind;
            }
            pass.setBindGroup(1, stepBg1, [d.stepSlot * SORT_STEP_STRIDE]);
            pass.dispatchWorkgroups(d.workgroups);
          }
        },
      );

      return {
        sortEntries: sortEntriesBuf,
        sortIndirect: sortIndirectBuf,
        batches: planned,
      };
    },
    async ready() {
      await session.pipelines.ready();
      for (const p of allPipelines) {
        if (p.status === "failed") {
          const msg = p.diagnostics.map((d) => d.message).join("\n");
          throw new Error(`Particle sort pipeline failed: ${msg}`);
        }
      }
    },
    destroy() {
      dummySortEntries.destroy();
    },
  };
}
