import type { ShaderLibrary } from "../shaders/link-shader.ts";

/** Exact signed distance to one Mesh Instance, in meters, whatever its transform. */
export const instanceSdfLibrary: ShaderLibrary = {
  name: "icicle_instance_sdf",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": /* wgsl */ `
import icicle_instance_pool::Instance;
import icicle_mesh_sdf::{mesh_sdf_header, sample_mesh_sdf};

struct InstanceSdf {
  distance: f32,
  /** Points away from the surface. */
  normal: vec3f,
  uv: vec2f,
  /** False when the Instance has no Mesh SDF or a degenerate transform. */
  valid: bool,
}

fn instance_sdf(inst: Instance, pool: ptr<storage, array<u32>, read>, world_p: vec3f) -> InstanceSdf {
  let none = InstanceSdf(0.0, vec3f(0.0), vec2f(0.0), false);
  if (inst.cluster_count == 0u || inst.sdf_id == 0u) { return none; }
  let r0 = inst.world[0].xyz;
  let r1 = inst.world[1].xyz;
  let r2 = inst.world[2].xyz;
  let scale = vec3f(
    length(vec3f(r0.x, r1.x, r2.x)),
    length(vec3f(r0.y, r1.y, r2.y)),
    length(vec3f(r0.z, r1.z, r2.z)),
  );
  let c0 = cross(r1, r2);
  let c1 = cross(r2, r0);
  let c2 = cross(r0, r1);
  let det = dot(r0, c0);
  let min_scale = min(scale.x, min(scale.y, scale.z));
  if (min_scale < 1e-5 || abs(det) < 1e-8) { return none; }

  let q = world_p - vec3f(inst.world[0].w, inst.world[1].w, inst.world[2].w);
  let local_p = (c0 * q.x + c1 * q.y + c2 * q.z) / det;
  let h = mesh_sdf_header(pool, inst.sdf_id);
  let local_clamped = clamp(local_p, h.aabb_min, h.aabb_max);
  let beyond = world_p - vec4f(local_clamped, 1.0) * inst.world;
  let s = sample_mesh_sdf(pool, inst.sdf_id, local_clamped);
  let len = length(s.gradient);
  // From the closest surface point, as the local field has it.
  var from_surface = vec3f(0.0);
  if (len > 1e-3) { from_surface = (s.gradient * (s.distance / len)) * mat3x3f(r0, r1, r2); }
  var d = length(from_surface);
  if (s.distance < 0.0) {
    // Inside, the local field may name a face the scale puts farther off than the Mesh's bounds.
    let to_bounds = min(local_clamped - h.aabb_min, h.aabb_max - local_clamped) * scale;
    d = -min(select(d, -s.distance * min_scale, len <= 1e-3), max(min(to_bounds.x, min(to_bounds.y, to_bounds.z)), 0.0));
  }
  var n = vec3f(dot(c0, s.gradient), dot(c1, s.gradient), dot(c2, s.gradient)) * sign(det);
  n /= max(length(n), 1e-9);
  if (any(local_p != local_clamped)) {
    let away = beyond + select(vec3f(0.0), from_surface, s.distance > 0.0);
    d = length(away);
    n = away / max(d, 1e-9);
  }
  return InstanceSdf(d, n, s.uv, true);
}
`,
  },
};
