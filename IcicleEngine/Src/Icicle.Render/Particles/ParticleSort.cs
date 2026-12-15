using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Shaders;

namespace Icicle.Render.Particles;

public readonly record struct SortEmitterRef(int EmitterSlot, int Capacity);

public sealed record SortBatchSpec(
    IReadOnlyList<SortEmitterRef> Emitters,
    string SortMode,
    int VertexCount,
    int ClusterCount);

public sealed record PlannedSortBatch(
    int BatchIndex,
    int SortOffset,
    int PaddedN,
    ulong IndirectByteOffset,
    int[] Emitters);

public readonly record struct SortCamera(
    (float X, float Y, float Z) CameraPos,
    (float X, float Y, float Z) CameraForward,
    bool IsOrtho);

public readonly record struct SortGraphHandles(
    GraphBuffer Particles,
    GraphBuffer Lists,
    GraphBuffer Configs,
    GraphBuffer Counters);

public sealed record SortEncodeResult(
    GraphBuffer SortEntries,
    GraphBuffer SortIndirect,
    IReadOnlyList<PlannedSortBatch> Batches);

/// <summary>Deterministic GPU compute bitonic sorter for per-view back-to-front or age particle ordering.</summary>
public sealed class ParticleBitonicSorter : IDisposable
{
    public const int SortEntryBytes = 16;
    private const int SortWorkgroupSize = 256;
    private const int SortLocalBlock = 512;
    private const int SortStepStride = ParticleSimulator.EmitterDispatchStride;
    private const int SortViewBytes = 48;
    private const int BatchDescWords = 8;
    private const int IndirectWords = 4;
    private const uint MaxGridX = 32768;

    private const string SortCommonWesl = """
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
          return min(0xffffffffu - float_to_ordered_u32(v), 0xfffffffeu);
        }

        // Only the first nextPow2(alive) entries (at least one 512 block) hold live keys; past that every
        // entry is a sentinel already in order, so the steps beyond it are skipped.
        fn sort_active_n(padded_n: u32, alive: u32) -> u32 {
          var n = 512u;
          while (n < alive && n < padded_n) { n <<= 1u; }
          return min(n, padded_n);
        }

        fn sort_block(wg_id: vec3u, num_wg: vec3u) -> u32 {
          return wg_id.x + wg_id.y * num_wg.x;
        }

        fn sort_less(ka: u32, ea: u32, sa: u32, kb: u32, eb: u32, sb: u32) -> bool {
          if (ka != kb) { return ka < kb; }
          if (ea != eb) { return ea < eb; }
          return sa < sb;
        }
        """;

    private const string PrepareBatchesWesl = """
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
        """;

    private const string InitLocalWesl = """
        import icicle_particles_common::{
          Particle, SortEntry, EmitterCountersRead, EmitterGpuConfig,
          PARTICLE_FLAG_LOCAL_SPACE, transform_point
        };
        import icicle_particles_sort::{
          SortViewUniform, SortStepUniform, float_to_desc_key, sort_less, sort_active_n, sort_block
        };

        @group(0) @binding(0) var<uniform> sort_view: SortViewUniform;
        @group(0) @binding(1) var<storage, read> particles: array<Particle>;
        @group(0) @binding(2) var<storage, read> lists: array<u32>;
        @group(0) @binding(3) var<storage, read> configs: array<EmitterGpuConfig>;
        @group(0) @binding(4) var<storage, read> counters: array<EmitterCountersRead>;
        @group(0) @binding(5) var<storage, read> batch_runtime: array<u32>;
        @group(0) @binding(6) var<storage, read_write> sort_entries: array<SortEntry>;

        @group(1) @binding(0) var<uniform> step: SortStepUniform;

        var<workgroup> s_keys: array<u32, 512>;
        var<workgroup> s_slots: array<u32, 512>;
        var<workgroup> s_emitters: array<u32, 512>;

        fn compute_sort_key(cfg: EmitterGpuConfig, p: Particle, sort_mode: u32) -> u32 {
          if (sort_mode == 2u) {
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

        @compute @workgroup_size(256)
        fn bitonic_init_local(
          @builtin(workgroup_id) wg_id: vec3u,
          @builtin(num_workgroups) num_wg: vec3u,
          @builtin(local_invocation_id) lid: vec3u,
        ) {
          let tid = lid.x;
          let sort_offset = step.sort_offset;
          let padded_n = step.padded_n;
          let sort_mode = step.k_or_mode;
          let emitter_list_offset = step.emitter_list_offset;
          let emitter_count = step.emitter_count;
          let prefix_offset = step.prefix_offset;

          let block_base = sort_block(wg_id, num_wg) * 512u;
          let total_alive = batch_runtime[prefix_offset + emitter_count];
          if (block_base >= sort_active_n(padded_n, total_alive)) { return; }

          for (var half = 0u; half < 2u; half++) {
            let local_i = tid + half * 256u;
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

          for (var k = 2u; k <= 512u; k <<= 1u) {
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
            let local_i = tid + half * 256u;
            let g = block_base + local_i;
            if (g < padded_n) {
              sort_entries[sort_offset + g] = SortEntry(s_keys[local_i], s_slots[local_i], s_emitters[local_i], 0u);
            }
          }
        }
        """;

    private const string MergeWesl = """
        import icicle_particles_common::{SortEntry};
        import icicle_particles_sort::{SortStepUniform, sort_less, sort_active_n, sort_block};

        @group(0) @binding(0) var<storage, read_write> sort_entries: array<SortEntry>;
        @group(0) @binding(1) var<storage, read> batch_runtime: array<u32>;
        @group(1) @binding(0) var<uniform> step: SortStepUniform;

        var<workgroup> s_keys: array<u32, 512>;
        var<workgroup> s_slots: array<u32, 512>;
        var<workgroup> s_emitters: array<u32, 512>;

        @compute @workgroup_size(256)
        fn bitonic_global_step(
          @builtin(workgroup_id) wg_id: vec3u,
          @builtin(num_workgroups) num_wg: vec3u,
          @builtin(local_invocation_id) lid: vec3u,
        ) {
          let sort_offset = step.sort_offset;
          let padded_n = step.padded_n;
          let k = step.k_or_mode;
          let j = step.j;
          let active_n = sort_active_n(padded_n, batch_runtime[step.prefix_offset + step.emitter_count]);

          let t = sort_block(wg_id, num_wg) * 256u + lid.x;
          if (k > active_n || t >= (padded_n >> 1u)) { return; }
          let low_mask = j - 1u;
          let i = ((t & ~low_mask) << 1u) | (t & low_mask);
          let ixj = i | j;
          if (ixj >= active_n) { return; }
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

        @compute @workgroup_size(256)
        fn bitonic_local_merge(
          @builtin(workgroup_id) wg_id: vec3u,
          @builtin(num_workgroups) num_wg: vec3u,
          @builtin(local_invocation_id) lid: vec3u,
        ) {
          let tid = lid.x;
          let sort_offset = step.sort_offset;
          let padded_n = step.padded_n;
          let k = step.k_or_mode;
          let block_base = sort_block(wg_id, num_wg) * 512u;
          let active_n = sort_active_n(padded_n, batch_runtime[step.prefix_offset + step.emitter_count]);
          if (k > active_n || block_base >= active_n) { return; }
          let asc = (block_base & k) == 0u;

          for (var half = 0u; half < 2u; half++) {
            let local_i = tid + half * 256u;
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

          for (var j = 256u; j >= 1u; j >>= 1u) {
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
            let local_i = tid + half * 256u;
            let g = block_base + local_i;
            if (g < padded_n) {
              sort_entries[sort_offset + g] = SortEntry(s_keys[local_i], s_slots[local_i], s_emitters[local_i], 0u);
            }
          }
        }
        """;

    public static readonly ShaderLibrary Library = new(
        "icicle_particles_sort",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = SortCommonWesl,
            ["./prepare.wesl"] = PrepareBatchesWesl,
            ["./init.wesl"] = InitLocalWesl,
            ["./merge.wesl"] = MergeWesl,
        });

    internal enum StepKind { Init, Global, LocalMerge }

    internal readonly record struct StepDispatch(StepKind Kind, int StepSlot, uint X, uint Y);

    internal sealed record SortPlan(
        List<PlannedSortBatch> Batches,
        uint[] DescData,
        uint[] RuntimeInit,
        uint[] StepData,
        List<StepDispatch> Dispatches,
        int TotalPaddedN);

    private readonly record struct StepRecord(
        int SortOffset,
        int PaddedN,
        int KOrMode,
        int J,
        int EmitterListOffset,
        int EmitterCount,
        int PrefixOffset);

    private readonly GpuSession _session;
    private readonly IGpuBindGroupLayout _prepareGroup0Layout;
    private readonly IGpuBindGroupLayout _initGroup0Layout;
    private readonly IGpuBindGroupLayout _mergeGroup0Layout;
    private readonly IGpuBindGroupLayout _stepGroup1Layout;
    private readonly IGpuPipelineLayout[] _pipeLayouts;
    private readonly CachedPipeline<IGpuComputePipeline> _pipePrepare;
    private readonly CachedPipeline<IGpuComputePipeline> _pipeInit;
    private readonly CachedPipeline<IGpuComputePipeline> _pipeGlobal;
    private readonly CachedPipeline<IGpuComputePipeline> _pipeLocalMerge;
    private readonly CachedPipeline<IGpuComputePipeline>[] _allPipelines;

    public IGpuBuffer DummySortEntries { get; }

    public ParticleBitonicSorter(GpuSession session)
    {
        _session = session;
        var device = session.Device;
        var tier = session.Tier;

        var libs = new ShaderLibraries();
        libs.Add(ParticleSimulator.CommonLibrary);
        libs.Add(Library);
        ShaderSource Link(string root) => libs.Link(root, tier, device.Features);

        DummySortEntries = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.particles.dummySortEntries",
            Size = SortEntryBytes,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
        });
        ReadOnlySpan<uint> sentinel = [0xffffffffu, 0u, 0u, 0u];
        device.Queue.WriteBuffer(DummySortEntries, 0, MemoryMarshal.AsBytes(sentinel));

        _prepareGroup0Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.sort.prepare.g0",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 2, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 3, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
                new() { Binding = 4, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
            ],
        });
        _initGroup0Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.sort.init.g0",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 2, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 3, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 4, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 5, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 6, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
            ],
        });
        _mergeGroup0Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.sort.merge.g0",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
            ],
        });
        _stepGroup1Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.sort.step.g1",
            Entries = [new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform, HasDynamicOffset = true } }],
        });

        var prepareLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.particles.sort.prepareLayout",
            BindGroupLayouts = [_prepareGroup0Layout],
        });
        var initLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.particles.sort.initLayout",
            BindGroupLayouts = [_initGroup0Layout, _stepGroup1Layout],
        });
        var mergeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.particles.sort.mergeLayout",
            BindGroupLayouts = [_mergeGroup0Layout, _stepGroup1Layout],
        });
        _pipeLayouts = [prepareLayout, initLayout, mergeLayout];

        _pipePrepare = session.Pipelines.Compute(
            $"icicle.particles.sort.prepare/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sort::prepare"), new ComputePipelineState { Layout = prepareLayout, Compute = new ComputeStageState { EntryPoint = "prepare_batches" } }));
        _pipeInit = session.Pipelines.Compute(
            $"icicle.particles.sort.init/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sort::init"), new ComputePipelineState { Layout = initLayout, Compute = new ComputeStageState { EntryPoint = "bitonic_init_local" } }));
        _pipeGlobal = session.Pipelines.Compute(
            $"icicle.particles.sort.global/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sort::merge"), new ComputePipelineState { Layout = mergeLayout, Compute = new ComputeStageState { EntryPoint = "bitonic_global_step" } }));
        _pipeLocalMerge = session.Pipelines.Compute(
            $"icicle.particles.sort.localMerge/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sort::merge"), new ComputePipelineState { Layout = mergeLayout, Compute = new ComputeStageState { EntryPoint = "bitonic_local_merge" } }));
        _allPipelines = [_pipePrepare, _pipeInit, _pipeGlobal, _pipeLocalMerge];
    }

    private static int NextPow2(int n)
    {
        var p = 2;
        while (p < n) p <<= 1;
        return p;
    }

    private static uint SortModeIndex(string mode) => mode == "byAge" ? 2u : 1u;

    internal static SortPlan Plan(IReadOnlyList<SortBatchSpec> batches)
    {
        var planned = new List<PlannedSortBatch>(batches.Count);
        var descData = new uint[batches.Count * BatchDescWords];
        var emitterIds = new List<uint>();
        var prefixOffsets = new int[batches.Count];

        var totalPaddedN = 0;
        var totalPrefixWords = 0;
        for (var b = 0; b < batches.Count; b++)
        {
            var spec = batches[b];
            var emitterListOffset = emitterIds.Count;
            var capSum = 0;
            var slots = new int[spec.Emitters.Count];
            for (var i = 0; i < spec.Emitters.Count; i++)
            {
                var em = spec.Emitters[i];
                emitterIds.Add((uint)em.EmitterSlot);
                slots[i] = em.EmitterSlot;
                capSum += Math.Max(1, em.Capacity);
            }
            var paddedN = NextPow2(Math.Max(2, capSum));
            var sortOffset = totalPaddedN;
            totalPaddedN += paddedN;
            prefixOffsets[b] = totalPrefixWords;
            totalPrefixWords += spec.Emitters.Count + 1;

            planned.Add(new PlannedSortBatch(b, sortOffset, paddedN, (ulong)(b * IndirectWords * 4), slots));
            var o = b * BatchDescWords;
            descData[o + 0] = (uint)emitterListOffset;
            descData[o + 1] = (uint)spec.Emitters.Count;
            descData[o + 2] = (uint)sortOffset;
            descData[o + 3] = (uint)paddedN;
            descData[o + 4] = SortModeIndex(spec.SortMode);
            descData[o + 5] = (uint)spec.VertexCount;
            descData[o + 6] = (uint)Math.Max(1, spec.ClusterCount);
            descData[o + 7] = 0u;
        }

        var prefixBase = emitterIds.Count;
        for (var b = 0; b < batches.Count; b++)
            descData[b * BatchDescWords + 7] = (uint)(prefixBase + prefixOffsets[b]);

        var runtimeWords = Math.Max(4, prefixBase + totalPrefixWords);
        var runtimeInit = new uint[runtimeWords];
        for (var i = 0; i < emitterIds.Count; i++) runtimeInit[i] = emitterIds[i];

        var dispatches = new List<StepDispatch>();
        var stepRecords = new List<StepRecord>();
        void PushStep(StepKind kind, uint workgroups, StepRecord rec)
        {
            // Fold into 2-D to stay under the 65535 workgroups-per-dimension limit; shaders linearize it back.
            var x = Math.Min(workgroups, MaxGridX);
            dispatches.Add(new StepDispatch(kind, stepRecords.Count, x, (workgroups + x - 1) / x));
            stepRecords.Add(rec);
        }

        for (var b = 0; b < batches.Count; b++)
        {
            var spec = batches[b];
            var plan = planned[b];
            var o = b * BatchDescWords;
            var initBlocks = (uint)((plan.PaddedN + SortLocalBlock - 1) / SortLocalBlock);
            PushStep(StepKind.Init, initBlocks, new StepRecord(
                plan.SortOffset,
                plan.PaddedN,
                (int)SortModeIndex(spec.SortMode),
                0,
                (int)descData[o + 0],
                spec.Emitters.Count,
                (int)descData[o + 7]));

            if (plan.PaddedN > SortLocalBlock)
            {
                var halfThreads = plan.PaddedN >> 1;
                var globalWgs = (uint)((halfThreads + SortWorkgroupSize - 1) / SortWorkgroupSize);
                var mergeBlocks = (uint)(plan.PaddedN / SortLocalBlock);
                for (var k = SortLocalBlock * 2; k <= plan.PaddedN; k <<= 1)
                {
                    for (var j = k >> 1; j >= SortLocalBlock; j >>= 1)
                        PushStep(StepKind.Global, globalWgs, new StepRecord(plan.SortOffset, plan.PaddedN, k, j, 0, spec.Emitters.Count, (int)descData[o + 7]));
                    PushStep(StepKind.LocalMerge, mergeBlocks, new StepRecord(plan.SortOffset, plan.PaddedN, k, 0, 0, spec.Emitters.Count, (int)descData[o + 7]));
                }
            }
        }

        var stepData = new uint[stepRecords.Count * (SortStepStride / 4)];
        for (var i = 0; i < stepRecords.Count; i++)
        {
            var w = i * (SortStepStride / 4);
            var r = stepRecords[i];
            stepData[w + 0] = (uint)r.SortOffset;
            stepData[w + 1] = (uint)r.PaddedN;
            stepData[w + 2] = (uint)r.KOrMode;
            stepData[w + 3] = (uint)r.J;
            stepData[w + 4] = (uint)r.EmitterListOffset;
            stepData[w + 5] = (uint)r.EmitterCount;
            stepData[w + 6] = (uint)r.PrefixOffset;
            stepData[w + 7] = 0u;
        }

        return new SortPlan(planned, descData, runtimeInit, stepData, dispatches, totalPaddedN);
    }

    public SortEncodeResult? Encode(
        IGraphBuilder graph,
        string passName,
        IReadOnlyList<SortBatchSpec> batches,
        in SortCamera camera,
        in SortGraphHandles handles)
    {
        if (batches.Count == 0) return null;

        var plan = Plan(batches);
        var dispatches = plan.Dispatches;
        var viewBytes = new byte[SortViewBytes];
        var viewF32 = MemoryMarshal.Cast<byte, float>(viewBytes);
        var viewU32 = MemoryMarshal.Cast<byte, uint>(viewBytes);
        viewF32[0] = camera.CameraPos.X;
        viewF32[1] = camera.CameraPos.Y;
        viewF32[2] = camera.CameraPos.Z;
        viewF32[3] = camera.IsOrtho ? 1f : 0f;
        viewF32[4] = camera.CameraForward.X;
        viewF32[5] = camera.CameraForward.Y;
        viewF32[6] = camera.CameraForward.Z;
        viewF32[7] = 0f;
        viewU32[8] = (uint)batches.Count;


        var sortViewBuf = graph.UploadBuffer($"{passName}.view", viewBytes);
        var batchDescsBuf = graph.UploadBuffer($"{passName}.descs", plan.DescData.AsSpan());
        var batchRuntimeBuf = graph.UploadBuffer($"{passName}.runtime", plan.RuntimeInit.AsSpan());
        var stepBuf = graph.UploadBuffer($"{passName}.steps", plan.StepData.AsSpan());
        var sortEntriesBuf = graph.CreateBuffer($"{passName}.entries", new GraphBufferDescriptor { Size = (ulong)plan.TotalPaddedN * SortEntryBytes });
        var sortIndirectBuf = graph.CreateBuffer($"{passName}.indirect", new GraphBufferDescriptor { Size = (ulong)(batches.Count * IndirectWords * 4) });

        var hParticles = handles.Particles;
        var hLists = handles.Lists;
        var hConfigs = handles.Configs;
        var hCounters = handles.Counters;
        var batchCount = batches.Count;
        var device = _session.Device;

        graph.ComputePass(
            passName,
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(sortViewBuf, GraphBufferUsage.Uniform),
                    GraphAccess.Read(batchDescsBuf, GraphBufferUsage.Storage),
                    GraphAccess.Read(stepBuf, GraphBufferUsage.Uniform),
                    GraphAccess.Read(hParticles, GraphBufferUsage.Storage),
                    GraphAccess.Read(hLists, GraphBufferUsage.Storage),
                    GraphAccess.Read(hConfigs, GraphBufferUsage.Storage),
                    GraphAccess.Read(hCounters, GraphBufferUsage.Storage),
                ],
                Writes =
                [
                    GraphAccess.Write(batchRuntimeBuf, GraphBufferUsage.Storage),
                    GraphAccess.Write(sortEntriesBuf, GraphBufferUsage.Storage),
                    GraphAccess.Write(sortIndirectBuf, GraphBufferUsage.Storage),
                ],
            },
            (pass, res) =>
            {
                var pPrep = _pipePrepare.Pipeline;
                var pInit = _pipeInit.Pipeline;
                var pGlob = _pipeGlobal.Pipeline;
                var pMerge = _pipeLocalMerge.Pipeline;
                if (pPrep is null || pInit is null || pGlob is null || pMerge is null) return;

                var vBuf = res.Buffer(sortViewBuf);
                var dBuf = res.Buffer(batchDescsBuf);
                var rBuf = res.Buffer(batchRuntimeBuf);
                var sBuf = res.Buffer(stepBuf);
                var eBuf = res.Buffer(sortEntriesBuf);
                var indBuf = res.Buffer(sortIndirectBuf);

                using var prepareBg0 = device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.particles.sort.prepare.bg0",
                    Layout = _prepareGroup0Layout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, vBuf),
                        GpuBindGroupEntry.FromBuffer(1, res.Buffer(hCounters)),
                        GpuBindGroupEntry.FromBuffer(2, dBuf),
                        GpuBindGroupEntry.FromBuffer(3, rBuf),
                        GpuBindGroupEntry.FromBuffer(4, indBuf),
                    ],
                });
                using var initBg0 = device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.particles.sort.init.bg0",
                    Layout = _initGroup0Layout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, vBuf),
                        GpuBindGroupEntry.FromBuffer(1, res.Buffer(hParticles)),
                        GpuBindGroupEntry.FromBuffer(2, res.Buffer(hLists)),
                        GpuBindGroupEntry.FromBuffer(3, res.Buffer(hConfigs)),
                        GpuBindGroupEntry.FromBuffer(4, res.Buffer(hCounters)),
                        GpuBindGroupEntry.FromBuffer(5, rBuf),
                        GpuBindGroupEntry.FromBuffer(6, eBuf),
                    ],
                });
                using var mergeBg0 = device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.particles.sort.merge.bg0",
                    Layout = _mergeGroup0Layout,
                    Entries = [GpuBindGroupEntry.FromBuffer(0, eBuf), GpuBindGroupEntry.FromBuffer(1, rBuf)],
                });
                using var stepBg1 = device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.particles.sort.step.bg1",
                    Layout = _stepGroup1Layout,
                    Entries = [GpuBindGroupEntry.FromBuffer(0, sBuf, 0, 32)],
                });

                pass.SetPipeline(pPrep);
                pass.SetBindGroup(0, prepareBg0);
                pass.DispatchWorkgroups((uint)((batchCount + 63) / 64));

                StepKind? currentKind = null;
                Span<uint> dyn = stackalloc uint[1];
                foreach (var d in dispatches)
                {
                    if (d.Kind != currentKind)
                    {
                        if (d.Kind == StepKind.Init)
                        {
                            pass.SetPipeline(pInit);
                            pass.SetBindGroup(0, initBg0);
                        }
                        else if (d.Kind == StepKind.Global)
                        {
                            pass.SetPipeline(pGlob);
                            pass.SetBindGroup(0, mergeBg0);
                        }
                        else
                        {
                            pass.SetPipeline(pMerge);
                            pass.SetBindGroup(0, mergeBg0);
                        }
                        currentKind = d.Kind;
                    }
                    dyn[0] = (uint)(d.StepSlot * SortStepStride);
                    pass.SetBindGroup(1, stepBg1, dyn);
                    pass.DispatchWorkgroups(d.X, d.Y);
                }
            });

        return new SortEncodeResult(sortEntriesBuf, sortIndirectBuf, plan.Batches);
    }

    public async Task ReadyAsync()
    {
        await _session.Pipelines.ReadyAsync().ConfigureAwait(false);
        foreach (var p in _allPipelines)
        {
            if (p.Status == PipelineStatus.Failed)
            {
                var msg = string.Join("\n", p.Diagnostics.Select(static d => d.Message));
                throw new InvalidOperationException($"Particle sort pipeline failed: {msg}");
            }
        }
    }

    public void Dispose()
    {
        DummySortEntries.Destroy();
        DummySortEntries.Dispose();
        _prepareGroup0Layout.Dispose();
        _initGroup0Layout.Dispose();
        _mergeGroup0Layout.Dispose();
        _stepGroup1Layout.Dispose();
        foreach (var layout in _pipeLayouts) layout.Dispose();
    }
}
