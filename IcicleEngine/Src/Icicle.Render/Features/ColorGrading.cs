using System.Numerics;
using Icicle.Render.Extract;

namespace Icicle.Render.Features;

/// <summary>
/// How the <c>grade*</c> fields of <c>icicle.PostProcess</c> change the scene's light before the tone mapper: white balance, contrast about
/// middle gray, tints of the shadows, midtones and highlights, saturation. The LUT comes after it, on the colors as displayed.
/// </summary>
internal static class ColorGrading
{
    /// <summary>Six rows: the white balance with contrast, saturation and LUT intensity in the last column, then the three tints.</summary>
    public const int Floats = 24;

    public static bool Changes(PostProcessSettings post) =>
        post.GradeTemperature != 0f || post.GradeTint != 0f || post.GradeContrast != 1f || post.GradeSaturation != 1f ||
        post.GradeShadows != Vector3.One || post.GradeMidtones != Vector3.One || post.GradeHighlights != Vector3.One;

    public static void Pack(PostProcessSettings post, Span<float> into)
    {
        var (r, g, b) = WhiteBalance(post.GradeTemperature, post.GradeTint);
        new Vector4(r, post.GradeContrast).CopyTo(into);
        new Vector4(g, post.GradeSaturation).CopyTo(into[4..]);
        new Vector4(b, post.GradeLutIntensity).CopyTo(into[8..]);
        new Vector4(post.GradeShadows, 0f).CopyTo(into[12..]);
        new Vector4(post.GradeMidtones, 0f).CopyTo(into[16..]);
        new Vector4(post.GradeHighlights, 0f).CopyTo(into[20..]);
    }

    /// <summary>
    /// The rows of the matrix that makes a white of that temperature and tint (each from -100 to 100, along and across the daylight curve)
    /// the white of the display, in the CAT02 space of cone responses.
    /// </summary>
    private static (Vector3 R, Vector3 G, Vector3 B) WhiteBalance(float temperature, float tint)
    {
        if (temperature == 0f && tint == 0f) return (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        var t = temperature / 65f;
        var x = 0.31271f - t * (t < 0f ? 0.1f : 0.05f);
        var y = 2.87f * x - 3f * x * x - 0.27509507f + tint / 65f * 0.05f;
        var white = new Vector3(x / y, 1f, (1f - x - y) / y);
        var cones = new Vector3(
            Vector3.Dot(new(0.7328f, 0.4296f, -0.1624f), white), Vector3.Dot(new(-0.7036f, 1.6975f, 0.0061f), white), Vector3.Dot(new(0.0030f, 0.0136f, 0.9834f), white));
        var gain = new Vector3(0.949237f, 1.03542f, 1.08728f) / cones;
        Vector3 l = new Vector3(0.390405f, 0.549941f, 0.00892632f) * gain.X, m = new Vector3(0.0708416f, 0.963172f, 0.00135775f) * gain.Y, s = new Vector3(0.0231082f, 0.128021f, 0.936245f) * gain.Z;
        return (2.85847f * l - 1.62879f * m - 0.0248910f * s, -0.210182f * l + 1.15820f * m + 0.000324281f * s, -0.0418120f * l - 0.118169f * m + 1.06867f * s);
    }

    public const string Wgsl = """
fn graded(scene_light: vec3f) -> vec3f {
  let g = post.grade;
  var c = max(vec3f(dot(g[0].xyz, scene_light), dot(g[1].xyz, scene_light), dot(g[2].xyz, scene_light)), vec3f(0.0));
  // A power leaves middle gray where it is, and never goes below black.
  c = 0.18 * pow(max(c, vec3f(1e-9)) / 0.18, vec3f(g[0].w));
  let weights = vec3f(0.2126, 0.7152, 0.0722);
  let luma = dot(c, weights);
  let shadows = 1.0 - smoothstep(0.0, 0.3, luma);
  let highlights = smoothstep(0.55, 1.0, luma);
  c *= g[3].rgb * shadows + g[4].rgb * (1.0 - shadows - highlights) + g[5].rgb * highlights;
  return max(mix(vec3f(dot(c, weights)), c, g[1].w), vec3f(0.0));
}
""";

    /// <summary>LUTs are made for colors as they are displayed: sRGB, from 0 to 1.</summary>
    public const string LutWgsl = """
@group(0) @binding(5) var lut: texture_3d<f32>;

fn looked_up(color: vec3f) -> vec3f {
  let shown = srgb(saturate(color));
  let side = f32(textureDimensions(lut).x);
  let found = textureSampleLevel(lut, lin_sampler, (shown * (side - 1.0) + 0.5) / side, 0.0).rgb;
  let c = saturate(mix(shown, found, post.grade[2].w));
  return select(pow((c + 0.055) / 1.055, vec3f(2.4)), c / 12.92, c <= vec3f(0.04045));
}
""";
}
