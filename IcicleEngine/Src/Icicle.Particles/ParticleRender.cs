using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.Fog;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Particles;

public readonly record struct ParticleMeshBinding(
    int VertexBase,
    int StaticVertexBase,
    int FirstCluster,
    int ClusterCount);

public sealed record ParticleDrawEntry(
    ParticleEmitterHandle Handle,
    string RenderMode,
    string BlendMode,
    string SortMode = "none",
    ParticleMeshBinding? Mesh = null);

public sealed record ParticleRendererOptions
{
    public required GpuSession Session { get; init; }
    public required ParticleSimulator Simulator { get; init; }
    public required TexturePages Pages { get; init; }
    public required TextureTable Textures { get; init; }
    public GeometryPool? Geometry { get; init; }
    public required RenderViews Views { get; init; }
    public required IFrameInputs Frame { get; init; }
}

/// <summary>
/// 3D (<c>icicle.particles.render</c>) and 2D (<c>icicle.particles.render2d</c>) particle rendering features:
/// billboard, stretched/horizontal billboard, ribbon, and instanced mesh shaders with optional <c>ReactiveMask</c> MRT,
/// Reversed-Z soft particle fade, directional shadow sampling, DDGI volume GI, and GPU bitonic sorting.
/// </summary>
public sealed class ParticleRenderer : IDisposable
{
    private const int DrawUniformStride = ParticleSimulator.EmitterDispatchStride;

    private static readonly HashSet<ViewMode> SkipViewModes =
    [
        ViewMode.Normals,
        ViewMode.Depth,
        ViewMode.Instances,
        ViewMode.Clusters,
        ViewMode.Lod,
        ViewMode.Triangles,
        ViewMode.GiIrradiance,
        ViewMode.GiProbes,
        ViewMode.GlobalSdf,
        ViewMode.Lightmap,
        ViewMode.LightmapDensity,
        ViewMode.MotionVectors,
    ];

    private const string RenderCommonWesl = """
        import icicle_particles_common::{
          Particle, SortEntry, EmitterCountersRead, EmitterGpuConfig,
          PARTICLE_FLAG_LOCAL_SPACE, PARTICLE_FLAG_ALIGN_TO_VELOCITY,
          pcg_hash, sample_size_curve, sample_color_curve, transform_point, transform_vector
        };
        import icicle_texture::sample;
        import icicle_view::{View, hard_sun_shadow, in_fog, fog_volume_before};
        import icicle::gi::{set_hemisphere, set_volume_gi_context, irradiance};

        struct ParticleViewUniform {
          clip_from_world: mat4x4f,
          camera_pos: vec4f,
          camera_right: vec4f,
          camera_up: vec4f,
          inv_proj_zw: vec4f,
          sun_direction: vec4f,
          sun_color: vec4f,
          sky: vec4f,
          ground: vec4f,
          flags: vec4f,
        }

        struct EmitterDrawUniform {
          emitter_index: u32,
          mesh_vertex_base: u32,
          mesh_static_vertex_base: u32,
          mesh_first_cluster: u32,
          mesh_cluster_count: u32,
          unlit_override: u32,
          sort_offset: u32,
          pad1: u32,
        }

        @group(0) @binding(0) var<uniform> view: ParticleViewUniform;
        @group(0) @binding(1) var<storage, read> particles: array<Particle>;
        @group(0) @binding(2) var<storage, read> lists: array<u32>;
        @group(0) @binding(3) var<storage, read> configs: array<EmitterGpuConfig>;
        @group(0) @binding(4) var<storage, read> counters: array<EmitterCountersRead>;
        @group(0) @binding(6) var scene_depth: texture_depth_2d;
        @group(0) @binding(7) var shadow_map: texture_depth_2d_array;
        @group(0) @binding(8) var shadow_sampler: sampler_comparison;
        @group(0) @binding(13) var shadow_pages: texture_2d<u32>;
        @group(0) @binding(9) var<storage, read> sort_entries: array<SortEntry>;
        @group(0) @binding(10) var<uniform> scene_view: View;
        @group(0) @binding(11) var fog_volume: texture_2d_array<f32>;
        @group(0) @binding(12) var fog_sampler: sampler;

        @group(2) @binding(0) var<uniform> draw_em: EmitterDrawUniform;

        struct Varyings {
          @builtin(position) clip: vec4f,
          @location(0) world: vec3f,
          @location(1) normal: vec3f,
          @location(2) uv: vec2f,
          @location(3) color: vec4f,
          @location(4) quad_uv: vec2f,
          @location(5) @interpolate(flat) emitter_index: u32,
          // Looked up at the corners: the fragment stage has no sampled texture left.
          @location(6) fog_in_volume: vec4f,
        }

        fn fog_before_corner(world: vec3f) -> vec4f {
          return fog_volume_before(scene_view, fog_volume, fog_sampler, world);
        }

        fn resolve_particle_slot(particle_idx: u32) -> vec2u {
          if (draw_em.sort_offset != 0xffffffffu) {
            let entry = sort_entries[draw_em.sort_offset + particle_idx];
            if (entry.key == 0xffffffffu) { return vec2u(0xffffffffu, 0u); }
            return vec2u(entry.emitter, entry.slot);
          }
          let e = draw_em.emitter_index;
          let cnt = counters[e];
          if (particle_idx >= cnt.alive_in) { return vec2u(0xffffffffu, 0u); }
          let cfg0 = configs[e];
          let base = cfg0.pool.x;
          let cap = cfg0.pool.y;
          let alive_base = select(3u * base + cap, 3u * base + 2u * cap, cnt.ping_pong != 0u);
          return vec2u(e, lists[alive_base + particle_idx]);
        }

        fn flipbook_uv(cfg: EmitterGpuConfig, base_uv: vec2f, age: f32, life: f32, seed: u32) -> vec2f {
          let cols = max((cfg.render_u.w >> 16u) & 0xffu, 1u);
          let rows = max((cfg.render_u.w >> 24u) & 0xffu, 1u);
          let total = cols * rows;
          if (total <= 1u) { return base_uv; }

          let f_min = cfg.init_ang_fb.z;
          let f_max = cfg.init_ang_fb.w;
          let r0 = f32(pcg_hash(seed ^ 0x45d9f3bu) >> 8u) * (1.0 / 16777216.0);
          var frame = mix(f_min, f_max, r0);
          if (cfg.turb_fb.z > 0.0) {
            frame += age * cfg.turb_fb.z;
          } else if (cfg.turb_fb.w > 0.0) {
            frame += (age / max(life, 1e-4)) * cfg.turb_fb.w * f32(total);
          }
          let idx = u32(max(floor(frame), 0.0)) % total;
          let col = idx % cols;
          let row = idx / cols;
          let cell = vec2f(1.0 / f32(cols), 1.0 / f32(rows));
          return (vec2f(f32(col), f32(row)) + base_uv) * cell;
        }

        fn linear_depth(ndc_z: f32) -> f32 {
          let vz = view.inv_proj_zw.x * ndc_z + view.inv_proj_zw.y;
          let vw = view.inv_proj_zw.z * ndc_z + view.inv_proj_zw.w;
          return -vz / max(abs(vw), 1e-6) * sign(vw);
        }

        fn soft_fade(frag_pos: vec4f, fade_dist: f32) -> f32 {
          if (fade_dist <= 0.0 || view.flags.x < 0.5) { return 1.0; }
          let dims = textureDimensions(scene_depth);
          let px = clamp(vec2i(frag_pos.xy), vec2i(0), vec2i(dims) - vec2i(1));
          let scene_z = textureLoad(scene_depth, px, 0);
          if (scene_z <= 0.0) { return 1.0; }
          let delta = linear_depth(scene_z) - linear_depth(frag_pos.z);
          return saturate(delta / fade_dist);
        }

        fn particle_sun_shadow(world: vec3f, n: vec3f) -> f32 {
          if (view.flags.y < 0.5) { return 1.0; }
          return hard_sun_shadow(scene_view, shadow_map, shadow_pages, shadow_sampler, world, n);
        }

        fn hg_phase(cos_theta: f32, g: f32) -> f32 {
          let g2 = g * g;
          let denom = max(1.0 + g2 - 2.0 * g * cos_theta, 0.05);
          return min((1.0 - g2) / pow(denom, 1.5), 6.0);
        }

        fn particle_color(in: Varyings, is_mesh: bool) -> vec4f {
          let cfg = configs[in.emitter_index];
          let tex_handle = cfg.shape_meta.w;
          let uv_dx = dpdx(in.uv);
          let uv_dy = dpdy(in.uv);
          let is_ribbon = cfg.render_u.x == 3u;

          let p_quad = in.quad_uv * 2.0 - vec2f(1.0);
          let radial = select(length(p_quad), abs(p_quad.y), is_ribbon);
          let fallback_texel = select(
            vec4f(1.0, 1.0, 1.0, 1.0 - smoothstep(0.2, 1.0, radial)),
            vec4f(1.0),
            is_mesh,
          );
          let texel = select(fallback_texel, sample(tex_handle, in.uv, uv_dx, uv_dy), tex_handle != 0u);
          let soft = soft_fade(in.clip, cfg.collision_params.w);
          let blend_kind = u32(cfg.render_params.w) & 3u;

          if (!is_mesh && cfg.volumetric_params.w > 0.5) {
            let r2 = radial * radial;
            if (r2 >= 1.0) { discard; }
            let sphere_thickness = sqrt(max(0.0, 1.0 - r2));
            let thickness = 2.0 * sphere_thickness * texel.a * in.color.a;
            let density = max(cfg.volumetric_params.x, 0.0);
            let optical_depth = thickness * density;
            let alpha = (1.0 - exp(-optical_depth)) * soft;
            if (alpha <= 1e-4) { discard; }

            var rgb = texel.rgb * in.color.rgb;
            if (draw_em.unlit_override == 0u) {
              let to_cam = normalize(view.camera_pos.xyz - in.world);
              let view_ray = -to_cam;
              let l_dir = normalize(view.sun_direction.xyz);
              let nx = select(p_quad.x, 0.0, is_ribbon);
              let sphere_n = normalize(view.camera_right.xyz * nx - view.camera_up.xyz * p_quad.y + to_cam * sphere_thickness);

              let cos_theta = dot(l_dir, view_ray);
              let g = clamp(cfg.volumetric_params.y, -0.9, 0.9);
              let phase = mix(hg_phase(cos_theta, -g * 0.35), hg_phase(cos_theta, g), 0.7);

              let ndl = dot(sphere_n, l_dir);
              let self_shadow = max(cfg.volumetric_params.z, 0.0);
              let sun_path = optical_depth * self_shadow * (0.65 - 0.55 * ndl);
              let beer = exp(-sun_path);
              let powder = mix(1.0, 1.0 - exp(-sun_path * 2.0), saturate(self_shadow) * 0.55 * saturate(-cos_theta * 0.5 + 0.5));
              let transmittance = max(beer * max(powder, 0.35), exp(-sun_path * 0.3) * 0.35);

              let shadow = particle_sun_shadow(in.world, sphere_n);
              let direct = view.sun_color.rgb * (transmittance * phase * shadow);

              set_hemisphere(view.sky.rgb, view.ground.rgb);
              set_volume_gi_context(in.world, sphere_n, to_cam);
              let core_ao = mix(1.0, exp(-optical_depth * self_shadow * 0.35), 0.6);
              let indirect = irradiance(sphere_n) * core_ao;
              rgb = rgb * (direct + indirect);
            }

            if (blend_kind == 2u) {
              return vec4f(rgb * alpha, 0.0);
            }
            return vec4f(rgb * alpha, alpha);
          }

          let base_col = texel * in.color;
          let alpha = base_col.a * soft;
          if (alpha <= 1e-4) { discard; }

          var rgb = base_col.rgb;
          let lit_flag = u32(cfg.render_params.w) >= 4u;
          if (lit_flag && draw_em.unlit_override == 0u) {
            let view_dir = normalize(view.camera_pos.xyz - in.world);
            var n = normalize(in.normal);
            if (!is_mesh) {
              let cam_fwd = normalize(view.camera_pos.xyz - in.world);
              n = normalize(view.camera_right.xyz * p_quad.x - view.camera_up.xyz * p_quad.y + cam_fwd * 0.7);
            }
            let l_dir = normalize(view.sun_direction.xyz);
            let wrap_ndl = saturate(dot(n, l_dir) * 0.5 + 0.5);
            let shadow = particle_sun_shadow(in.world, n);
            let direct = view.sun_color.rgb * (wrap_ndl * shadow);

            set_hemisphere(view.sky.rgb, view.ground.rgb);
            set_volume_gi_context(in.world, n, view_dir);
            let indirect = irradiance(n);
            rgb = rgb * (direct + indirect);
          }

          if (blend_kind == 2u) {
            return vec4f(rgb * alpha, 0.0);
          }
          return vec4f(rgb * alpha, alpha);
        }

        fn shade_particle(in: Varyings, is_mesh: bool) -> vec4f {
          let c = particle_color(in, is_mesh);
          let additive = (u32(configs[in.emitter_index].render_params.w) & 3u) == 2u;
          return vec4f(in_fog(scene_view, in.fog_in_volume, c.rgb, c.a, in.world, additive), c.a);
        }

        struct ParticleReactiveOut {
          @location(0) color: vec4f,
          @location(1) reactive: vec4f,
        }

        fn particle_reactive_value(c: vec4f) -> f32 {
          let luma = dot(max(c.rgb, vec3f(0.0)), vec3f(0.2126, 0.7152, 0.0722));
          return saturate(c.a * 0.9 + min(luma, 1.0) * 0.6);
        }
        """;

    private const string BillboardWesl = """
        import icicle_particles_render::{
          view, particles, configs, resolve_particle_slot, Varyings, flipbook_uv, shade_particle,
          ParticleReactiveOut, particle_reactive_value, fog_before_corner
        };
        import icicle_particles_common::{
          PARTICLE_FLAG_LOCAL_SPACE, sample_size_curve, sample_color_curve, transform_point, transform_vector
        };

        @vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) inst: u32) -> Varyings {
          var out: Varyings;
          let resolved = resolve_particle_slot(inst);
          if (resolved.x == 0xffffffffu) { return out; }
          let e = resolved.x;
          let slot = resolved.y;
          let cfg = configs[e];
          let p = particles[slot];

          let local_space = (cfg.pool.z & PARTICLE_FLAG_LOCAL_SPACE) != 0u;
          let world_pos = select(p.pos_age.xyz, transform_point(cfg, p.pos_age.xyz), local_space);
          let world_vel = select(p.vel_life.xyz, transform_vector(cfg, p.vel_life.xyz), local_space);

          let u = saturate(p.pos_age.w / max(p.vel_life.w, 1e-4));
          let sz = p.size * sample_size_curve(cfg, u);
          let col = p.color * sample_color_curve(cfg, u);

          var corners = array<vec2f, 6>(
            vec2f(-0.5, -0.5), vec2f(0.5, -0.5), vec2f(-0.5, 0.5),
            vec2f(-0.5, 0.5), vec2f(0.5, -0.5), vec2f(0.5, 0.5),
          );
          let c = corners[v % 6u];
          let q_uv = vec2f(c.x + 0.5, 0.5 - c.y);

          let mode = cfg.render_u.x;
          var axis_x = view.camera_right.xyz;
          var axis_y = view.camera_up.xyz;
          var half_w = sz;
          var half_h = sz;

          if (mode == 1u) {
            let speed = length(world_vel);
            let to_cam = normalize(view.camera_pos.xyz - world_pos);
            let vel_dir = select(view.camera_up.xyz, world_vel / speed, speed > 1e-4);
            let side_raw = cross(vel_dir, to_cam);
            let side_len = length(side_raw);
            axis_x = select(view.camera_right.xyz, side_raw / side_len, side_len > 1e-4);
            axis_y = vel_dir;
            half_h = max(sz + speed * cfg.render_params.x, cfg.render_params.y);
          } else if (mode == 2u) {
            let cr = cos(p.rotation);
            let sr = sin(p.rotation);
            axis_x = vec3f(cr, 0.0, sr);
            axis_y = vec3f(-sr, 0.0, cr);
          } else {
            let cr = cos(p.rotation);
            let sr = sin(p.rotation);
            axis_x = view.camera_right.xyz * cr + view.camera_up.xyz * sr;
            axis_y = -view.camera_right.xyz * sr + view.camera_up.xyz * cr;
          }

          let wp = world_pos + axis_x * (c.x * half_w) + axis_y * (c.y * half_h);
          out.clip = view.clip_from_world * vec4f(wp, 1.0);
          out.world = wp;
          out.fog_in_volume = fog_before_corner(wp);
          out.normal = normalize(view.camera_pos.xyz - wp);
          out.uv = flipbook_uv(cfg, q_uv, p.pos_age.w, p.vel_life.w, p.seed_ribbon);
          out.color = col;
          out.quad_uv = q_uv;
          out.emitter_index = e;
          return out;
        }

        @fragment fn fs(in: Varyings) -> @location(0) vec4f {
          return shade_particle(in, false);
        }

        @fragment fn fs_reactive(in: Varyings) -> ParticleReactiveOut {
          let c = shade_particle(in, false);
          return ParticleReactiveOut(c, vec4f(particle_reactive_value(c), 0.0, 0.0, 1.0));
        }
        """;

    private const string RibbonWesl = """
        import icicle_particles_render::{
          view, particles, configs, counters, draw_em, Varyings, shade_particle,
          ParticleReactiveOut, particle_reactive_value, fog_before_corner
        };
        import icicle_particles_common::{
          Particle, EmitterGpuConfig,
          PARTICLE_FLAG_LOCAL_SPACE, sample_size_curve, sample_color_curve, transform_point
        };

        fn ribbon_node(cfg: EmitterGpuConfig, head: u32, idx: u32) -> Particle {
          let slot = cfg.pool.x + ((head + idx) % cfg.pool.y);
          return particles[slot];
        }

        fn node_world(cfg: EmitterGpuConfig, p: Particle) -> vec3f {
          let local_space = (cfg.pool.z & PARTICLE_FLAG_LOCAL_SPACE) != 0u;
          return select(p.pos_age.xyz, transform_point(cfg, p.pos_age.xyz), local_space);
        }

        fn ribbon_side(tangent: vec3f, world_pos: vec3f) -> vec3f {
          let to_cam = normalize(view.camera_pos.xyz - world_pos);
          let c = cross(tangent, to_cam);
          let len = length(c);
          return select(view.camera_right.xyz, c / len, len > 1e-4);
        }

        @vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) inst: u32) -> Varyings {
          var out: Varyings;
          let e = draw_em.emitter_index;
          let cfg = configs[e];
          let cnt = counters[e];
          let ring_count = cnt.alive_in;
          if (ring_count < 2u || inst + 1u >= ring_count) { return out; }

          let head = cnt.ring_head;
          let i_prev = select(0u, inst - 1u, inst > 0u);
          let i_next = min(inst + 2u, ring_count - 1u);

          let p_prev = ribbon_node(cfg, head, i_prev);
          let p0 = ribbon_node(cfg, head, inst);
          let p1 = ribbon_node(cfg, head, inst + 1u);
          let p_next = ribbon_node(cfg, head, i_next);

          let w_prev = node_world(cfg, p_prev);
          let w0 = node_world(cfg, p0);
          let w1 = node_world(cfg, p1);
          let w_next = node_world(cfg, p_next);

          let t0_raw = w1 - w_prev;
          let t1_raw = w_next - w0;
          let t0 = select(vec3f(0.0, 1.0, 0.0), normalize(t0_raw), length(t0_raw) > 1e-5);
          let t1 = select(t0, normalize(t1_raw), length(t1_raw) > 1e-5);

          let side0 = ribbon_side(t0, w0);
          let side1 = ribbon_side(t1, w1);

          let u0 = saturate(p0.pos_age.w / max(p0.vel_life.w, 1e-4));
          let u1 = saturate(p1.pos_age.w / max(p1.vel_life.w, 1e-4));
          let base_w = cfg.render_params.z;
          let hw0 = 0.5 * base_w * sample_size_curve(cfg, u0);
          let hw1 = 0.5 * base_w * sample_size_curve(cfg, u1);
          let col0 = p0.color * sample_color_curve(cfg, u0);
          let col1 = p1.color * sample_color_curve(cfg, u1);

          var seg_u = array<f32, 6>(0.0, 1.0, 0.0, 0.0, 1.0, 1.0);
          var seg_s = array<f32, 6>(-1.0, -1.0, 1.0, 1.0, -1.0, 1.0);
          let along = seg_u[v % 6u];
          let across = seg_s[v % 6u];

          let wp = select(w0 + side0 * (across * hw0), w1 + side1 * (across * hw1), along > 0.5);
          let col = select(col0, col1, along > 0.5);

          let denom = max(f32(ring_count - 1u), 1.0);
          let uv_u_stretch = (f32(inst) + along) / denom;
          let uv_u_tile = (f32(inst) + along) / max(cfg.extra_params.x, 1e-4);
          let uv_u = select(uv_u_stretch, uv_u_tile, cfg.extra_params.y > 0.5);
          let uv_v = across * 0.5 + 0.5;

          out.clip = view.clip_from_world * vec4f(wp, 1.0);
          out.world = wp;
          out.fog_in_volume = fog_before_corner(wp);
          out.normal = normalize(view.camera_pos.xyz - wp);
          out.uv = vec2f(uv_u, uv_v);
          out.color = col;
          out.quad_uv = vec2f(along, uv_v);
          out.emitter_index = e;
          return out;
        }

        @fragment fn fs(in: Varyings) -> @location(0) vec4f {
          return shade_particle(in, false);
        }

        @fragment fn fs_reactive(in: Varyings) -> ParticleReactiveOut {
          let c = shade_particle(in, false);
          return ParticleReactiveOut(c, vec4f(particle_reactive_value(c), 0.0, 0.0, 1.0));
        }
        """;

    private const string MeshWesl = """
        import icicle_particles_render::{
          view, particles, configs, draw_em, resolve_particle_slot, Varyings, flipbook_uv, shade_particle,
          ParticleReactiveOut, particle_reactive_value, fog_before_corner
        };
        import icicle_particles_common::{
          PARTICLE_FLAG_LOCAL_SPACE, PARTICLE_FLAG_ALIGN_TO_VELOCITY,
          pcg_hash, sample_size_curve, sample_color_curve, transform_point, transform_vector
        };
        import icicle_geometry::{cluster, cluster_vertex, position, normal, uv};

        fn rodrigues(v: vec3f, axis: vec3f, angle: f32) -> vec3f {
          let c = cos(angle);
          let s = sin(angle);
          return v * c + cross(axis, v) * s + axis * dot(axis, v) * (1.0 - c);
        }

        fn deterministic_axis(seed: u32) -> vec3f {
          let h0 = f32(pcg_hash(seed ^ 0x13579bdfu) >> 8u) * (1.0 / 16777216.0);
          let h1 = f32(pcg_hash(seed ^ 0x2468ace0u) >> 8u) * (1.0 / 16777216.0);
          let z = h0 * 2.0 - 1.0;
          let r = sqrt(max(0.0, 1.0 - z * z));
          let phi = h1 * 6.2831853;
          return vec3f(r * cos(phi), z, r * sin(phi));
        }

        @vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) inst: u32) -> Varyings {
          var out: Varyings;
          let clusters = max(draw_em.mesh_cluster_count, 1u);
          let p_idx = inst / clusters;
          let resolved = resolve_particle_slot(p_idx);
          if (resolved.x == 0xffffffffu) { return out; }
          let e = resolved.x;
          let slot = resolved.y;
          let cfg = configs[e];

          let cluster_idx = draw_em.mesh_first_cluster + (inst % clusters);
          let c = cluster(cluster_idx);
          if (v / 3u >= c.triangle_count) { return out; }

          let p = particles[slot];

          let local_space = (cfg.pool.z & PARTICLE_FLAG_LOCAL_SPACE) != 0u;
          let world_pos = select(p.pos_age.xyz, transform_point(cfg, p.pos_age.xyz), local_space);
          let world_vel = select(p.vel_life.xyz, transform_vector(cfg, p.vel_life.xyz), local_space);

          let u = saturate(p.pos_age.w / max(p.vel_life.w, 1e-4));
          let sz = p.size * sample_size_curve(cfg, u);
          let col = p.color * sample_color_curve(cfg, u);

          let corner = cluster_vertex(c, v);
          let l_pos = position(draw_em.mesh_vertex_base + corner);
          let l_norm = normal(draw_em.mesh_vertex_base + corner);
          let l_uv = uv(draw_em.mesh_static_vertex_base + corner);

          var r_pos = l_pos;
          var r_norm = l_norm;
          let align_vel = (cfg.pool.z & PARTICLE_FLAG_ALIGN_TO_VELOCITY) != 0u;
          let speed = length(world_vel);
          if (align_vel && speed > 1e-4) {
            let fwd = world_vel / speed;
            let up_ref = select(vec3f(0.0, 1.0, 0.0), vec3f(1.0, 0.0, 0.0), abs(fwd.y) > 0.95);
            let right = normalize(cross(up_ref, fwd));
            let up = cross(fwd, right);
            r_pos = right * l_pos.x + up * l_pos.y + fwd * l_pos.z;
            r_norm = right * l_norm.x + up * l_norm.y + fwd * l_norm.z;
          } else {
            let axis = deterministic_axis(p.seed_ribbon);
            r_pos = rodrigues(l_pos, axis, p.rotation);
            r_norm = rodrigues(l_norm, axis, p.rotation);
          }

          let wp = world_pos + r_pos * sz;
          out.clip = view.clip_from_world * vec4f(wp, 1.0);
          out.world = wp;
          out.fog_in_volume = fog_before_corner(wp);
          out.normal = normalize(r_norm);
          out.uv = flipbook_uv(cfg, l_uv, p.pos_age.w, p.vel_life.w, p.seed_ribbon);
          out.color = col;
          out.quad_uv = l_uv;
          out.emitter_index = e;
          return out;
        }

        @fragment fn fs(in: Varyings) -> @location(0) vec4f {
          return shade_particle(in, true);
        }

        @fragment fn fs_reactive(in: Varyings) -> ParticleReactiveOut {
          let c = shade_particle(in, true);
          return ParticleReactiveOut(c, vec4f(particle_reactive_value(c), 0.0, 0.0, 1.0));
        }
        """;

    public static readonly ShaderLibrary Library = new(
        "icicle_particles_render",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = RenderCommonWesl,
            ["./billboard.wesl"] = BillboardWesl,
            ["./ribbon.wesl"] = RibbonWesl,
            ["./mesh.wesl"] = MeshWesl,
        });

    private static readonly GpuBlendState PremulBlend = new()
    {
        Color = new GpuBlendComponent { SrcFactor = GpuBlendFactor.One, DstFactor = GpuBlendFactor.OneMinusSrcAlpha },
        Alpha = new GpuBlendComponent { SrcFactor = GpuBlendFactor.One, DstFactor = GpuBlendFactor.OneMinusSrcAlpha },
    };

    private static readonly GpuBlendState ReactiveMaxBlend = new()
    {
        Color = new GpuBlendComponent { Operation = GpuBlendOperation.Max, SrcFactor = GpuBlendFactor.One, DstFactor = GpuBlendFactor.One },
        Alpha = new GpuBlendComponent { Operation = GpuBlendOperation.Max, SrcFactor = GpuBlendFactor.One, DstFactor = GpuBlendFactor.One },
    };

    private sealed record PlannedDraw(
        CachedPipeline<IGpuRenderPipeline> Pipeline,
        string Bucket,
        int EmitterSlot,
        ParticleMeshBinding? Mesh,
        int? SortBatchIndex);

    private readonly GpuSession _session;
    private readonly ParticleSimulator _simulator;
    private readonly TexturePages _pages;
    private readonly TextureTable _textures;
    private readonly GeometryPool? _geometry;
    private readonly RenderViews _views;
    private readonly IFrameInputs _frame;
    private readonly ParticleBitonicSorter _sorter;
    private readonly ShaderLibraries _libraries;
    private readonly IReadOnlyDictionary<string, int> _linkConstants = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["geometry_group"] = 0,
        ["geometry_binding"] = 5,
    };

    private readonly IGpuBindGroupLayout _renderGroup0Layout;
    private readonly IGpuBindGroupLayout _drawGroup2Layout;
    private readonly DdgiBindResources _giRes;
    private readonly IGpuPipelineLayout _pipelineLayout;
    private readonly IGpuSampler _shadowCompare;
    private readonly IGpuTexture _dummyDepth;
    private readonly IGpuTexture _dummyShadow;
    private readonly IGpuBuffer _dummyGeom;
    private readonly IGpuBuffer _dummyView;
    private readonly Dictionary<string, CachedPipeline<IGpuRenderPipeline>> _pipelines = new(StringComparer.Ordinal);

    private ParticleDrawEntry[] _drawList = [];

    public IViewFeature RenderFeature { get; }
    public IViewFeature Render2dFeature { get; }
    public int DrawsLastFrame { get; private set; }

    public ParticleRenderer(ParticleRendererOptions options)
    {
        _session = options.Session;
        _simulator = options.Simulator;
        _pages = options.Pages;
        _textures = options.Textures;
        _geometry = options.Geometry;
        _views = options.Views;
        _frame = options.Frame;
        _sorter = new ParticleBitonicSorter(_session);

        var device = _session.Device;
        _libraries = new ShaderLibraries();
        _libraries.Add(BuiltInShadingModels.IcicleLibrary);
        _libraries.Add(GeometryPool.Library);
        _libraries.Add(ViewUniform.Library);
        _libraries.Add(_pages.Library);
        _libraries.Add(ParticleSimulator.CommonLibrary);
        _libraries.Add(Library);

        _renderGroup0Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.render.g0",
            Entries =
            [
                new() { Binding = 0, Visibility = GpuShaderStage.Vertex | GpuShaderStage.Fragment, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 1, Visibility = GpuShaderStage.Vertex, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 2, Visibility = GpuShaderStage.Vertex, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 3, Visibility = GpuShaderStage.Vertex | GpuShaderStage.Fragment, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 4, Visibility = GpuShaderStage.Vertex, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 5, Visibility = GpuShaderStage.Vertex, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 6, Visibility = GpuShaderStage.Fragment, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth, ViewDimension = GpuTextureViewDimension.D2 } },
                new() { Binding = 7, Visibility = GpuShaderStage.Fragment, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth, ViewDimension = GpuTextureViewDimension.D2Array } },
                new() { Binding = 8, Visibility = GpuShaderStage.Fragment, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Comparison } },
                new() { Binding = 9, Visibility = GpuShaderStage.Vertex, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                new() { Binding = 10, Visibility = GpuShaderStage.Vertex | GpuShaderStage.Fragment, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
                new() { Binding = 11, Visibility = GpuShaderStage.Vertex, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D2Array } },
                new() { Binding = 12, Visibility = GpuShaderStage.Vertex, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering } },
                new() { Binding = 13, Visibility = GpuShaderStage.Fragment, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Uint } },
            ],
        });
        _drawGroup2Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.particles.render.g2",
            Entries = [new() { Binding = 0, Visibility = GpuShaderStage.Vertex | GpuShaderStage.Fragment, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform, HasDynamicOffset = true } }],
        });
        _giRes = DdgiBinding.GetResources(_session);
        _pipelineLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            Label = "icicle.particles.renderLayout",
            BindGroupLayouts = [_renderGroup0Layout, _pages.Layout, _drawGroup2Layout, _giRes.Layout],
        });

        _shadowCompare = SunShadow.CreateShadowSampler(_session);
        _dummyDepth = _session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.particles.dummyDepth",
            Format = GpuTextureFormat.Depth32Float,
            Size = new GpuExtent3D(1, 1, 1),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.RenderAttachment,
        });
        _dummyShadow = _session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.particles.dummyShadow",
            Format = GpuTextureFormat.Depth32Float,
            Size = new GpuExtent3D(1, 1, 1),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.RenderAttachment,
        });
        _dummyGeom = _session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.particles.dummyGeometry",
            Size = 64,
            Usage = GpuBufferUsage.Storage,
        });
        _dummyView = _session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.particles.dummyView",
            Size = ViewUniform.Bytes,
            Usage = GpuBufferUsage.Uniform,
        });

        RenderFeature = new DelegateViewFeature(
            "icicle.particles.render",
            after: ["icicle.opaque", "icicle.outline", "icicle.visResolve", "icicle.visOutline", "icicle.motion_vectors", "icicle.transparent", "icicle.visTransparent"],
            before: ["icicle.upscale", "icicle.tonemap"],
            setup: (g, ctx) => SetupPass(g, ctx, is3d: true));

        Render2dFeature = new DelegateViewFeature(
            "icicle.particles.render2d",
            after: ["icicle.transparent2d"],
            before: ["icicle.tonemap"],
            setup: (g, ctx) => SetupPass(g, ctx, is3d: false));
    }

    public void SetDraws(IReadOnlyList<ParticleDrawEntry> draws)
    {
        _drawList = draws.Count == 0 ? [] : [.. draws];
        if (_drawList.Length == 0) DrawsLastFrame = 0;
    }

    /// <summary>Ensures billboard, ribbon, and mesh pipelines (standard + reactive MRT) are requested for compilation.</summary>
    public void WarmAllPipelines()
    {
        foreach (var mode in new[] { "billboard", "ribbon", "mesh" })
        {
            PipelineFor(mode, withDepth: true, withReactive: false);
            PipelineFor(mode, withDepth: true, withReactive: true);
        }
    }

    public static SortCamera SortCameraFromView(CameraView view)
    {
        var forward = view.Forward;
        return new SortCamera((view.Transform[3], view.Transform[7], view.Transform[11]), (forward.X, forward.Y, forward.Z), view.IsOrthographic);
    }

    public static DepthHistoryCamera DepthCameraFromView(CameraView view)
    {
        var clip = CameraComponents.ClipFromWorld(view.Projection, view.Transform);
        var invClip = ViewMath.Invert(clip);
        var sc = SortCameraFromView(view);
        var w = view.RenderSize is { } rs ? (int)rs.Width : (int)view.Target.Width;
        var h = view.RenderSize is { } rs2 ? (int)rs2.Height : (int)view.Target.Height;
        return new DepthHistoryCamera(view.Id, w, h, clip, invClip, sc.CameraPos, sc.CameraForward, sc.IsOrtho);
    }

    private static float[] PackParticleView(CameraView view, Lighting lighting, bool hasDepth, bool hasShadow)
    {
        var proj = view.JitteredProjection ?? view.Projection;
        var invProj = ViewMath.Invert(proj);
        var clip = CameraComponents.ClipFromWorld(proj, view.Transform);
        static (float X, float Y, float Z) Unit(float x, float y, float z)
        {
            var l = MathF.Sqrt(x * x + y * y + z * z);
            return l == 0f ? (x, y, z) : (x / l, y / l, z / l);
        }
        var right = Unit(view.Transform[0], view.Transform[4], view.Transform[8]);
        var up = Unit(view.Transform[1], view.Transform[5], view.Transform[9]);
        var sun = Unit(lighting.SunDirection[0], lighting.SunDirection[1], lighting.SunDirection[2]);

        var outF = new float[52];
        Array.Copy(clip, 0, outF, 0, 16);
        outF[16] = view.Transform[3]; outF[17] = view.Transform[7]; outF[18] = view.Transform[11]; outF[19] = 1f;
        outF[20] = right.X; outF[21] = right.Y; outF[22] = right.Z; outF[23] = 0f;
        outF[24] = up.X; outF[25] = up.Y; outF[26] = up.Z; outF[27] = 0f;
        outF[28] = invProj[10]; outF[29] = invProj[14]; outF[30] = invProj[11]; outF[31] = invProj[15];
        outF[32] = sun.X; outF[33] = sun.Y; outF[34] = sun.Z; outF[35] = 0f;
        outF[36] = lighting.SunColor[0]; outF[37] = lighting.SunColor[1]; outF[38] = lighting.SunColor[2]; outF[39] = 0f;
        outF[40] = lighting.Sky[0]; outF[41] = lighting.Sky[1]; outF[42] = lighting.Sky[2]; outF[43] = 0f;
        outF[44] = lighting.Ground[0]; outF[45] = lighting.Ground[1]; outF[46] = lighting.Ground[2]; outF[47] = 0f;
        outF[48] = hasDepth ? 1f : 0f;
        outF[49] = hasShadow ? 1f : 0f;
        return outF;
    }

    private static string ShaderKindOf(string mode) => mode switch
    {
        "ribbon" => "ribbon",
        "mesh" => "mesh",
        _ => "billboard",
    };

    private CachedPipeline<IGpuRenderPipeline> PipelineFor(string mode, bool withDepth, bool withReactive)
    {
        var kind = ShaderKindOf(mode);
        var depthKey = withDepth ? "3d" : "2d";
        var tier = _session.Tier;
        var key = $"icicle.particles.render/{kind}/{depthKey}{(withReactive ? "/reactive" : "")}/{tier}";
        if (_pipelines.TryGetValue(key, out var cached)) return cached;

        GpuColorTargetState[] targets = withReactive
            ? [
                new() { Format = GpuTextureFormat.Rgba16Float, Blend = PremulBlend },
                new() { Format = GpuTextureFormat.R8Unorm, Blend = ReactiveMaxBlend },
            ]
            : [new() { Format = GpuTextureFormat.Rgba16Float, Blend = PremulBlend }];

        cached = _session.Pipelines.Render(
            key,
            new RenderPipelineRequest(
                () => _libraries.Link(
                    $"icicle_particles_render::{kind}", tier, _session.Device.Features, new Dictionary<string, bool>(StringComparer.Ordinal) { [SunPages.Condition] = true }, _linkConstants),
                new RenderPipelineState
                {
                    Label = key,
                    Layout = _pipelineLayout,
                    Vertex = new VertexStageState { EntryPoint = "vs" },
                    Fragment = new FragmentStageState { EntryPoint = withReactive ? "fs_reactive" : "fs", Targets = targets },
                    Primitive = new GpuPrimitiveState
                    {
                        Topology = GpuPrimitiveTopology.TriangleList,
                        CullMode = kind == "mesh" ? GpuCullMode.Back : GpuCullMode.None,
                    },
                    DepthStencil = withDepth
                        ? new GpuDepthStencilState
                        {
                            Format = GpuTextureFormat.Depth32Float,
                            DepthWriteEnabled = false,
                            DepthCompare = GpuCompareFunction.GreaterEqual,
                        }
                        : null,
                }));
        _pipelines[key] = cached;
        return cached;
    }

    private void CopyDepthHistoryIfActive(IGraphBuilder graph, ViewContext context, GraphTexture? sceneDepth)
    {
        var target = _simulator.DepthHistoryTarget;
        if (sceneDepth is not { } sd || target is null) return;
        var cv = CameraView.FromContext(context);
        var depthW = cv.RenderSize is { } rs ? (int)rs.Width : (int)context.Width;
        var depthH = cv.RenderSize is { } rs2 ? (int)rs2.Height : (int)context.Height;
        if (target.ViewId != context.Id || target.Width != depthW || target.Height != depthH) return;
        var curDepthH = graph.TryPublished<GraphTexture>(PublishedResources.ParticleDepthHistory);
        if (curDepthH is not { } dstH) return;

        graph.CopyPass(
            "particles.depthHistory",
            new PassDeclaration
            {
                Reads = [GraphAccess.Read(sd, GraphTextureUsage.CopySrc)],
                Writes = [GraphAccess.Write(dstH, GraphTextureUsage.CopyDst)],
            },
            (encoder, res) =>
            {
                var src = res.Texture(sd);
                var dst = res.Texture(dstH);
                if (src.Width != dst.Width || src.Height != dst.Height) return;
                encoder.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = src },
                    new GpuTexelCopyTextureInfo { Texture = dst },
                    new GpuExtent3D(src.Width, src.Height, 1));
            });
    }

    private void SetupPass(IGraphBuilder graph, ViewContext context, bool is3d)
    {
        var sceneDepth = is3d ? graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth) : null;
        if (is3d) CopyDepthHistoryIfActive(graph, context, sceneDepth);

        if (_drawList.Length == 0 || _simulator.ActiveEmitterCount == 0) return;
        var view = CameraView.FromContext(context);
        var viewMode = _views.Modes.TryGetValue(context.Id, out var vm) ? vm : ViewMode.Lit;
        if (SkipViewModes.Contains(viewMode)) return;

        var activeDraws = is3d ? _drawList : _drawList.Where(static d => d.RenderMode != "mesh").ToArray();
        if (activeDraws.Length == 0) return;

        var sceneColor = graph.Published<GraphTexture>(PublishedResources.SceneColor);
        var reactiveMask = is3d ? graph.TryPublished<GraphTexture>(PublishedResources.ReactiveMask) : null;
        var withReactive = reactiveMask is not null;
        var shadowMap = is3d ? graph.TryPublished<GraphTexture>(PublishedResources.ShadowMap) : null;
        var sceneView = is3d ? graph.TryPublished<GraphBuffer>(PublishedResources.View) : null;
        var poolH = graph.TryPublished<GraphBuffer>(PublishedResources.ParticlePool);
        var listsH = graph.TryPublished<GraphBuffer>(PublishedResources.ParticleLists);
        var countersH = graph.TryPublished<GraphBuffer>(PublishedResources.ParticleCounters);
        var indirectH = graph.TryPublished<GraphBuffer>(PublishedResources.ParticleIndirect);
        var configsH = graph.TryPublished<GraphBuffer>(PublishedResources.ParticleConfigs);
        if (poolH is not { } hPool || listsH is not { } hLists || countersH is not { } hCounters ||
            indirectH is not { } hIndirect || configsH is not { } hConfigs)
            return;

        GraphBuffer? geomH = is3d && _geometry is not null
            ? graph.TryPublished<GraphBuffer>(PublishedResources.GeometryPool) ?? graph.ImportBuffer("particleGeometry", _geometry.Buffer)
            : null;

        var sortSpecs = new List<SortBatchSpec>();
        var unifiedAlphaBatches = new Dictionary<string, List<SortEmitterRef>>(StringComparer.Ordinal);
        var plannedDraws = new List<PlannedDraw>(activeDraws.Length);

        foreach (var d in activeDraws)
        {
            var sortMode = string.IsNullOrEmpty(d.SortMode) ? "none" : d.SortMode;
            var isSortable = sortMode != "none" && d.RenderMode != "ribbon";
            if (!isSortable)
            {
                plannedDraws.Add(new PlannedDraw(
                    PipelineFor(d.RenderMode, is3d, withReactive),
                    $"icicle.particles/{d.RenderMode}/{d.BlendMode}",
                    d.Handle.EmitterSlot,
                    d.Mesh,
                    null));
                continue;
            }

            var isAlphaBillboard = d.RenderMode != "mesh" && (d.BlendMode == "alpha" || d.BlendMode == "premultiplied");
            if (isAlphaBillboard)
            {
                if (!unifiedAlphaBatches.TryGetValue(sortMode, out var list))
                {
                    var batchIdx = sortSpecs.Count;
                    list = [];
                    unifiedAlphaBatches[sortMode] = list;
                    sortSpecs.Add(new SortBatchSpec(list, sortMode, VertexCount: 6, ClusterCount: 1));
                    plannedDraws.Add(new PlannedDraw(
                        PipelineFor("billboard", is3d, withReactive),
                        $"icicle.particles/billboard/sorted-{sortMode}",
                        d.Handle.EmitterSlot,
                        null,
                        batchIdx));
                }
                list.Add(new SortEmitterRef(d.Handle.EmitterSlot, d.Handle.Capacity));
            }
            else
            {
                var batchIdx = sortSpecs.Count;
                sortSpecs.Add(new SortBatchSpec(
                    [new SortEmitterRef(d.Handle.EmitterSlot, d.Handle.Capacity)],
                    sortMode,
                    d.RenderMode == "mesh" ? 384 : 6,
                    d.RenderMode == "mesh" ? Math.Max(1, d.Mesh?.ClusterCount ?? 1) : 1));
                plannedDraws.Add(new PlannedDraw(
                    PipelineFor(d.RenderMode, is3d, withReactive),
                    $"icicle.particles/{d.RenderMode}/{d.BlendMode}",
                    d.Handle.EmitterSlot,
                    d.Mesh,
                    batchIdx));
            }
        }

        var sortRes = sortSpecs.Count > 0
            ? _sorter.Encode(
                graph,
                is3d ? "particles.sort" : "particles.sort2d",
                sortSpecs,
                SortCameraFromView(view),
                new SortGraphHandles(hPool, hLists, hConfigs, hCounters))
            : null;

        var viewData = PackParticleView(view, _frame.Lighting, sceneDepth is not null, shadowMap is not null && sceneView is not null);
        var drawData = new uint[plannedDraws.Count * (DrawUniformStride / 4)];
        var unlitOverride = viewMode == ViewMode.Unlit ? 1u : 0u;
        for (var i = 0; i < plannedDraws.Count; i++)
        {
            var d = plannedDraws[i];
            var o = i * (DrawUniformStride / 4);
            var batch = d.SortBatchIndex is { } bi && sortRes is not null ? sortRes.Batches[bi] : null;
            drawData[o + 0] = (uint)d.EmitterSlot;
            drawData[o + 1] = (uint)(d.Mesh?.VertexBase ?? 0);
            drawData[o + 2] = (uint)(d.Mesh?.StaticVertexBase ?? 0);
            drawData[o + 3] = (uint)(d.Mesh?.FirstCluster ?? 0);
            drawData[o + 4] = (uint)Math.Max(1, d.Mesh?.ClusterCount ?? 1);
            drawData[o + 5] = unlitOverride;
            drawData[o + 6] = batch is not null ? (uint)batch.SortOffset : 0xffffffffu;
            drawData[o + 7] = 0u;
        }

        var viewBuf = graph.UploadBuffer(is3d ? "particleView" : "particleView2d", viewData.AsSpan());
        var drawBuf = graph.UploadBuffer(is3d ? "particleDraws" : "particleDraws2d", drawData.AsSpan());
        var device = _session.Device;
        var giBinding = is3d
            ? DdgiBinding.GraphBinding(graph, device, _giRes, "icicle.particles.gi")
            : new DdgiGraphBind([], _ => _giRes.DummyGroup);
        var table = _textures.Upload(_session);

        var reads = new List<GraphAccess>(16)
        {
            GraphAccess.Read(viewBuf, GraphBufferUsage.Uniform),
            GraphAccess.Read(drawBuf, GraphBufferUsage.Uniform),
            GraphAccess.Read(hPool, GraphBufferUsage.Storage),
            GraphAccess.Read(hLists, GraphBufferUsage.Storage),
            GraphAccess.Read(hConfigs, GraphBufferUsage.Storage),
            GraphAccess.Read(hCounters, GraphBufferUsage.Storage),
            GraphAccess.Read(hIndirect, GraphBufferUsage.Indirect),
        };
        if (sortRes is not null)
        {
            reads.Add(GraphAccess.Read(sortRes.SortEntries, GraphBufferUsage.Storage));
            reads.Add(GraphAccess.Read(sortRes.SortIndirect, GraphBufferUsage.Indirect));
        }
        if (geomH is { } hg) reads.Add(GraphAccess.Read(hg, GraphBufferUsage.Storage));
        if (sceneDepth is { } hsd) reads.Add(GraphAccess.Read(hsd, GraphTextureUsage.Sampled));
        if (shadowMap is { } hsm) reads.Add(GraphAccess.Read(hsm, GraphTextureUsage.Sampled));
        var shadowPages = SunShadow.PagesOf(graph, _session);
        reads.Add(GraphAccess.Read(shadowPages, GraphTextureUsage.Sampled));
        if (sceneView is { } hsv) reads.Add(GraphAccess.Read(hsv, GraphBufferUsage.Uniform));
        var froxels = VolumetricFog.Froxels(graph, _session);
        reads.Add(froxels.Access!.Value);
        reads.AddRange(giBinding.Reads);

        graph.RasterPass(
            is3d ? "particles.render" : "particles.render2d",
            new RasterPassDeclaration
            {
                Color = reactiveMask is { } rm ? [sceneColor, rm] : [sceneColor],
                Depth = sceneDepth,
                DepthReadOnly = sceneDepth is not null,
                Reads = reads,
            },
            (pass, res) =>
            {
                var group0 = res.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = is3d ? "icicle.particles.render.bg0" : "icicle.particles.render2d.bg0",
                    Layout = _renderGroup0Layout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, res.Buffer(viewBuf)),
                        GpuBindGroupEntry.FromBuffer(1, res.Buffer(hPool)),
                        GpuBindGroupEntry.FromBuffer(2, res.Buffer(hLists)),
                        GpuBindGroupEntry.FromBuffer(3, res.Buffer(hConfigs)),
                        GpuBindGroupEntry.FromBuffer(4, res.Buffer(hCounters)),
                        GpuBindGroupEntry.FromBuffer(5, geomH is { } g ? res.Buffer(g) : _dummyGeom),
                        GpuBindGroupEntry.FromTextureView(6, (sceneDepth is { } sd ? res.Texture(sd) : _dummyDepth).CreateView()),
                        GpuBindGroupEntry.FromTextureView(7, res.TrackTransient((shadowMap is { } sm ? res.Texture(sm) : _dummyShadow).CreateView(new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array }))),
                        GpuBindGroupEntry.FromSampler(8, _shadowCompare),
                        GpuBindGroupEntry.FromBuffer(9, sortRes is not null ? res.Buffer(sortRes.SortEntries) : _sorter.DummySortEntries),
                        GpuBindGroupEntry.FromBuffer(10, sceneView is { } sv ? res.Buffer(sv) : _dummyView),
                        froxels.Entry(res, 11),
                        GpuBindGroupEntry.FromSampler(12, CompositeFeature.LinearSampler(_session)),
                        GpuBindGroupEntry.FromTextureView(13, res.Texture(shadowPages).CreateView()),
                    ],
                }));
                var drawGroup2 = res.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.particles.draw.bg2",
                    Layout = _drawGroup2Layout,
                    Entries = [GpuBindGroupEntry.FromBuffer(0, res.Buffer(drawBuf), 0, 32)],
                }));

                pass.SetBindGroup(0, group0);
                pass.SetBindGroup(1, _pages.GetBindGroup(table));
                pass.SetBindGroup(3, giBinding.BindGroup(res));

                var indirectBuf = res.Buffer(hIndirect);
                var sortIndirectBuf = sortRes is not null ? res.Buffer(sortRes.SortIndirect) : null;
                var draws = 0;
                Span<uint> dyn = stackalloc uint[1];
                for (var i = 0; i < plannedDraws.Count; i++)
                {
                    var entry = plannedDraws[i];
                    var pipe = entry.Pipeline.Pipeline;
                    if (pipe is null) continue;
                    pass.SetPipeline(pipe);
                    dyn[0] = (uint)(i * DrawUniformStride);
                    pass.SetBindGroup(2, drawGroup2, dyn);
                    res.DrawBucket(entry.Bucket);
                    if (entry.SortBatchIndex is { } bi && sortIndirectBuf is not null && sortRes is not null)
                        pass.DrawIndirect(sortIndirectBuf, sortRes.Batches[bi].IndirectByteOffset);
                    else
                        pass.DrawIndirect(indirectBuf, (ulong)(entry.EmitterSlot * ParticleSimulator.EmitterIndirectBytes + 16));
                    draws++;
                }
                DrawsLastFrame = draws;
            });
    }

    public async Task ReadyAsync()
    {
        await Task.WhenAll(_session.Pipelines.ReadyAsync(), _sorter.ReadyAsync()).ConfigureAwait(false);
        foreach (var p in _pipelines.Values)
        {
            if (p.Status == PipelineStatus.Failed)
            {
                var msg = string.Join("\n", p.Diagnostics.Select(static d => d.Message));
                throw new InvalidOperationException($"Particle render pipeline failed: {msg}");
            }
        }
    }

    public void Dispose()
    {
        _sorter.Dispose();
        _dummyDepth.Destroy();
        _dummyDepth.Dispose();
        _dummyShadow.Destroy();
        _dummyShadow.Dispose();
        _dummyGeom.Destroy();
        _dummyGeom.Dispose();
        _dummyView.Destroy();
        _dummyView.Dispose();
        _shadowCompare.Dispose();
        _pipelineLayout.Dispose();
        _renderGroup0Layout.Dispose();
        _drawGroup2Layout.Dispose();
    }
}
