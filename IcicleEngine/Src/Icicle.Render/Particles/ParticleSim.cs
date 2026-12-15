using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;

namespace Icicle.Render.Particles;

/// <summary>Handle identifying one allocated GPU emitter slot in the particle arena.</summary>
public readonly record struct ParticleEmitterHandle(int EmitterSlot, int ParticleBase, int Capacity);

public readonly record struct ParticleSubEmitterLink(ParticleEmitterHandle ChildHandle, string Trigger, int Count);

public sealed record ParticleEmitterFrameParams
{
    public required VfxEmitter Emitter { get; init; }
    public required float[] World { get; init; }
    public uint Seed { get; init; }
    public int SpawnCount { get; init; }
    public int SpawnSeqBase { get; init; }
    public uint StepCount { get; init; }
    public float Dt { get; init; }
    public float Elapsed { get; init; }
    public uint TextureHandle { get; init; }
    public int DrawVertexCount { get; init; } = 6;
    public int ClusterCount { get; init; } = 1;
    public IReadOnlyList<ParticleSubEmitterLink>? Children { get; init; }
    public bool Reset { get; init; }
}

public readonly record struct ParticleForceFieldInput(
    string Kind,
    string Shape,
    (float X, float Y, float Z) Position,
    (float X, float Y, float Z) Direction,
    (float X, float Y, float Z) HalfExtents,
    float Strength,
    float Radius,
    float Falloff,
    float Frequency);

public readonly record struct ParticleCounterSnapshot(
    uint Alive,
    uint DeadTop,
    uint PingPong,
    uint DrawVertexCount,
    uint DrawInstanceCount,
    uint EventCount);

public readonly record struct ReadbackParticle(
    float X,
    float Y,
    float Z,
    float Age,
    float Vx,
    float Vy,
    float Vz,
    float Lifetime,
    float R,
    float G,
    float B,
    float A,
    float Size,
    float Rotation,
    float AngularVelocity,
    uint SeedRibbon);

public record DepthHistoryTarget(string ViewId, int Width, int Height);

public sealed record DepthHistoryCamera(
    string ViewId,
    int Width,
    int Height,
    float[] ClipFromWorld,
    float[] WorldFromClip,
    (float X, float Y, float Z) CameraPos,
    (float X, float Y, float Z) CameraForward,
    bool IsOrtho) : DepthHistoryTarget(ViewId, Width, Height);

public sealed record ParticleSimulatorOptions
{
    public required GpuSession Session { get; init; }
    public int InitialParticleCapacity { get; init; } = 4096;
    public int InitialEmitters { get; init; } = 32;
    public ulong? Budget { get; init; }
}

/// <summary>GPU compute particle simulation arena and <c>icicle.particles.simulate</c> frame feature.</summary>
public sealed class ParticleSimulator : IDisposable
{
    private const int ParticleBytes = 64;
    private const int EmitterCounterBytes = 64;
    public const int EmitterIndirectBytes = 64;
    public const int EmitterConfigBytes = 656;
    private const int ForceFieldBytes = 64;
    private const int SubEmitterEventBytes = 48;
    public const int MaxForceFields = 64;
    private const int EventsPerEmitter = 256;
    public const int EmitterDispatchStride = 256;
    private const int WorkgroupSize = 64;
    private const int DepthColUniformBytes = 176;

    private const uint FlagLocalSpace = 1u << 0;
    private const uint FlagAlignToVelocity = 1u << 1;
    private const uint FlagKillOnHit = 1u << 2;
    private const uint FlagInheritColor = 1u << 3;
    private const uint FlagIsRibbon = 1u << 4;
    private const uint FlagHasColorB = 1u << 5;

    private const string ParticleCommonWesl = """
        const PARTICLE_FLAG_LOCAL_SPACE = 1u;
        const PARTICLE_FLAG_ALIGN_TO_VELOCITY = 2u;
        const PARTICLE_FLAG_KILL_ON_HIT = 4u;
        const PARTICLE_FLAG_INHERIT_COLOR = 8u;
        const PARTICLE_FLAG_IS_RIBBON = 16u;
        const PARTICLE_FLAG_HAS_COLOR_B = 32u;

        struct Particle {
          pos_age: vec4f,
          vel_life: vec4f,
          color: vec4f,
          size: f32,
          rotation: f32,
          angular_vel: f32,
          seed_ribbon: u32,
        }

        struct SortEntry {
          key: u32,
          slot: u32,
          emitter: u32,
          pad: u32,
        }

        struct EmitterCounters {
          alive_in: u32,
          ping_pong: u32,
          actual_spawn: u32,
          write_start: u32,
          alive_out: atomic<u32>,
          dead_top: atomic<u32>,
          event_count: atomic<u32>,
          ring_head: u32,
          pad0: u32,
          pad1: u32,
          pad2: u32,
          pad3: u32,
          pad4: u32,
          pad5: u32,
          pad6: u32,
          pad7: u32,
        }

        struct EmitterCountersRead {
          alive_in: u32,
          ping_pong: u32,
          actual_spawn: u32,
          write_start: u32,
          alive_out: u32,
          dead_top: u32,
          event_count: u32,
          ring_head: u32,
          pad0: u32,
          pad1: u32,
          pad2: u32,
          pad3: u32,
          pad4: u32,
          pad5: u32,
          pad6: u32,
          pad7: u32,
        }

        struct EmitterIndirectArgs {
          sim_x: u32,
          sim_y: u32,
          sim_z: u32,
          pad_sim: u32,
          draw_vertex_count: u32,
          draw_instance_count: u32,
          draw_first_vertex: u32,
          draw_first_instance: u32,
          spawn_x: u32,
          spawn_y: u32,
          spawn_z: u32,
          pad_spawn: u32,
          pad0: u32,
          pad1: u32,
          pad2: u32,
          pad3: u32,
        }

        struct SubEmitterEvent {
          pos_seed: vec4f,
          vel_type: vec4f,
          color: vec4f,
        }

        struct ForceFieldGpu {
          pos_strength: vec4f,
          dir_radius: vec4f,
          extents_falloff: vec4f,
          field_params: vec4f,
        }

        struct EmitterGpuConfig {
          world0: vec4f,
          world1: vec4f,
          world2: vec4f,
          pool: vec4u,
          spawn_u: vec4u,
          child_slots: vec4u,
          child_meta: vec4u,
          render_u: vec4u,
          shape_meta: vec4u,
          shape_params: vec4f,
          shape_extents: vec4f,
          shape_offset: vec4f,
          init_life_speed: vec4f,
          init_size_rot: vec4f,
          init_ang_fb: vec4f,
          init_vel_bias: vec4f,
          init_color_a: vec4f,
          init_color_b: vec4f,
          gravity_turb: vec4f,
          turb_fb: vec4f,
          local_force_pos: vec4f,
          local_force_axis: vec4f,
          collision_plane: vec4f,
          collision_params: vec4f,
          render_params: vec4f,
          size_curve: array<vec4f, 4>,
          color_curve_t: array<vec4f, 2>,
          color_curve_rgba: array<vec4f, 8>,
          extra_params: vec4f,
          volumetric_params: vec4f,
        }

        fn pcg_hash(v: u32) -> u32 {
          let state = v * 747796405u + 2891336453u;
          let word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
          return (word >> 22u) ^ word;
        }

        fn rand_u32(seed: u32, seq: u32, channel: u32) -> u32 {
          return pcg_hash(pcg_hash(seed ^ (seq * 0x9e3779b9u)) ^ (channel * 0x85ebca6bu));
        }

        fn rand_f32(seed: u32, seq: u32, channel: u32) -> f32 {
          return f32(rand_u32(seed, seq, channel) >> 8u) * (1.0 / 16777216.0);
        }

        fn size_stop(cfg: EmitterGpuConfig, idx: u32) -> vec2f {
          let v = cfg.size_curve[idx >> 1u];
          return select(v.xy, v.zw, (idx & 1u) != 0u);
        }

        fn sample_size_curve(cfg: EmitterGpuConfig, u: f32) -> f32 {
          let count = cfg.render_u.w & 0xffu;
          if (count <= 1u) { return size_stop(cfg, 0u).y; }
          let t = saturate(u);
          var prev = size_stop(cfg, 0u);
          if (t <= prev.x) { return prev.y; }
          for (var i = 1u; i < 8u; i++) {
            if (i >= count) { break; }
            let cur = size_stop(cfg, i);
            if (t <= cur.x) {
              let span = max(cur.x - prev.x, 1e-6);
              return mix(prev.y, cur.y, saturate((t - prev.x) / span));
            }
            prev = cur;
          }
          return prev.y;
        }

        fn color_stop_t(cfg: EmitterGpuConfig, idx: u32) -> f32 {
          let v = cfg.color_curve_t[idx >> 2u];
          let rem = idx & 3u;
          if (rem == 0u) { return v.x; }
          if (rem == 1u) { return v.y; }
          if (rem == 2u) { return v.z; }
          return v.w;
        }

        fn sample_color_curve(cfg: EmitterGpuConfig, u: f32) -> vec4f {
          let count = (cfg.render_u.w >> 8u) & 0xffu;
          if (count <= 1u) { return cfg.color_curve_rgba[0]; }
          let t = saturate(u);
          var prev_t = color_stop_t(cfg, 0u);
          var prev_c = cfg.color_curve_rgba[0];
          if (t <= prev_t) { return prev_c; }
          for (var i = 1u; i < 8u; i++) {
            if (i >= count) { break; }
            let cur_t = color_stop_t(cfg, i);
            let cur_c = cfg.color_curve_rgba[i];
            if (t <= cur_t) {
              let span = max(cur_t - prev_t, 1e-6);
              return mix(prev_c, cur_c, saturate((t - prev_t) / span));
            }
            prev_t = cur_t;
            prev_c = cur_c;
          }
          return prev_c;
        }

        fn transform_point(cfg: EmitterGpuConfig, p: vec3f) -> vec3f {
          let q = vec4f(p, 1.0);
          return vec3f(dot(cfg.world0, q), dot(cfg.world1, q), dot(cfg.world2, q));
        }

        fn transform_vector(cfg: EmitterGpuConfig, v: vec3f) -> vec3f {
          return vec3f(dot(cfg.world0.xyz, v), dot(cfg.world1.xyz, v), dot(cfg.world2.xyz, v));
        }

        fn inv_transform_vector(cfg: EmitterGpuConfig, v: vec3f) -> vec3f {
          let r0 = cfg.world0.xyz;
          let r1 = cfg.world1.xyz;
          let r2 = cfg.world2.xyz;
          let c0 = cross(r1, r2);
          let c1 = cross(r2, r0);
          let c2 = cross(r0, r1);
          let det = dot(r0, c0);
          if (abs(det) < 1e-8) { return v; }
          return (c0 * v.x + c1 * v.y + c2 * v.z) / det;
        }

        fn inv_transform_point(cfg: EmitterGpuConfig, p: vec3f) -> vec3f {
          let q = p - vec3f(cfg.world0.w, cfg.world1.w, cfg.world2.w);
          return inv_transform_vector(cfg, q);
        }

        fn hash3(p: vec3i) -> f32 {
          let h = pcg_hash(u32(p.x) * 374761393u + u32(p.y) * 668265263u + u32(p.z) * 2147483647u);
          return f32(h >> 8u) * (1.0 / 16777216.0) * 2.0 - 1.0;
        }

        fn value_noise_3d(p: vec3f) -> f32 {
          let i = vec3i(floor(p));
          let f = fract(p);
          let u = f * f * (3.0 - 2.0 * f);
          let n000 = hash3(i + vec3i(0, 0, 0));
          let n100 = hash3(i + vec3i(1, 0, 0));
          let n010 = hash3(i + vec3i(0, 1, 0));
          let n110 = hash3(i + vec3i(1, 1, 0));
          let n001 = hash3(i + vec3i(0, 0, 1));
          let n101 = hash3(i + vec3i(1, 0, 1));
          let n011 = hash3(i + vec3i(0, 1, 1));
          let n111 = hash3(i + vec3i(1, 1, 1));
          let nx00 = mix(n000, n100, u.x);
          let nx10 = mix(n010, n110, u.x);
          let nx01 = mix(n001, n101, u.x);
          let nx11 = mix(n011, n111, u.x);
          return mix(mix(nx00, nx10, u.y), mix(nx01, nx11, u.y), u.z);
        }

        fn curl_potential(p: vec3f) -> vec3f {
          return vec3f(
            value_noise_3d(p),
            value_noise_3d(p + vec3f(31.416, 17.321, 53.719)),
            value_noise_3d(p + vec3f(73.156, 91.283, 19.637)),
          );
        }

        fn curl_noise_3d(p: vec3f) -> vec3f {
          let e = 0.01;
          let inv = 0.5 / e;
          let dx = (curl_potential(p + vec3f(e, 0.0, 0.0)) - curl_potential(p - vec3f(e, 0.0, 0.0))) * inv;
          let dy = (curl_potential(p + vec3f(0.0, e, 0.0)) - curl_potential(p - vec3f(0.0, e, 0.0))) * inv;
          let dz = (curl_potential(p + vec3f(0.0, 0.0, e)) - curl_potential(p - vec3f(0.0, 0.0, e))) * inv;
          return vec3f(dy.z - dz.y, dz.x - dx.z, dx.y - dy.x);
        }
        """;

    private const string ControlWesl = """
        import icicle_particles_common::{
          Particle, EmitterCounters, EmitterIndirectArgs, EmitterGpuConfig, PARTICLE_FLAG_IS_RIBBON
        };

        struct ControlUniform {
          emitter_count: u32,
          target_depth: u32,
          pad0: u32,
          pad1: u32,
        }

        @group(0) @binding(0) var<uniform> ctrl: ControlUniform;
        @group(0) @binding(1) var<storage, read> configs: array<EmitterGpuConfig>;
        @group(0) @binding(2) var<storage, read> particles: array<Particle>;
        @group(0) @binding(3) var<storage, read_write> counters: array<EmitterCounters>;
        @group(0) @binding(4) var<storage, read_write> indirect: array<EmitterIndirectArgs>;

        @compute @workgroup_size(64) fn prepare_spawn(@builtin(global_invocation_id) id: vec3u) {
          let e = id.x;
          if (e >= ctrl.emitter_count) { return; }
          let cfg = configs[e];
          let cap = cfg.pool.y;
          if (cap == 0u || u32(cfg.extra_params.w) != ctrl.target_depth) { return; }

          let cpu_req = cfg.spawn_u.x;
          let ev_cap = u32(cfg.shape_offset.w);
          let ev_req = min(atomicLoad(&counters[e].event_count), ev_cap);
          let total_req = cpu_req + ev_req;
          let is_ribbon = (cfg.pool.z & PARTICLE_FLAG_IS_RIBBON) != 0u;

          var actual = 0u;
          if (is_ribbon) {
            actual = min(total_req, cap);
            let old_head = counters[e].ring_head;
            let old_count = counters[e].alive_in;
            let combined = old_count + actual;
            var new_head = old_head;
            var new_count = combined;
            if (combined > cap) {
              new_head = (old_head + (combined - cap)) % cap;
              new_count = cap;
            }
            counters[e].write_start = (old_head + old_count) % cap;
            counters[e].ring_head = new_head;
            counters[e].alive_in = new_count;
          } else {
            let old_top = atomicLoad(&counters[e].dead_top);
            actual = min(total_req, old_top);
            atomicStore(&counters[e].dead_top, old_top - actual);
            let old_alive = counters[e].alive_in;
            counters[e].write_start = old_alive;
            counters[e].alive_in = old_alive + actual;
          }
          counters[e].actual_spawn = actual;
          indirect[e].spawn_x = (actual + 63u) / 64u;
          indirect[e].spawn_y = 1u;
          indirect[e].spawn_z = 1u;
        }

        @compute @workgroup_size(64) fn prepare_sim(@builtin(global_invocation_id) id: vec3u) {
          let e = id.x;
          if (e >= ctrl.emitter_count) { return; }
          let cfg = configs[e];
          if (cfg.pool.y == 0u || u32(cfg.extra_params.w) != ctrl.target_depth) { return; }

          atomicStore(&counters[e].event_count, 0u);
          atomicStore(&counters[e].alive_out, 0u);
          let count = counters[e].alive_in;
          indirect[e].sim_x = (count + 63u) / 64u;
          indirect[e].sim_y = 1u;
          indirect[e].sim_z = 1u;
        }

        @compute @workgroup_size(64) fn finalize_indirect(@builtin(global_invocation_id) id: vec3u) {
          let e = id.x;
          if (e >= ctrl.emitter_count) { return; }
          let cfg = configs[e];
          let cap = cfg.pool.y;
          if (cap == 0u) {
            indirect[e].draw_vertex_count = 0u;
            indirect[e].draw_instance_count = 0u;
            indirect[e].draw_first_vertex = 0u;
            indirect[e].draw_first_instance = 0u;
            return;
          }

          let is_ribbon = (cfg.pool.z & PARTICLE_FLAG_IS_RIBBON) != 0u;
          if (is_ribbon) {
            var head = counters[e].ring_head;
            var count = counters[e].alive_in;
            let base = cfg.pool.x;
            for (var k = 0u; k < cap; k++) {
              if (count == 0u) { break; }
              let p = particles[base + head];
              if (p.pos_age.w < p.vel_life.w) { break; }
              head = (head + 1u) % cap;
              count -= 1u;
            }
            counters[e].ring_head = head;
            counters[e].alive_in = count;
            atomicStore(&counters[e].alive_out, count);
            indirect[e].draw_vertex_count = 6u;
            indirect[e].draw_instance_count = select(0u, count - 1u, count > 1u);
            indirect[e].draw_first_vertex = 0u;
            indirect[e].draw_first_instance = 0u;
          } else {
            let alive = atomicLoad(&counters[e].alive_out);
            counters[e].ping_pong = counters[e].ping_pong ^ 1u;
            counters[e].alive_in = alive;
            let clusters = max(cfg.render_u.z, 1u);
            indirect[e].draw_vertex_count = cfg.render_u.y;
            indirect[e].draw_instance_count = alive * clusters;
            indirect[e].draw_first_vertex = 0u;
            indirect[e].draw_first_instance = 0u;
          }
        }
        """;

    private const string SimWesl = """
        import icicle_particles_common::{
          Particle, EmitterCounters, SubEmitterEvent, ForceFieldGpu, EmitterGpuConfig,
          PARTICLE_FLAG_LOCAL_SPACE, PARTICLE_FLAG_KILL_ON_HIT, PARTICLE_FLAG_INHERIT_COLOR,
          PARTICLE_FLAG_IS_RIBBON, PARTICLE_FLAG_HAS_COLOR_B,
          pcg_hash, rand_f32, transform_point, transform_vector, inv_transform_point, inv_transform_vector, curl_noise_3d
        };
        import icicle_global_sdf::{GlobalSdfUniforms, sample_global_sdf, sample_global_sdf_gradient};

        struct SimFrameUniform {
          emitter_count: u32,
          force_field_count: u32,
          pad0: u32,
          pad1: u32,
        }

        struct DispatchEmitterUniform {
          emitter_index: u32,
          pad0: u32,
          pad1: u32,
          pad2: u32,
        }

        struct DepthCollisionUniform {
          prev_clip_from_world: mat4x4f,
          prev_world_from_clip: mat4x4f,
          prev_camera_pos_valid: vec4f,
          dims_params: vec4f,
          prev_camera_fwd: vec4f,
        }

        @group(0) @binding(0) var<uniform> sim_frame: SimFrameUniform;
        @group(0) @binding(1) var<storage, read> configs: array<EmitterGpuConfig>;
        @group(0) @binding(2) var<storage, read> force_fields: array<ForceFieldGpu>;
        @group(0) @binding(3) var<storage, read_write> particles: array<Particle>;
        @group(0) @binding(4) var<storage, read_write> lists: array<u32>;
        @group(0) @binding(5) var<storage, read_write> counters: array<EmitterCounters>;
        @group(0) @binding(6) var<storage, read_write> events: array<SubEmitterEvent>;

        @group(1) @binding(0) var<uniform> sdf_cfg: GlobalSdfUniforms;
        @group(1) @binding(1) var global_sdf_tex: texture_3d<f32>;
        @group(1) @binding(2) var global_sdf_sampler: sampler;

        @group(2) @binding(0) var<uniform> dispatch_em: DispatchEmitterUniform;

        @group(3) @binding(0) var<uniform> depth_col: DepthCollisionUniform;
        @group(3) @binding(1) var prev_depth: texture_depth_2d;

        fn unproject_depth(px: vec2i, z: f32, dims: vec2f) -> vec3f {
          let uv = (vec2f(px) + vec2f(0.5)) / dims;
          let ndc = vec4f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, z, 1.0);
          let h = depth_col.prev_world_from_clip * ndc;
          return h.xyz / h.w;
        }

        @compute @workgroup_size(64) fn init_dead(@builtin(global_invocation_id) id: vec3u) {
          let e = dispatch_em.emitter_index;
          let cfg = configs[e];
          let base = cfg.pool.x;
          let cap = cfg.pool.y;
          let i = id.x;
          if (i >= cap) { return; }

          let dead_base = 3u * base;
          lists[dead_base + i] = base + (cap - 1u - i);
          if (i == 0u) {
            counters[e].alive_in = 0u;
            counters[e].ping_pong = 0u;
            counters[e].actual_spawn = 0u;
            counters[e].write_start = 0u;
            atomicStore(&counters[e].alive_out, 0u);
            atomicStore(&counters[e].dead_top, cap);
            atomicStore(&counters[e].event_count, 0u);
            counters[e].ring_head = 0u;
          }
        }

        fn sample_shape(cfg: EmitterGpuConfig, seed: u32, seq: u32) -> array<vec3f, 2> {
          let kind = cfg.shape_meta.x;
          let radius = cfg.shape_params.x;
          let angle = cfg.shape_params.y;
          let thickness = cfg.shape_params.z;
          let ext = cfg.shape_extents.xyz;
          let off = cfg.shape_offset.xyz;

          let u0 = rand_f32(seed, seq, 0u);
          let u1 = rand_f32(seed, seq, 1u);
          let u2 = rand_f32(seed, seq, 2u);
          let tau = 6.2831853;

          var pos = vec3f(0.0);
          var dir = vec3f(0.0, 1.0, 0.0);

          if (kind == 0u) {
            let z = u0 * 2.0 - 1.0;
            let r = sqrt(max(0.0, 1.0 - z * z));
            let phi = u1 * tau;
            dir = vec3f(r * cos(phi), z, r * sin(phi));
          } else if (kind == 1u) {
            let z = u0 * 2.0 - 1.0;
            let r_xy = sqrt(max(0.0, 1.0 - z * z));
            let phi = u1 * tau;
            dir = vec3f(r_xy * cos(phi), z, r_xy * sin(phi));
            let rad = radius * mix(1.0 - thickness, 1.0, pow(u2, 1.0 / 3.0));
            pos = dir * rad;
          } else if (kind == 2u) {
            let y = u0;
            let r_xz = sqrt(max(0.0, 1.0 - y * y));
            let phi = u1 * tau;
            dir = vec3f(r_xz * cos(phi), y, r_xz * sin(phi));
            let rad = radius * mix(1.0 - thickness, 1.0, pow(u2, 1.0 / 3.0));
            pos = dir * rad;
          } else if (kind == 3u) {
            pos = (vec3f(u0, u1, u2) * 2.0 - 1.0) * ext;
            dir = vec3f(0.0, 1.0, 0.0);
          } else if (kind == 4u) {
            let phi = u0 * tau;
            let radial = sqrt(mix(1.0 - thickness, 1.0, u1));
            let base_r = radius * radial;
            pos = vec3f(cos(phi) * base_r, 0.0, sin(phi) * base_r);
            let cos_max = cos(clamp(angle, 0.0, 1.5707963));
            let cos_theta = mix(1.0, cos_max, u2);
            let sin_theta = sqrt(max(0.0, 1.0 - cos_theta * cos_theta));
            dir = vec3f(cos(phi) * sin_theta, cos_theta, sin(phi) * sin_theta);
          } else if (kind == 5u) {
            let phi = u0 * max(angle * 2.0, 1e-4);
            let rad = radius * sqrt(mix(1.0 - thickness, 1.0, u1));
            dir = vec3f(cos(phi), 0.0, sin(phi));
            pos = dir * rad;
          } else {
            let phi = u0 * tau;
            let rad = radius * mix(1.0 - thickness, 1.0, u1);
            dir = vec3f(cos(phi), 0.0, sin(phi));
            pos = dir * rad;
          }

          return array<vec3f, 2>(pos + off, dir);
        }

        @compute @workgroup_size(64) fn spawn(@builtin(global_invocation_id) id: vec3u) {
          let e = dispatch_em.emitter_index;
          let cfg = configs[e];
          let actual = counters[e].actual_spawn;
          let gid = id.x;
          if (gid >= actual) { return; }

          let base = cfg.pool.x;
          let cap = cfg.pool.y;
          let flags = cfg.pool.z;
          let emitter_seed = cfg.pool.w;
          let cpu_req = cfg.spawn_u.x;
          let is_ribbon = (flags & PARTICLE_FLAG_IS_RIBBON) != 0u;
          let local_space = (flags & PARTICLE_FLAG_LOCAL_SPACE) != 0u;

          var slot = 0u;
          if (is_ribbon) {
            slot = base + ((counters[e].write_start + gid) % cap);
          } else {
            let dead_base = 3u * base;
            let new_dead_top = atomicLoad(&counters[e].dead_top);
            slot = lists[dead_base + new_dead_top + gid];
            let alive_base = select(3u * base + cap, 3u * base + 2u * cap, counters[e].ping_pong != 0u);
            lists[alive_base + counters[e].write_start + gid] = slot;
          }

          let from_event = gid >= cpu_req;
          var seq = cfg.spawn_u.y + gid;
          var ev_pos = vec3f(0.0);
          var ev_vel = vec3f(0.0);
          var ev_color = vec4f(1.0);
          var ribbon_id = 0u;
          if (from_event) {
            let ev_idx = gid - cpu_req;
            let ev = events[cfg.spawn_u.w + ev_idx];
            ev_pos = ev.pos_seed.xyz;
            ev_vel = ev.vel_type.xyz;
            ev_color = ev.color;
            let parent_seed = bitcast<u32>(ev.pos_seed.w);
            seq = pcg_hash(parent_seed ^ (cfg.spawn_u.z * 0x9e3779b9u));
            ribbon_id = parent_seed & 0xfffu;
          }

          let sh = sample_shape(cfg, emitter_seed, seq);
          let life = mix(cfg.init_life_speed.x, cfg.init_life_speed.y, rand_f32(emitter_seed, seq, 3u));
          let speed = mix(cfg.init_life_speed.z, cfg.init_life_speed.w, rand_f32(emitter_seed, seq, 4u));
          let size = mix(cfg.init_size_rot.x, cfg.init_size_rot.y, rand_f32(emitter_seed, seq, 5u));
          let rot = mix(cfg.init_size_rot.z, cfg.init_size_rot.w, rand_f32(emitter_seed, seq, 6u));
          let ang_vel = mix(cfg.init_ang_fb.x, cfg.init_ang_fb.y, rand_f32(emitter_seed, seq, 7u));

          var col = cfg.init_color_a;
          if ((flags & PARTICLE_FLAG_HAS_COLOR_B) != 0u) {
            col = mix(cfg.init_color_a, cfg.init_color_b, rand_f32(emitter_seed, seq, 8u));
          }
          if (from_event && (flags & PARTICLE_FLAG_INHERIT_COLOR) != 0u) {
            col = col * ev_color;
          }

          var pos = sh[0];
          var vel = sh[1] * speed + cfg.init_vel_bias.xyz;
          if (from_event) {
            pos = ev_pos + pos;
            vel = vel + ev_vel * cfg.shape_params.w;
          } else if (!local_space) {
            pos = transform_point(cfg, pos);
            vel = transform_vector(cfg, vel);
          }

          let seed_ribbon = (ribbon_id << 20u) | (seq & 0xfffffu);
          particles[slot] = Particle(
            vec4f(pos, 0.0),
            vec4f(vel, max(life, 1e-4)),
            col,
            size,
            rot,
            ang_vel,
            seed_ribbon,
          );
        }

        fn emit_sub_events(
          cfg: EmitterGpuConfig,
          trigger_type: u32,
          world_pos: vec3f,
          world_vel: vec3f,
          color: vec4f,
          parent_seed: u32,
        ) {
          for (var c = 0u; c < 4u; c++) {
            let child_slot = cfg.child_slots[c];
            if (child_slot == 0xffffffffu) { continue; }
            let cmeta = cfg.child_meta[c];
            let trig = cmeta >> 16u;
            let count = cmeta & 0xffffu;
            if (trig != trigger_type || count == 0u) { continue; }

            let child_cfg = configs[child_slot];
            let ev_base = child_cfg.spawn_u.w;
            let ev_cap = u32(child_cfg.shape_offset.w);
            for (var k = 0u; k < count; k++) {
              let idx = atomicAdd(&counters[child_slot].event_count, 1u);
              if (idx < ev_cap) {
                let child_seed = pcg_hash(parent_seed ^ (k * 0x85ebca6bu) ^ (trigger_type * 0x9e3779b9u));
                events[ev_base + idx] = SubEmitterEvent(
                  vec4f(world_pos, bitcast<f32>(child_seed)),
                  vec4f(world_vel, f32(trigger_type)),
                  color,
                );
              }
            }
          }
        }

        fn eval_force_fields(world_pos: vec3f, elapsed: f32) -> vec3f {
          var acc = vec3f(0.0);
          let count = min(sim_frame.force_field_count, 64u);
          for (var i = 0u; i < count; i++) {
            let ff = force_fields[i];
            let kind = u32(ff.field_params.x);
            let shape = u32(ff.field_params.y);
            let strength = ff.pos_strength.w;
            let radius = max(ff.dir_radius.w, 1e-4);
            let falloff = ff.extents_falloff.w;

            var weight = 1.0;
            let to_p = world_pos - ff.pos_strength.xyz;
            if (shape == 1u) {
              let dist = length(to_p);
              if (dist >= radius) { continue; }
              weight = pow(saturate(1.0 - dist / radius), falloff);
            } else if (shape == 2u) {
              let ext = max(ff.extents_falloff.xyz, vec3f(1e-4));
              let rel = abs(to_p) / ext;
              let m = max(rel.x, max(rel.y, rel.z));
              if (m >= 1.0) { continue; }
              weight = pow(saturate(1.0 - m), falloff);
            }

            if (kind == 0u) {
              acc += ff.dir_radius.xyz * (strength * weight);
            } else if (kind == 1u) {
              let d = length(to_p);
              if (d > 1e-4) { acc -= (to_p / d) * (strength * weight); }
            } else if (kind == 2u) {
              let d = length(to_p);
              if (d > 1e-4) { acc += (to_p / d) * (strength * weight); }
            } else if (kind == 3u) {
              let axis = normalize(ff.dir_radius.xyz);
              let tang = cross(axis, to_p);
              let t_len = length(tang);
              if (t_len > 1e-4) { acc += (tang / t_len) * (strength * weight); }
            } else {
              let freq = ff.field_params.z;
              acc += curl_noise_3d(world_pos * freq + vec3f(0.0, elapsed, 0.0)) * (strength * weight);
            }
          }
          return acc;
        }

        @compute @workgroup_size(64) fn simulate(@builtin(global_invocation_id) id: vec3u) {
          let e = dispatch_em.emitter_index;
          let cfg = configs[e];
          let count = counters[e].alive_in;
          let gid = id.x;
          if (gid >= count) { return; }

          let base = cfg.pool.x;
          let cap = cfg.pool.y;
          let flags = cfg.pool.z;
          let is_ribbon = (flags & PARTICLE_FLAG_IS_RIBBON) != 0u;
          let local_space = (flags & PARTICLE_FLAG_LOCAL_SPACE) != 0u;

          var slot = 0u;
          if (is_ribbon) {
            slot = base + ((counters[e].ring_head + gid) % cap);
          } else {
            let alive_in_base = select(3u * base + cap, 3u * base + 2u * cap, counters[e].ping_pong != 0u);
            slot = lists[alive_in_base + gid];
          }

          var p = particles[slot];
          let dt = cfg.shape_extents.w;
          if (dt <= 0.0) {
            if (!is_ribbon) {
              let alive_out_base = select(3u * base + 2u * cap, 3u * base + cap, counters[e].ping_pong != 0u);
              let out_idx = atomicAdd(&counters[e].alive_out, 1u);
              lists[alive_out_base + out_idx] = slot;
            }
            return;
          }
          p.pos_age.w += dt;

          let world_pos0 = select(p.pos_age.xyz, transform_point(cfg, p.pos_age.xyz), local_space);
          let world_vel0 = select(p.vel_life.xyz, transform_vector(cfg, p.vel_life.xyz), local_space);

          if (p.pos_age.w >= p.vel_life.w) {
            emit_sub_events(cfg, 0u, world_pos0, world_vel0, p.color, p.seed_ribbon);
            if (is_ribbon) {
              particles[slot] = p;
            } else {
              let dead_base = 3u * base;
              let dst = atomicAdd(&counters[e].dead_top, 1u);
              lists[dead_base + dst] = slot;
            }
            return;
          }

          var pos = p.pos_age.xyz;
          var vel = p.vel_life.xyz;
          let elapsed = cfg.extra_params.z;

          var acc = cfg.gravity_turb.xyz;

          let lf_kind = cfg.shape_meta.y;
          let lf_strength = cfg.local_force_pos.w;
          if (lf_kind != 0u && abs(lf_strength) > 1e-6) {
            let center = select(transform_point(cfg, cfg.local_force_pos.xyz), cfg.local_force_pos.xyz, local_space);
            let rel = pos - center;
            let dist = max(length(rel), 1e-3);
            let atten = 1.0 / pow(1.0 + dist, cfg.local_force_axis.w);
            if (lf_kind == 1u) {
              acc -= (rel / dist) * (lf_strength * atten);
            } else if (lf_kind == 2u) {
              let axis = normalize(cfg.local_force_axis.xyz);
              let tang = cross(axis, rel);
              let t_len = length(tang);
              if (t_len > 1e-4) {
                acc += (tang / t_len) * (lf_strength * atten);
              }
            }
          }

          let turb_strength = cfg.gravity_turb.w;
          if (turb_strength > 0.0) {
            let freq = cfg.turb_fb.x;
            let scroll = cfg.turb_fb.y * elapsed;
            acc += curl_noise_3d(pos * freq + vec3f(0.0, scroll, 0.0)) * turb_strength;
          }

          if (sim_frame.force_field_count > 0u) {
            let wp = select(pos, transform_point(cfg, pos), local_space);
            let ff_acc = eval_force_fields(wp, elapsed);
            acc += select(ff_acc, inv_transform_vector(cfg, ff_acc), local_space);
          }

          vel += acc * dt;
          let drag = cfg.init_vel_bias.w;
          if (drag > 0.0) {
            vel *= max(0.0, 1.0 - drag * dt);
          }
          pos += vel * dt;
          p.rotation += p.angular_vel * dt;

          let col_mode = cfg.shape_meta.z;
          let bounce = cfg.collision_params.x;
          let friction = cfg.collision_params.y;
          let thickness = cfg.collision_params.z;
          var hit = false;
          var hit_normal = vec3f(0.0, 1.0, 0.0);
          var w_pos = select(pos, transform_point(cfg, pos), local_space);
          var w_vel = select(vel, transform_vector(cfg, vel), local_space);

          if (col_mode == 1u) {
            let n = normalize(cfg.collision_plane.xyz);
            let d = dot(w_pos, n) - cfg.collision_plane.w;
            if (d < 0.0) {
              w_pos -= n * d;
              hit = true;
              hit_normal = n;
            }
          } else if (col_mode == 2u && depth_col.prev_camera_pos_valid.w > 0.5) {
            let clip = depth_col.prev_clip_from_world * vec4f(w_pos, 1.0);
            if (clip.w > 1e-5) {
              let ndc = clip.xyz / clip.w;
              let uv = vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
              if (uv.x >= 0.0 && uv.x < 1.0 && uv.y >= 0.0 && uv.y < 1.0 && ndc.z > 0.0 && ndc.z < 1.0) {
                let dims = depth_col.dims_params.xy;
                let max_px = vec2i(dims) - vec2i(1);
                let px = clamp(vec2i(floor(uv * dims)), vec2i(0), max_px);
                let scene_z = textureLoad(prev_depth, px, 0);
                if (scene_z > 0.0) {
                  let surf_w = unproject_depth(px, scene_z, dims);
                  let cam_pos = depth_col.prev_camera_pos_valid.xyz;
                  let cam_fwd = depth_col.prev_camera_fwd.xyz;
                  let is_ortho = depth_col.dims_params.z > 0.5;

                  let px_l = vec2i(max(px.x - 1, 0), px.y);
                  let px_r = vec2i(min(px.x + 1, max_px.x), px.y);
                  let px_u = vec2i(px.x, max(px.y - 1, 0));
                  let px_d = vec2i(px.x, min(px.y + 1, max_px.y));

                  let z_l = textureLoad(prev_depth, px_l, 0);
                  let z_r = textureLoad(prev_depth, px_r, 0);
                  let z_u = textureLoad(prev_depth, px_u, 0);
                  let z_d = textureLoad(prev_depth, px_d, 0);

                  let use_r = (px_r.x != px.x) && (z_r > 0.0) &&
                    ((px_l.x == px.x) || (z_l <= 0.0) || (abs(z_r - scene_z) < abs(z_l - scene_z)));
                  let use_d = (px_d.y != px.y) && (z_d > 0.0) &&
                    ((px_u.y == px.y) || (z_u <= 0.0) || (abs(z_d - scene_z) < abs(z_u - scene_z)));

                  var dx = vec3f(0.0);
                  if (use_r) {
                    dx = unproject_depth(px_r, z_r, dims) - surf_w;
                  } else if (px_l.x != px.x && z_l > 0.0) {
                    dx = surf_w - unproject_depth(px_l, z_l, dims);
                  }
                  var dy = vec3f(0.0);
                  if (use_d) {
                    dy = unproject_depth(px_d, z_d, dims) - surf_w;
                  } else if (px_u.y != px.y && z_u > 0.0) {
                    dy = surf_w - unproject_depth(px_u, z_u, dims);
                  }

                  let to_cam_raw = select(cam_pos - surf_w, -cam_fwd, is_ortho);
                  let to_cam = select(vec3f(0.0, 0.0, 1.0), normalize(to_cam_raw), length(to_cam_raw) > 1e-5);
                  let raw_n = cross(dx, dy);
                  let n_len = length(raw_n);
                  var n = select(to_cam, raw_n / n_len, n_len > 1e-6);
                  if (dot(n, to_cam) < 0.0) { n = -n; }

                  let signed_d = dot(w_pos - surf_w, n);
                  let prev_d = dot(world_pos0 - surf_w, n);
                  let n_pen = -signed_d;
                  let thick = max(thickness, 0.01);
                  let max_pen = thick + length(w_vel) * dt;
                  if (
                    n_pen > -thick &&
                    n_pen <= max_pen &&
                    prev_d >= -thick &&
                    (n_pen > 0.0 || dot(w_vel, n) < 0.0)
                  ) {
                    let push = thick - signed_d;
                    if (push > 0.0) { w_pos += n * push; }
                    hit = true;
                    hit_normal = n;
                  }
                }
              }
            }
          } else if (col_mode == 3u && sdf_cfg.info.x > 0u) {
            let d = sample_global_sdf(global_sdf_tex, global_sdf_sampler, sdf_cfg, w_pos);
            if (d < thickness) {
              let eps = max(sdf_cfg.cascades[0].w * 0.5, 0.02);
              let n = sample_global_sdf_gradient(global_sdf_tex, global_sdf_sampler, sdf_cfg, w_pos, eps);
              w_pos += n * (thickness - d);
              hit = true;
              hit_normal = n;
            }
          }

          if (hit) {
            let vn = dot(w_vel, hit_normal);
            if (vn < 0.0) {
              let v_norm = hit_normal * vn;
              let v_tang = w_vel - v_norm;
              w_vel = v_tang * (1.0 - friction) - v_norm * bounce;
            }
            pos = select(w_pos, inv_transform_point(cfg, w_pos), local_space);
            vel = select(w_vel, inv_transform_vector(cfg, w_vel), local_space);
            emit_sub_events(cfg, 1u, w_pos, w_vel, p.color, p.seed_ribbon);

            if ((flags & PARTICLE_FLAG_KILL_ON_HIT) != 0u) {
              emit_sub_events(cfg, 0u, w_pos, w_vel, p.color, p.seed_ribbon);
              p.pos_age = vec4f(pos, p.vel_life.w);
              p.vel_life = vec4f(vel, p.vel_life.w);
              particles[slot] = p;
              if (!is_ribbon) {
                let dead_base = 3u * base;
                let dst = atomicAdd(&counters[e].dead_top, 1u);
                lists[dead_base + dst] = slot;
              }
              return;
            }
          }

          p.pos_age = vec4f(pos, p.pos_age.w);
          p.vel_life = vec4f(vel, p.vel_life.w);
          particles[slot] = p;

          if (!is_ribbon) {
            let alive_out_base = select(3u * base + 2u * cap, 3u * base + cap, counters[e].ping_pong != 0u);
            let out_idx = atomicAdd(&counters[e].alive_out, 1u);
            lists[alive_out_base + out_idx] = slot;
          }
        }
        """;

    public static readonly ShaderLibrary CommonLibrary = new(
        "icicle_particles_common",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["./lib.wesl"] = ParticleCommonWesl });

    public static readonly ShaderLibrary ComputeLibrary = new(
        "icicle_particles_sim",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./control.wesl"] = ControlWesl,
            ["./sim.wesl"] = SimWesl,
        });

    private static readonly ShaderLibrary GlobalSdfLocalLibrary = new(
        "icicle_global_sdf",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["./lib.wesl"] = DdgiBinding.GlobalSdfWesl });

    private sealed class EmitterSlotState(ParticleEmitterHandle handle)
    {
        public ParticleEmitterHandle Handle { get; } = handle;
        public int TopoDepth;
        public bool NeedsInit = true;
        public bool IsRibbon;
        public bool HasDepthCollision;
        public int SpawnCount;
        public int Unspawned;
    }

    private readonly ulong? _budget;
    private int _capParticles;
    private int _capEmitters;
    private readonly RangeAllocator _particleSpace = new();
    private readonly Stack<int> _freeEmitterSlots = new();
    private readonly Dictionary<int, EmitterSlotState> _activeEmitters = [];
    private EmitterSlotState[]? _activeBySlot;
    private readonly uint[] _ctrlCpu = new uint[16 * (EmitterDispatchStride / 4)];

    private byte[] _configCpu = [];
    private bool _configsDirty;
    private bool _pendingSim;

    private readonly float[] _forceFieldsCpu = new float[MaxForceFields * (ForceFieldBytes / 4)];
    private int _forceFieldCount;
    private bool _forceFieldsDirty;

    private readonly float[] _depthColCpu = new float[DepthColUniformBytes / 4];
    private DepthHistoryCamera? _currentDepthCamera;
    private DepthHistoryTarget? _activeDepthTarget;

    private readonly GrowableBuffer _bufParticles;
    private readonly GrowableBuffer _bufLists;
    private readonly GrowableBuffer _bufCounters;
    private readonly GrowableBuffer _bufIndirect;
    private readonly GrowableBuffer _bufConfigs;
    private readonly GrowableBuffer _bufEvents;
    private readonly GrowableBuffer _bufDispatchUniforms;

    private readonly IGpuBuffer _simFrameUniform;
    private readonly IGpuBuffer _controlUniforms;
    private readonly IGpuBuffer _forceFieldsBuf;
    private readonly IGpuBuffer _dummySdfUniform;
    private readonly IGpuTexture _dummySdfTex;
    private readonly IGpuSampler _sdfSampler;
    private readonly IGpuBuffer _depthCollisionUniform;
    private readonly IGpuTexture _dummyDepthTex;

    private readonly IGpuBindGroupLayout _controlGroupLayout;
    private readonly IGpuBindGroupLayout _simGroup0Layout;
    private readonly IGpuBindGroupLayout _sdfGroup1Layout;
    private readonly IGpuBindGroupLayout _dispatchGroup2Layout;
    private readonly IGpuBindGroupLayout _depthGroup3Layout;
    private readonly IGpuPipelineLayout[] _pipeLayouts;
    private readonly IGpuBindGroup _dummySdfGroup;
    private readonly IGpuBindGroup _dummyDepthGroup;

    private readonly CachedPipeline<IGpuComputePipeline> _pipePrepareSpawn;
    private readonly CachedPipeline<IGpuComputePipeline> _pipePrepareSim;
    private readonly CachedPipeline<IGpuComputePipeline> _pipeFinalize;
    private readonly CachedPipeline<IGpuComputePipeline> _pipeInitDead;
    private readonly CachedPipeline<IGpuComputePipeline> _pipeSpawn;
    private readonly CachedPipeline<IGpuComputePipeline> _pipeSimulate;
    private readonly CachedPipeline<IGpuComputePipeline>[] _allPipelines;

    public GpuSession Session { get; }
    public IFrameFeature Feature { get; }
    public int ActiveEmitterCount => _activeEmitters.Count;
    public int TotalAllocatedCapacity => _particleSpace.Used;
    public ulong GpuBytes =>
        _forceFieldsBuf.Size +
        _bufParticles.Size +
        _bufLists.Size +
        _bufCounters.Size +
        _bufIndirect.Size +
        _bufConfigs.Size +
        _bufEvents.Size +
        _bufDispatchUniforms.Size;
    public IGpuBuffer ParticlesBuffer => _bufParticles.Buffer;
    public IGpuBuffer ListsBuffer => _bufLists.Buffer;
    public IGpuBuffer CountersBuffer => _bufCounters.Buffer;
    public IGpuBuffer IndirectBuffer => _bufIndirect.Buffer;
    public IGpuBuffer ConfigsBuffer => _bufConfigs.Buffer;
    public DepthHistoryTarget? DepthHistoryTarget => _activeDepthTarget;

    public ParticleSimulator(ParticleSimulatorOptions options)
    {
        Session = options.Session;
        _budget = options.Budget;
        var device = Session.Device;
        var tier = Session.Tier;

        const GpuBufferUsage storage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc;
        _bufParticles = new GrowableBuffer(Session, "icicle.particles.pool", storage);
        _bufLists = new GrowableBuffer(Session, "icicle.particles.lists", storage);
        _bufCounters = new GrowableBuffer(Session, "icicle.particles.counters", storage);
        _bufIndirect = new GrowableBuffer(Session, "icicle.particles.indirect", storage | GpuBufferUsage.Indirect);
        _bufConfigs = new GrowableBuffer(Session, "icicle.particles.configs", storage);
        _bufEvents = new GrowableBuffer(Session, "icicle.particles.events", storage);
        _bufDispatchUniforms = new GrowableBuffer(Session, "icicle.particles.dispatchUniforms", GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst);

        GrowArena(Math.Max(64, options.InitialParticleCapacity), Math.Max(8, options.InitialEmitters));

        _simFrameUniform = Session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.particles.simFrameUniform",
            Size = 16,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        _controlUniforms = Session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.particles.controlUniforms",
            Size = 16 * EmitterDispatchStride,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        _forceFieldsBuf = Session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.particles.forceFields",
            Size = MaxForceFields * ForceFieldBytes,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
        });
        _dummySdfUniform = Session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.particles.dummySdfUniform",
            Size = 96,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        _dummySdfTex = Session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.particles.dummySdfTex",
            Format = GpuTextureFormat.Rgba16Float,
            Size = new GpuExtent3D(1, 1, 1),
            Dimension = GpuTextureDimension.D3,
            Usage = GpuTextureUsage.TextureBinding,
        });
        _sdfSampler = device.CreateSampler(new GpuSamplerDescriptor
        {
            Label = "icicle.particles.sdfSampler",
            MagFilter = GpuFilterMode.Linear,
            MinFilter = GpuFilterMode.Linear,
            AddressModeU = GpuAddressMode.ClampToEdge,
            AddressModeV = GpuAddressMode.ClampToEdge,
            AddressModeW = GpuAddressMode.ClampToEdge,
        });
        _depthCollisionUniform = Session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.particles.depthCollisionUniform",
            Size = DepthColUniformBytes,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        _dummyDepthTex = Session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.particles.dummyDepthTex",
            Format = GpuTextureFormat.Depth32Float,
            Size = new GpuExtent3D(1, 1, 1),
            Usage = GpuTextureUsage.TextureBinding,
        });

        var libs = new ShaderLibraries();
        libs.Add(CommonLibrary);
        libs.Add(GlobalSdfLocalLibrary);
        libs.Add(ComputeLibrary);
        ShaderSource Link(string root) => libs.Link(root, tier, device.Features);

        _controlGroupLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.control.g0",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform, HasDynamicOffset = true } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 2, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 3, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
                new() { Binding = 4, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
            ],
        });
        _simGroup0Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.sim.g0",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 2, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 3, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
                new() { Binding = 4, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
                new() { Binding = 5, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
                new() { Binding = 6, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } },
            ],
        });
        _sdfGroup1Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.sim.g1",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D3 } },
                new() { Binding = 2, Visibility = GpuShaderStage.Compute, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering } },
            ],
        });
        _dispatchGroup2Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.sim.g2",
            Entries = [new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform, HasDynamicOffset = true } }],
        });
        _depthGroup3Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.sim.g3",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth, ViewDimension = GpuTextureViewDimension.D2 } },
            ],
        });

        using var dummySdfView = _dummySdfTex.CreateView(new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D3 });
        _dummySdfGroup = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "icicle.particles.dummySdfGroup",
            Layout = _sdfGroup1Layout,
            Entries =
            [
                GpuBindGroupEntry.FromBuffer(0, _dummySdfUniform),
                GpuBindGroupEntry.FromTextureView(1, dummySdfView),
                GpuBindGroupEntry.FromSampler(2, _sdfSampler),
            ],
        });
        using var dummyDepthView = _dummyDepthTex.CreateView();
        _dummyDepthGroup = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "icicle.particles.dummyDepthGroup",
            Layout = _depthGroup3Layout,
            Entries =
            [
                GpuBindGroupEntry.FromBuffer(0, _depthCollisionUniform),
                GpuBindGroupEntry.FromTextureView(1, dummyDepthView),
            ],
        });

        var controlPipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.particles.controlLayout",
            BindGroupLayouts = [_controlGroupLayout],
        });
        var simPipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.particles.simLayout",
            BindGroupLayouts = [_simGroup0Layout, _sdfGroup1Layout, _dispatchGroup2Layout, _depthGroup3Layout],
        });
        _pipeLayouts = [controlPipeLayout, simPipeLayout];

        _pipePrepareSpawn = Session.Pipelines.Compute(
            $"icicle.particles.prepare_spawn/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sim::control"), new ComputePipelineState { Layout = controlPipeLayout, Compute = new ComputeStageState { EntryPoint = "prepare_spawn" } }));
        _pipePrepareSim = Session.Pipelines.Compute(
            $"icicle.particles.prepare_sim/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sim::control"), new ComputePipelineState { Layout = controlPipeLayout, Compute = new ComputeStageState { EntryPoint = "prepare_sim" } }));
        _pipeFinalize = Session.Pipelines.Compute(
            $"icicle.particles.finalize_indirect/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sim::control"), new ComputePipelineState { Layout = controlPipeLayout, Compute = new ComputeStageState { EntryPoint = "finalize_indirect" } }));
        _pipeInitDead = Session.Pipelines.Compute(
            $"icicle.particles.init_dead/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sim::sim"), new ComputePipelineState { Layout = simPipeLayout, Compute = new ComputeStageState { EntryPoint = "init_dead" } }));
        _pipeSpawn = Session.Pipelines.Compute(
            $"icicle.particles.spawn/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sim::sim"), new ComputePipelineState { Layout = simPipeLayout, Compute = new ComputeStageState { EntryPoint = "spawn" } }));
        _pipeSimulate = Session.Pipelines.Compute(
            $"icicle.particles.simulate/{tier}",
            new ComputePipelineRequest(() => Link("icicle_particles_sim::sim"), new ComputePipelineState { Layout = simPipeLayout, Compute = new ComputeStageState { EntryPoint = "simulate" } }));
        _allPipelines = [_pipePrepareSpawn, _pipePrepareSim, _pipeFinalize, _pipeInitDead, _pipeSpawn, _pipeSimulate];

        Feature = new DelegateFrameFeature(
            "icicle.particles.simulate",
            after: ["icicle.gi"],
            publishes:
            [
                PublishedResources.ParticlePool,
                PublishedResources.ParticleLists,
                PublishedResources.ParticleCounters,
                PublishedResources.ParticleIndirect,
                PublishedResources.ParticleConfigs,
                PublishedResources.ParticleDepthHistory,
            ],
            setup: SetupSimulate);
    }

    private static ulong[] ArenaSizes(int particles, int emitters) =>
    [
        (ulong)particles * ParticleBytes,
        (ulong)particles * 3UL * 4UL,
        (ulong)emitters * EmitterCounterBytes,
        (ulong)emitters * EmitterIndirectBytes,
        (ulong)emitters * EmitterConfigBytes,
        (ulong)emitters * EventsPerEmitter * SubEmitterEventBytes,
        (ulong)emitters * EmitterDispatchStride,
    ];

    private void GrowArena(int nextParticles, int nextEmitters)
    {
        var sizes = ArenaSizes(nextParticles, nextEmitters);
        GrowableBuffer[] bufs = [_bufParticles, _bufLists, _bufCounters, _bufIndirect, _bufConfigs, _bufEvents, _bufDispatchUniforms];
        for (var i = 0; i < bufs.Length; i++)
        {
            if (sizes[i] <= bufs[i].Size) continue;
            bufs[i].Grow(sizes[i], bufs[i] == _bufDispatchUniforms ? null : GrowableBuffer.KeepContents);
        }
        if (nextParticles > _capParticles) _particleSpace.ExtendTo(nextParticles);
        if (nextEmitters > _capEmitters)
        {
            var words = EmitterDispatchStride / 4;
            var slots = new uint[nextEmitters * words];
            for (var i = 0; i < nextEmitters; i++) slots[i * words] = (uint)i;
            Session.Device.Queue.WriteBuffer(_bufDispatchUniforms.Buffer, 0, MemoryMarshal.AsBytes(slots.AsSpan()));

            var nextCfg = new byte[sizes[4]];
            if (_configCpu.Length > 0) Buffer.BlockCopy(_configCpu, 0, nextCfg, 0, _configCpu.Length);
            _configCpu = nextCfg;
            _configsDirty = true;
            for (var i = nextEmitters - 1; i >= _capEmitters; i--) _freeEmitterSlots.Push(i);
        }
        _capParticles = nextParticles;
        _capEmitters = nextEmitters;
    }

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> if the device or budget cannot accommodate <paramref name="requested"/> particles.</summary>
    public ParticleEmitterHandle Allocate(int requested)
    {
        var count = Math.Max(1, requested);
        ReadOnlySpan<int> cur = [_capParticles, _capEmitters];
        ReadOnlySpan<int> need = [_particleSpace.EndToFit(count), _activeEmitters.Count + 1];
        var grown = GrowableBuffer.GrownCapacity(cur, need, c =>
            GrowableBuffer.StorageRefusal(Session, "The particle arena", ArenaSizes(c[0], c[1]), _budget));
        if (grown is not null) GrowArena(grown[0], grown[1]);

        var slot = _freeEmitterSlots.Pop();
        var particleBase = _particleSpace.Allocate(count);
        var handle = new ParticleEmitterHandle(slot, particleBase, count);
        _activeEmitters[slot] = new EmitterSlotState(handle);
        _activeBySlot = null;
        return handle;
    }

    public void Free(ParticleEmitterHandle handle)
    {
        if (!_activeEmitters.Remove(handle.EmitterSlot)) return;
        _activeBySlot = null;
        _particleSpace.Free(handle.ParticleBase, handle.Capacity);
        _freeEmitterSlots.Push(handle.EmitterSlot);
        Array.Clear(_configCpu, handle.EmitterSlot * EmitterConfigBytes, EmitterConfigBytes);
        _configsDirty = true;
    }

    public void SetEmitter(ParticleEmitterHandle handle, ParticleEmitterFrameParams p)
    {
        if (!_activeEmitters.TryGetValue(handle.EmitterSlot, out var slot)) return;
        slot.TopoDepth = p.Emitter.TopoDepth;
        var isRibbon = p.Emitter.Render.Mode == "ribbon";
        // Ribbon ring counters and alive/dead lists are not interchangeable, so a mode switch restarts the slot.
        var modeChanged = isRibbon != slot.IsRibbon;
        slot.IsRibbon = isRibbon;
        slot.HasDepthCollision = p.Emitter.Update.Collision.Mode == "depthBuffer";
        if (p.Reset || modeChanged)
        {
            slot.NeedsInit = true;
            slot.Unspawned = 0;
        }
        var unspawned = Math.Min(slot.Unspawned, handle.Capacity);
        slot.SpawnCount = p.SpawnCount + unspawned;
        PackEmitterConfig(
            MemoryMarshal.Cast<byte, float>(_configCpu.AsSpan()),
            MemoryMarshal.Cast<byte, uint>(_configCpu.AsSpan()),
            handle.EmitterSlot * (EmitterConfigBytes / 4),
            handle,
            p with { SpawnCount = slot.SpawnCount, SpawnSeqBase = p.SpawnSeqBase - unspawned });
        _configsDirty = true;
        _pendingSim = true;
    }

    public void SetDepthHistoryCamera(DepthHistoryCamera? camera) => _currentDepthCamera = camera;

    public void SetForceFields(IReadOnlyList<ParticleForceFieldInput> fields)
    {
        var count = Math.Min(fields.Count, MaxForceFields);
        _forceFieldCount = count;
        for (var i = 0; i < count; i++)
        {
            var f = fields[i];
            var o = i * (ForceFieldBytes / 4);
            _forceFieldsCpu[o + 0] = f.Position.X;
            _forceFieldsCpu[o + 1] = f.Position.Y;
            _forceFieldsCpu[o + 2] = f.Position.Z;
            _forceFieldsCpu[o + 3] = f.Strength;
            var len = MathF.Sqrt(f.Direction.X * f.Direction.X + f.Direction.Y * f.Direction.Y + f.Direction.Z * f.Direction.Z);
            if (len == 0f) len = 1f;
            _forceFieldsCpu[o + 4] = f.Direction.X / len;
            _forceFieldsCpu[o + 5] = f.Direction.Y / len;
            _forceFieldsCpu[o + 6] = f.Direction.Z / len;
            _forceFieldsCpu[o + 7] = f.Radius;
            _forceFieldsCpu[o + 8] = f.HalfExtents.X;
            _forceFieldsCpu[o + 9] = f.HalfExtents.Y;
            _forceFieldsCpu[o + 10] = f.HalfExtents.Z;
            _forceFieldsCpu[o + 11] = f.Falloff;
            _forceFieldsCpu[o + 12] = ForceKindIndex(f.Kind);
            _forceFieldsCpu[o + 13] = ForceShapeIndex(f.Shape);
            _forceFieldsCpu[o + 14] = f.Frequency;
            _forceFieldsCpu[o + 15] = 0f;
        }
        _forceFieldsDirty = true;
    }

    private bool AnyDepthCollision()
    {
        foreach (var s in _activeEmitters.Values)
            if (s.HasDepthCollision) return true;
        return false;
    }

    private void SetupSimulate(IGraphBuilder graph)
    {
        if (_activeEmitters.Count == 0)
        {
            _activeDepthTarget = null;
            return;
        }

        var depthCam = AnyDepthCollision() && _currentDepthCamera is { Width: > 0, Height: > 0 } c ? c : null;
        GraphTexture? prevDepthH = null;
        DepthHistoryCamera? prevDepthCamera = null;
        if (depthCam is not null)
        {
            var hist = graph.History(
                PublishedResources.ParticleDepthHistory,
                new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.Depth32Float,
                    Size = [(uint)depthCam.Width, (uint)depthCam.Height],
                },
                depthCam);
            prevDepthH = hist.Previous;
            prevDepthCamera = hist.HasState ? hist.State : null;
            _activeDepthTarget = new DepthHistoryTarget(depthCam.ViewId, depthCam.Width, depthCam.Height);
            graph.Publish(PublishedResources.ParticleDepthHistory, hist.Current);
        }
        else
        {
            _activeDepthTarget = null;
        }

        var particlesH = graph.ImportBuffer("particlePool", _bufParticles.Buffer);
        var listsH = graph.ImportBuffer("particleLists", _bufLists.Buffer);
        var countersH = graph.ImportBuffer("particleCounters", _bufCounters.Buffer);
        var indirectH = graph.ImportBuffer("particleIndirect", _bufIndirect.Buffer);
        var configsH = graph.ImportBuffer("particleConfigs", _bufConfigs.Buffer);
        var eventsH = graph.ImportBuffer("particleEvents", _bufEvents.Buffer);

        graph.Publish(PublishedResources.ParticlePool, particlesH);
        graph.Publish(PublishedResources.ParticleLists, listsH);
        graph.Publish(PublishedResources.ParticleCounters, countersH);
        graph.Publish(PublishedResources.ParticleIndirect, indirectH);
        graph.Publish(PublishedResources.ParticleConfigs, configsH);

        if (!_pendingSim) return;
        _pendingSim = false;

        Array.Clear(_depthColCpu);
        if (prevDepthCamera is not null)
        {
            Array.Copy(prevDepthCamera.ClipFromWorld, 0, _depthColCpu, 0, 16);
            Array.Copy(prevDepthCamera.WorldFromClip, 0, _depthColCpu, 16, 16);
            _depthColCpu[32] = prevDepthCamera.CameraPos.X;
            _depthColCpu[33] = prevDepthCamera.CameraPos.Y;
            _depthColCpu[34] = prevDepthCamera.CameraPos.Z;
            _depthColCpu[35] = 1f;
            _depthColCpu[36] = prevDepthCamera.Width;
            _depthColCpu[37] = prevDepthCamera.Height;
            _depthColCpu[38] = prevDepthCamera.IsOrtho ? 1f : 0f;
            _depthColCpu[39] = 0f;
            _depthColCpu[40] = prevDepthCamera.CameraForward.X;
            _depthColCpu[41] = prevDepthCamera.CameraForward.Y;
            _depthColCpu[42] = prevDepthCamera.CameraForward.Z;
            _depthColCpu[43] = 0f;
        }
        var queue = Session.Device.Queue;
        queue.WriteBuffer(_depthCollisionUniform, 0, MemoryMarshal.AsBytes(_depthColCpu.AsSpan()));

        var sdfTexH = graph.TryPublished<GraphTexture>(PublishedResources.GlobalSdf);
        var sdfUniformH = graph.TryPublished<GraphBuffer>(PublishedResources.GlobalSdfUniforms);

        var activeList = _activeBySlot ??= [.. _activeEmitters.Values.OrderBy(static s => s.Handle.EmitterSlot)];
        var maxSlotPlus1 = (activeList.Length > 0 ? activeList[^1].Handle.EmitterSlot : 0) + 1;
        var maxDepth = 0;
        foreach (var s in activeList)
            if (s.TopoDepth > maxDepth) maxDepth = s.TopoDepth;
        var depthCount = Math.Min(maxDepth + 1, 16);

        if (_configsDirty)
        {
            queue.WriteBuffer(_bufConfigs.Buffer, 0, _configCpu.AsSpan(0, maxSlotPlus1 * EmitterConfigBytes));
            _configsDirty = false;
        }
        if (_forceFieldsDirty)
        {
            if (_forceFieldCount > 0)
            {
                queue.WriteBuffer(
                    _forceFieldsBuf,
                    0,
                    MemoryMarshal.AsBytes(_forceFieldsCpu.AsSpan(0, _forceFieldCount * (ForceFieldBytes / 4))));
            }
            _forceFieldsDirty = false;
        }

        ReadOnlySpan<uint> simFrameData = [(uint)maxSlotPlus1, (uint)_forceFieldCount, 0u, 0u];
        queue.WriteBuffer(_simFrameUniform, 0, MemoryMarshal.AsBytes(simFrameData));

        var ctrlData = _ctrlCpu.AsSpan(0, depthCount * (EmitterDispatchStride / 4));
        for (var d = 0; d < depthCount; d++)
        {
            var w = d * (EmitterDispatchStride / 4);
            ctrlData[w] = (uint)maxSlotPlus1;
            ctrlData[w + 1] = (uint)d;
        }
        queue.WriteBuffer(_controlUniforms, 0, MemoryMarshal.AsBytes(ctrlData));

        var reads = new List<GraphAccess>(6)
        {
            GraphAccess.Read(configsH, GraphBufferUsage.Storage),
            GraphAccess.Read(indirectH, GraphBufferUsage.Indirect),
        };
        if (sdfTexH is { } st) reads.Add(GraphAccess.Read(st, GraphTextureUsage.Sampled));
        if (sdfUniformH is { } su) reads.Add(GraphAccess.Read(su, GraphBufferUsage.Uniform));
        if (prevDepthH is { } pd) reads.Add(GraphAccess.Read(pd, GraphTextureUsage.Sampled));

        var device = Session.Device;
        graph.ComputePass(
            "particles.simulate",
            new PassDeclaration
            {
                Reads = reads,
                Writes =
                [
                    GraphAccess.Write(particlesH, GraphBufferUsage.Storage),
                    GraphAccess.Write(listsH, GraphBufferUsage.Storage),
                    GraphAccess.Write(countersH, GraphBufferUsage.Storage),
                    GraphAccess.Write(indirectH, GraphBufferUsage.Storage),
                    GraphAccess.Write(eventsH, GraphBufferUsage.Storage),
                ],
            },
            (pass, res) =>
            {
                var pPrepSpawn = _pipePrepareSpawn.Pipeline;
                var pPrepSim = _pipePrepareSim.Pipeline;
                var pFinalize = _pipeFinalize.Pipeline;
                var pInit = _pipeInitDead.Pipeline;
                var pSpawn = _pipeSpawn.Pipeline;
                var pSim = _pipeSimulate.Pipeline;
                if (pPrepSpawn is null || pPrepSim is null || pFinalize is null || pInit is null || pSpawn is null || pSim is null)
                {
                    foreach (var slot in activeList) slot.Unspawned = slot.SpawnCount;
                    return;
                }

                var pBuf = res.Buffer(particlesH);
                var lBuf = res.Buffer(listsH);
                var cBuf = res.Buffer(countersH);
                var iBuf = res.Buffer(indirectH);
                var cfgBuf = res.Buffer(configsH);
                var evBuf = res.Buffer(eventsH);

                using var controlGroup = device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.particles.control.bg",
                    Layout = _controlGroupLayout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, _controlUniforms, 0, 16),
                        GpuBindGroupEntry.FromBuffer(1, cfgBuf),
                        GpuBindGroupEntry.FromBuffer(2, pBuf),
                        GpuBindGroupEntry.FromBuffer(3, cBuf),
                        GpuBindGroupEntry.FromBuffer(4, iBuf),
                    ],
                });
                using var simGroup0 = device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.particles.sim.bg0",
                    Layout = _simGroup0Layout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, _simFrameUniform),
                        GpuBindGroupEntry.FromBuffer(1, cfgBuf),
                        GpuBindGroupEntry.FromBuffer(2, _forceFieldsBuf),
                        GpuBindGroupEntry.FromBuffer(3, pBuf),
                        GpuBindGroupEntry.FromBuffer(4, lBuf),
                        GpuBindGroupEntry.FromBuffer(5, cBuf),
                        GpuBindGroupEntry.FromBuffer(6, evBuf),
                    ],
                });
                IGpuBindGroup? ownedSdfGroup = null;
                var sdfGroup1 = sdfTexH is { } sTex && sdfUniformH is { } sUni
                    ? (ownedSdfGroup = device.CreateBindGroup(new GpuBindGroupDescriptor
                    {
                        Label = "icicle.particles.sdf.bg1",
                        Layout = _sdfGroup1Layout,
                        Entries =
                        [
                            GpuBindGroupEntry.FromBuffer(0, res.Buffer(sUni)),
                            GpuBindGroupEntry.FromTextureView(1, res.TrackTransient(res.Texture(sTex).CreateView(new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D3 }))),
                            GpuBindGroupEntry.FromSampler(2, _sdfSampler),
                        ],
                    }))
                    : _dummySdfGroup;
                using var dispatchGroup2 = device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.particles.dispatch.bg2",
                    Layout = _dispatchGroup2Layout,
                    Entries = [GpuBindGroupEntry.FromBuffer(0, _bufDispatchUniforms.Buffer, 0, 16)],
                });
                IGpuBindGroup? ownedDepthGroup = null;
                var depthGroup3 = prevDepthH is { } pTex
                    ? (ownedDepthGroup = device.CreateBindGroup(new GpuBindGroupDescriptor
                    {
                        Label = "icicle.particles.depth.bg3",
                        Layout = _depthGroup3Layout,
                        Entries =
                        [
                            GpuBindGroupEntry.FromBuffer(0, _depthCollisionUniform),
                            GpuBindGroupEntry.FromTextureView(1, res.Texture(pTex).CreateView()),
                        ],
                    }))
                    : _dummyDepthGroup;

                try
                {
                    Span<uint> dyn = stackalloc uint[1];
                    var boundSim = false;
                    foreach (var slot in activeList)
                    {
                        if (!slot.NeedsInit) continue;
                        if (!boundSim)
                        {
                            pass.SetPipeline(pInit);
                            pass.SetBindGroup(0, simGroup0);
                            pass.SetBindGroup(1, sdfGroup1);
                            pass.SetBindGroup(3, depthGroup3);
                            boundSim = true;
                        }
                        dyn[0] = (uint)(slot.Handle.EmitterSlot * EmitterDispatchStride);
                        pass.SetBindGroup(2, dispatchGroup2, dyn);
                        pass.DispatchWorkgroups((uint)((slot.Handle.Capacity + WorkgroupSize - 1) / WorkgroupSize));
                        slot.NeedsInit = false;
                    }

                    var ctrlWg = (uint)((maxSlotPlus1 + WorkgroupSize - 1) / WorkgroupSize);
                    for (var d = 0; d < depthCount; d++)
                    {
                        var anyAtDepth = false;
                        foreach (var s in activeList)
                            if (s.TopoDepth == d) { anyAtDepth = true; break; }
                        if (!anyAtDepth) continue;

                        dyn[0] = (uint)(d * EmitterDispatchStride);
                        pass.SetPipeline(pPrepSpawn);
                        pass.SetBindGroup(0, controlGroup, dyn);
                        pass.DispatchWorkgroups(ctrlWg);

                        pass.SetPipeline(pSpawn);
                        pass.SetBindGroup(0, simGroup0);
                        pass.SetBindGroup(1, sdfGroup1);
                        pass.SetBindGroup(3, depthGroup3);
                        foreach (var slot in activeList)
                        {
                            if (slot.TopoDepth != d) continue;
                            var e = slot.Handle.EmitterSlot;
                            dyn[0] = (uint)(e * EmitterDispatchStride);
                            pass.SetBindGroup(2, dispatchGroup2, dyn);
                            pass.DispatchWorkgroupsIndirect(iBuf, (ulong)(e * EmitterIndirectBytes + 32));
                        }

                        dyn[0] = (uint)(d * EmitterDispatchStride);
                        pass.SetPipeline(pPrepSim);
                        pass.SetBindGroup(0, controlGroup, dyn);
                        pass.DispatchWorkgroups(ctrlWg);

                        pass.SetPipeline(pSim);
                        pass.SetBindGroup(0, simGroup0);
                        pass.SetBindGroup(1, sdfGroup1);
                        pass.SetBindGroup(3, depthGroup3);
                        foreach (var slot in activeList)
                        {
                            if (slot.TopoDepth != d) continue;
                            var e = slot.Handle.EmitterSlot;
                            dyn[0] = (uint)(e * EmitterDispatchStride);
                            pass.SetBindGroup(2, dispatchGroup2, dyn);
                            pass.DispatchWorkgroupsIndirect(iBuf, (ulong)(e * EmitterIndirectBytes));
                        }
                    }

                    dyn[0] = 0u;
                    pass.SetPipeline(pFinalize);
                    pass.SetBindGroup(0, controlGroup, dyn);
                    pass.DispatchWorkgroups(ctrlWg);
                    foreach (var slot in activeList) slot.Unspawned = 0;
                }
                finally
                {
                    ownedSdfGroup?.Dispose();
                    ownedDepthGroup?.Dispose();
                }
            });

        graph.Output(countersH);
    }

    public async Task<ParticleCounterSnapshot> ReadCountersAsync(ParticleEmitterHandle handle)
    {
        var e = handle.EmitterSlot;
        var cTask = Session.ReadBufferAsync(_bufCounters.Buffer, (ulong)(e * EmitterCounterBytes), EmitterCounterBytes);
        var iTask = Session.ReadBufferAsync(_bufIndirect.Buffer, (ulong)(e * EmitterIndirectBytes), EmitterIndirectBytes);
        var cBytes = await cTask.ConfigureAwait(false);
        var iBytes = await iTask.ConfigureAwait(false);
        var c = MemoryMarshal.Cast<byte, uint>(cBytes);
        var ind = MemoryMarshal.Cast<byte, uint>(iBytes);
        return new ParticleCounterSnapshot(c[0], c[5], c[1], ind[4], ind[5], c[6]);
    }

    public async Task<ReadbackParticle[]> ReadParticlesAsync(ParticleEmitterHandle handle)
    {
        var snap = await ReadCountersAsync(handle).ConfigureAwait(false);
        if (snap.Alive == 0u) return [];
        var isRibbon = _activeEmitters.TryGetValue(handle.EmitterSlot, out var st) && st.IsRibbon;
        var pBase = handle.ParticleBase;
        var cap = handle.Capacity;

        var indices = new uint[snap.Alive];
        if (isRibbon)
        {
            var cBytes = await Session.ReadBufferAsync(_bufCounters.Buffer, (ulong)(handle.EmitterSlot * EmitterCounterBytes), EmitterCounterBytes).ConfigureAwait(false);
            var head = MemoryMarshal.Cast<byte, uint>(cBytes)[7];
            for (var i = 0; i < indices.Length; i++)
                indices[i] = (uint)(pBase + (int)((head + (uint)i) % (uint)cap));
        }
        else
        {
            var listOffset = (ulong)(3 * pBase + (snap.PingPong == 0u ? cap : 2 * cap)) * 4UL;
            var listBytes = await Session.ReadBufferAsync(_bufLists.Buffer, listOffset, snap.Alive * 4UL).ConfigureAwait(false);
            MemoryMarshal.Cast<byte, uint>(listBytes).CopyTo(indices);
        }

        var rawBytes = await Session.ReadBufferAsync(_bufParticles.Buffer, (ulong)pBase * ParticleBytes, (ulong)cap * ParticleBytes).ConfigureAwait(false);
        var rawF32 = MemoryMarshal.Cast<byte, float>(rawBytes);
        var rawU32 = MemoryMarshal.Cast<byte, uint>(rawBytes);
        var outArr = new ReadbackParticle[indices.Length];
        for (var i = 0; i < indices.Length; i++)
        {
            var local = (int)indices[i] - pBase;
            var w = local * 16;
            outArr[i] = new ReadbackParticle(
                rawF32[w + 0], rawF32[w + 1], rawF32[w + 2], rawF32[w + 3],
                rawF32[w + 4], rawF32[w + 5], rawF32[w + 6], rawF32[w + 7],
                rawF32[w + 8], rawF32[w + 9], rawF32[w + 10], rawF32[w + 11],
                rawF32[w + 12], rawF32[w + 13], rawF32[w + 14], rawU32[w + 15]);
        }
        Array.Sort(outArr, static (a, b) => (a.SeedRibbon & 0xfffffu).CompareTo(b.SeedRibbon & 0xfffffu));
        return outArr;
    }

    public async Task ReadyAsync()
    {
        await Session.Pipelines.ReadyAsync().ConfigureAwait(false);
        foreach (var p in _allPipelines)
        {
            if (p.Status == PipelineStatus.Failed)
            {
                var msg = string.Join("\n", p.Diagnostics.Select(static d => d.Message));
                throw new InvalidOperationException($"Particle compute pipeline failed: {msg}");
            }
        }
    }

    public void Dispose()
    {
        _bufParticles.Dispose();
        _bufLists.Dispose();
        _bufCounters.Dispose();
        _bufIndirect.Dispose();
        _bufConfigs.Dispose();
        _bufEvents.Dispose();
        _bufDispatchUniforms.Dispose();
        _simFrameUniform.Destroy();
        _simFrameUniform.Dispose();
        _controlUniforms.Destroy();
        _controlUniforms.Dispose();
        _forceFieldsBuf.Destroy();
        _forceFieldsBuf.Dispose();
        _dummySdfUniform.Destroy();
        _dummySdfUniform.Dispose();
        _dummySdfTex.Destroy();
        _dummySdfTex.Dispose();
        _sdfSampler.Dispose();
        _depthCollisionUniform.Destroy();
        _depthCollisionUniform.Dispose();
        _dummyDepthTex.Destroy();
        _dummyDepthTex.Dispose();
        _dummySdfGroup.Dispose();
        _dummyDepthGroup.Dispose();
        _controlGroupLayout.Dispose();
        _simGroup0Layout.Dispose();
        _sdfGroup1Layout.Dispose();
        _dispatchGroup2Layout.Dispose();
        _depthGroup3Layout.Dispose();
        foreach (var layout in _pipeLayouts) layout.Dispose();
    }

    private static void PackEmitterConfig(
        Span<float> outF32,
        Span<uint> outU32,
        int o,
        ParticleEmitterHandle handle,
        ParticleEmitterFrameParams p)
    {
        var em = p.Emitter;
        outU32.Slice(o, EmitterConfigBytes / 4).Clear();

        for (var i = 0; i < 12; i++) outF32[o + i] = p.World[i];

        var isRibbon = em.Render.Mode == "ribbon";
        uint flags = 0;
        if (em.SimulationSpace == "local") flags |= FlagLocalSpace;
        if (em.Update.AlignToVelocity) flags |= FlagAlignToVelocity;
        if (em.Update.Collision.KillOnHit) flags |= FlagKillOnHit;
        if (em.Spawn.SubEmitter is { InheritColor: true }) flags |= FlagInheritColor;
        if (isRibbon) flags |= FlagIsRibbon;
        if (em.Init.ColorB is not null) flags |= FlagHasColorB;

        outU32[o + 12] = (uint)handle.ParticleBase;
        outU32[o + 13] = (uint)handle.Capacity;
        outU32[o + 14] = flags;
        outU32[o + 15] = p.Seed;

        outU32[o + 16] = (uint)Math.Max(0, p.SpawnCount);
        outU32[o + 17] = unchecked((uint)p.SpawnSeqBase);
        outU32[o + 18] = p.StepCount;
        outU32[o + 19] = (uint)(handle.EmitterSlot * EventsPerEmitter);

        for (var c = 0; c < VfxAsset.MaxSubEmittersPerSource; c++)
        {
            if (p.Children is not null && c < p.Children.Count)
            {
                var link = p.Children[c];
                outU32[o + 20 + c] = (uint)link.ChildHandle.EmitterSlot;
                var trig = link.Trigger == "onCollision" ? 1u : 0u;
                outU32[o + 24 + c] = (trig << 16) | ((uint)link.Count & 0xffffu);
            }
            else
            {
                outU32[o + 20 + c] = 0xffffffffu;
                outU32[o + 24 + c] = 0u;
            }
        }

        var sizeCurve = VfxAsset.BakeSizeCurve(em.Update.SizeOverLife);
        var colorCurve = VfxAsset.BakeColorCurve(em.Update.ColorOverLife);
        var fbCols = (uint)Math.Clamp(em.Render.Flipbook[0], 1, 255);
        var fbRows = (uint)Math.Clamp(em.Render.Flipbook[1], 1, 255);
        var curveCounts =
            ((uint)sizeCurve.Count & 0xffu) |
            (((uint)colorCurve.Count & 0xffu) << 8) |
            ((fbCols & 0xffu) << 16) |
            ((fbRows & 0xffu) << 24);

        outU32[o + 28] = RenderModeIndex(em.Render.Mode);
        outU32[o + 29] = (uint)p.DrawVertexCount;
        outU32[o + 30] = (uint)Math.Max(1, p.ClusterCount);
        outU32[o + 31] = curveCounts;

        outU32[o + 32] = ShapeIndex(em.Shape.Kind);
        outU32[o + 33] = LocalForceIndex(em.Update.LocalForce.Kind);
        outU32[o + 34] = CollisionIndex(em.Update.Collision.Mode);
        outU32[o + 35] = p.TextureHandle;

        outF32[o + 36] = (float)em.Shape.Radius;
        outF32[o + 37] = (float)em.Shape.Angle;
        outF32[o + 38] = (float)em.Shape.Thickness;
        outF32[o + 39] = (float)(em.Spawn.SubEmitter?.InheritVelocity ?? 0.0);

        outF32[o + 40] = (float)em.Shape.HalfExtents[0];
        outF32[o + 41] = (float)em.Shape.HalfExtents[1];
        outF32[o + 42] = (float)em.Shape.HalfExtents[2];
        outF32[o + 43] = MathF.Max(0f, p.Dt);

        outF32[o + 44] = (float)em.Shape.Offset[0];
        outF32[o + 45] = (float)em.Shape.Offset[1];
        outF32[o + 46] = (float)em.Shape.Offset[2];
        outF32[o + 47] = EventsPerEmitter;

        outF32[o + 48] = (float)em.Init.Lifetime[0];
        outF32[o + 49] = (float)em.Init.Lifetime[1];
        outF32[o + 50] = (float)em.Init.Speed[0];
        outF32[o + 51] = (float)em.Init.Speed[1];

        outF32[o + 52] = (float)em.Init.Size[0];
        outF32[o + 53] = (float)em.Init.Size[1];
        outF32[o + 54] = (float)em.Init.Rotation[0];
        outF32[o + 55] = (float)em.Init.Rotation[1];

        outF32[o + 56] = (float)em.Init.AngularVelocity[0];
        outF32[o + 57] = (float)em.Init.AngularVelocity[1];
        outF32[o + 58] = (float)em.Init.FlipbookFrame[0];
        outF32[o + 59] = (float)em.Init.FlipbookFrame[1];

        outF32[o + 60] = (float)em.Init.VelocityBias[0];
        outF32[o + 61] = (float)em.Init.VelocityBias[1];
        outF32[o + 62] = (float)em.Init.VelocityBias[2];
        outF32[o + 63] = (float)em.Update.Drag;

        for (var i = 0; i < 4; i++) outF32[o + 64 + i] = (float)em.Init.Color[i];
        var colB = em.Init.ColorB ?? em.Init.Color;
        for (var i = 0; i < 4; i++) outF32[o + 68 + i] = (float)colB[i];

        outF32[o + 72] = (float)em.Update.Gravity[0];
        outF32[o + 73] = (float)em.Update.Gravity[1];
        outF32[o + 74] = (float)em.Update.Gravity[2];
        outF32[o + 75] = (float)em.Update.Turbulence.Strength;

        outF32[o + 76] = (float)em.Update.Turbulence.Frequency;
        outF32[o + 77] = (float)em.Update.Turbulence.ScrollSpeed;
        outF32[o + 78] = (float)em.Update.FlipbookFps;
        outF32[o + 79] = (float)em.Update.FlipbookCycles;

        outF32[o + 80] = (float)em.Update.LocalForce.Center[0];
        outF32[o + 81] = (float)em.Update.LocalForce.Center[1];
        outF32[o + 82] = (float)em.Update.LocalForce.Center[2];
        outF32[o + 83] = (float)em.Update.LocalForce.Strength;

        outF32[o + 84] = (float)em.Update.LocalForce.Axis[0];
        outF32[o + 85] = (float)em.Update.LocalForce.Axis[1];
        outF32[o + 86] = (float)em.Update.LocalForce.Axis[2];
        outF32[o + 87] = (float)em.Update.LocalForce.Falloff;

        outF32[o + 88] = (float)em.Update.Collision.PlaneNormal[0];
        outF32[o + 89] = (float)em.Update.Collision.PlaneNormal[1];
        outF32[o + 90] = (float)em.Update.Collision.PlaneNormal[2];
        outF32[o + 91] = (float)em.Update.Collision.PlaneDistance;

        outF32[o + 92] = (float)em.Update.Collision.Bounce;
        outF32[o + 93] = (float)em.Update.Collision.Friction;
        outF32[o + 94] = (float)em.Update.Collision.Thickness;
        outF32[o + 95] = (float)em.Render.SoftParticleFade;

        outF32[o + 96] = (float)em.Render.VelocityStretch;
        outF32[o + 97] = (float)em.Render.MinStretchLength;
        outF32[o + 98] = (float)(em.Render.Ribbon?.Width ?? 0.15);
        outF32[o + 99] = BlendIndex(em.Render.Blend) + (em.Render.Lit ? 4u : 0u);

        for (var i = 0; i < 8; i++)
        {
            var s = sizeCurve.Stops[i];
            outF32[o + 100 + i * 2] = (float)s.Time;
            outF32[o + 100 + i * 2 + 1] = (float)s.Value;
        }
        for (var i = 0; i < 8; i++)
            outF32[o + 116 + i] = (float)colorCurve.Stops[i].Time;
        for (var i = 0; i < 8; i++)
        {
            var c = colorCurve.Stops[i];
            outF32[o + 124 + i * 4 + 0] = (float)c.R;
            outF32[o + 124 + i * 4 + 1] = (float)c.G;
            outF32[o + 124 + i * 4 + 2] = (float)c.B;
            outF32[o + 124 + i * 4 + 3] = (float)c.A;
        }

        outF32[o + 156] = (float)(em.Render.Ribbon?.UvTileLength ?? 1.0);
        outF32[o + 157] = em.Render.Ribbon?.UvMode == "tile" ? 1f : 0f;
        outF32[o + 158] = p.Elapsed;
        outF32[o + 159] = em.TopoDepth;

        outF32[o + 160] = (float)em.Render.Density;
        outF32[o + 161] = (float)em.Render.Anisotropy;
        outF32[o + 162] = (float)em.Render.SelfShadow;
        outF32[o + 163] = em.Render.Volumetric ? 1f : 0f;
    }

    private static uint ShapeIndex(string kind) => kind switch
    {
        "point" => 0u,
        "sphere" => 1u,
        "hemisphere" => 2u,
        "box" => 3u,
        "cone" => 4u,
        "circle" => 5u,
        _ => 6u,
    };

    private static uint LocalForceIndex(string kind) => kind switch
    {
        "attractor" => 1u,
        "vortex" => 2u,
        _ => 0u,
    };

    private static uint CollisionIndex(string mode) => mode switch
    {
        "plane" => 1u,
        "depthBuffer" => 2u,
        "globalSdf" => 3u,
        _ => 0u,
    };

    private static uint RenderModeIndex(string mode) => mode switch
    {
        "stretchedBillboard" => 1u,
        "horizontalBillboard" => 2u,
        "ribbon" => 3u,
        "mesh" => 4u,
        _ => 0u,
    };

    private static uint BlendIndex(string blend) => blend switch
    {
        "alpha" => 1u,
        "additive" => 2u,
        _ => 0u,
    };

    private static float ForceKindIndex(string kind) => kind switch
    {
        "wind" => 0f,
        "attractor" => 1f,
        "repulsor" => 2f,
        "vortex" => 3f,
        _ => 4f,
    };

    private static float ForceShapeIndex(string shape) => shape switch
    {
        "sphere" => 1f,
        "box" => 2f,
        _ => 0f,
    };
}
