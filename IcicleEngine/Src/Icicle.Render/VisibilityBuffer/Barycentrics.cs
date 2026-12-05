using Icicle.Render.Shaders;

namespace Icicle.Render.VisibilityBuffer;

/// <summary>
/// Division-free homogeneous edge-function barycentrics and analytic screen-space derivatives
/// (<c>ddx</c>, <c>ddy</c>). Never divides by vertex <c>w</c>, so triangles clipped by the near plane remain
/// singularity-free and exact.
/// </summary>
public static class Barycentrics
{
    public static readonly ShaderLibrary Library = new(
        "icicle_barycentrics",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = """
struct BaryDeriv {
  lambda: vec3f,
  ddx: vec3f,
  ddy: vec3f,
  front_facing: bool,
}

fn calc_bary_deriv(
  p0: vec4f,
  p1: vec4f,
  p2: vec4f,
  pixel_ndc: vec2f,
  viewport_size: vec2f,
) -> BaryDeriv {
  let h0 = vec3f(p0.x, p0.y, p0.w);
  let h1 = vec3f(p1.x, p1.y, p1.w);
  let h2 = vec3f(p2.x, p2.y, p2.w);
  let e0 = cross(h1, h2);
  let e1 = cross(h2, h0);
  let e2 = cross(h0, h1);
  let q = vec3f(pixel_ndc, 1.0);
  let b = vec3f(dot(e0, q), dot(e1, q), dot(e2, q));
  let s = b.x + b.y + b.z;
  let inv_s = select(1.0 / s, 0.0, abs(s) < 1e-20);
  let lambda = b * inv_s;
  let ex = vec3f(e0.x, e1.x, e2.x);
  let ey = vec3f(e0.y, e1.y, e2.y);
  let ddx = (ex - lambda * (ex.x + ex.y + ex.z)) * (inv_s * (2.0 / viewport_size.x));
  let ddy = (ey - lambda * (ey.x + ey.y + ey.z)) * (inv_s * (-2.0 / viewport_size.y));
  return BaryDeriv(lambda, ddx, ddy, s > 0.0);
}
""",
        }) { Trusted = true };
}
