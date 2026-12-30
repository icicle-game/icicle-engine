using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Icicle.Gpu;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.VisibilityBuffer;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[CollectionDefinition("RenderLlvmpipeGpu", DisableParallelization = true)]
public sealed class RenderLlvmpipeGpuCollection;

public sealed partial class WeslLinkerTests
{
    private static readonly ShaderLibrary IcicleLighting = new(
        "icicle",
        new Dictionary<string, string>
        {
            ["./lighting.wesl"] = "\nstruct Light { direction: vec3f }\nfn irradiance(l: Light) -> f32 { return l.direction.y; }\n",
        });

    private static readonly ShaderLibrary AcmeToon = new(
        "acme_toon",
        new Dictionary<string, string>
        {
            ["./main.wesl"] = "\nimport icicle::lighting::{Light, irradiance};\nfn toon() -> f32 { return irradiance(Light(vec3f(0.0, 1.0, 0.0))); }\n",
        });

    [GeneratedRegex(@"fn (\w+)\(\) -> f32 \{\s*return (\d\.0);")]
    private static partial Regex ShadeFnRegex();

    [GeneratedRegex(@"const path = (\du)")]
    private static partial Regex PathConstRegex();

    // What WGSL's grammar takes, whatever the compiler of this machine does: a browser is strict.
    [Theory]
    [InlineData("a << 2u | b", "<<", "|")]
    [InlineData("a | b << 20u", "|", "<<")]
    [InlineData("vec4f(0.0) > vec4f(f32(a)) & vec4f(1.0) <= vec4f(f32(b))", ">", "&")]
    [InlineData("a & b == c", "&", "==")]
    [InlineData("a | b & c", "|", "&")]
    [InlineData("a | b + c", "|", "+")]
    [InlineData("a + b << c", "+", "<<")]
    [InlineData("a << b + c", "<<", "+")]
    [InlineData("a << b << c", "<<", "<<")]
    [InlineData("a < b && b < c || c < a", "&&", "||")]
    [InlineData("f(a, (a >> 1u) & b | c)", "&", "|")]
    [InlineData("a & ~b | c", "&", "|")]
    [InlineData("a << 2u | ~b", "<<", "|")]
    [InlineData("a | b & ~c", "|", "&")]
    [InlineData("a + ~b << c", "+", "<<")]
    [InlineData("(a << 2u) | b | (c >> 1u)", null, null)]
    [InlineData("a * b + c - a / b % c", null, null)]
    [InlineData("a << 2u < b && c > a || b", "&&", "||")]
    [InlineData("a << 2u < b && c > a", null, null)]
    [InlineData("select(a, b, a < b) + select(c, a, b > c)", null, null)]
    [InlineData("array<vec2<u32>, 2>(vec2<u32>(a, b), vec2<u32>(c))[a & 1u].x | b", null, null)]
    [InlineData("bitcast<u32>(-f32(a)) & ~b", null, null)]
    [InlineData("a != b && a >= c", null, null)]
    public void AnExpressionThatABrowserRefusesIsRefusedEverywhere(string expression, string? first, string? second)
    {
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary("mixed", new Dictionary<string, string>
        {
            ["./main.wesl"] = $"fn f(a: u32, b: u32) -> u32 {{ return a; }}\n@if(x_a && x_b || x_c) const unused = 1;\nfn g(a: u32, b: u32, c: u32) {{\n  let r = {expression};\n}}\n",
        }));
        var error = Record.Exception(() => WeslLinker.Link(new LinkShaderOptions { Libraries = libraries.All, Root = "mixed::main", Tier = CapabilityTier.T1 }));
        if (first is null) Assert.Null(error);
        else Assert.StartsWith($"Module 'mixed::main' line 4 mixes '{first}' and '{second}' without parentheses", Assert.IsType<InvalidOperationException>(error).Message);
    }

    /// <summary>Also those that no test links. The link of a shader refuses the same things, but only once a game uses it.</summary>
    [Fact]
    public void EveryShaderInTheSourcesIsWrittenAsABrowserTakesIt()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "IcicleEngine.slnx"))) root = Path.GetDirectoryName(root)!;
        var problems = new List<string>();
        var shaders = 0;
        foreach (var file in new[] { "Src", "Templates", "Examples" }.SelectMany(top => Directory.EnumerateFiles(Path.Combine(root, top), "*.cs", SearchOption.AllDirectories)))
        {
            foreach (Match text in RawTextRegex().Matches(File.ReadAllText(file)))
            {
                var source = InsertedRegex().Replace(text.Groups[1].Value, "inserted");
                if (!ShaderRegex().IsMatch(source)) continue;
                shaders++;
                foreach (var line in Refused(source)) problems.Add($"{Path.GetRelativePath(root, file)}: {line}");
            }
        }
        Assert.InRange(shaders, 100, int.MaxValue);
        Assert.True(problems.Count == 0, string.Join('\n', problems));

        // One line at a time after the first, so that all of them are told at once.
        static IEnumerable<string> Refused(string source)
        {
            while (true)
            {
                var message = Record.Exception(() => WeslOperators.Check(WeslLexer.Tokenize(source, "source"), source, "source", WeslLexer.ComputeLineStarts(source)))?.Message;
                if (message is null) yield break;
                yield return message;
                var line = message[(message.IndexOf(": ", StringComparison.Ordinal) + 2)..];
                source = source.Replace(line, "", StringComparison.Ordinal);
            }
        }
    }

    [GeneratedRegex("\"\"\"\\r?\\n(.*?)\\n\\s*\"\"\"", RegexOptions.Singleline)]
    private static partial Regex RawTextRegex();

    [GeneratedRegex(@"\{\{[^{}]*\}\}")]
    private static partial Regex InsertedRegex();

    [GeneratedRegex(@"\bfn \w+\(|@group\(|\bstruct \w+ \{")]
    private static partial Regex ShaderRegex();

    [Fact]
    public void ShaderLibrariesValidatesNameIdempotencyConflictAndClone()
    {
        var libraries = new ShaderLibraries();
        Assert.Equal("2026_pre", IcicleLighting.Edition);

        libraries.Add(IcicleLighting);
        libraries.Add(AcmeToon);

        // Same reference is a no-op so shading models can share one library.
        libraries.Add(IcicleLighting);
        Assert.Equal(2, libraries.All.Count);
        Assert.True(libraries.TryGet("icicle", out var found));
        Assert.Same(IcicleLighting, found);
        Assert.False(libraries.TryGet("missing", out _));

        // Same name with a different reference is rejected.
        var duplicate = IcicleLighting with { Modules = new Dictionary<string, string>() };
        var conflict = Assert.Throws<InvalidOperationException>(() => libraries.Add(duplicate));
        Assert.Contains("icicle", conflict.Message, StringComparison.Ordinal);
        Assert.Contains("already registered", conflict.Message, StringComparison.Ordinal);

        // Invalid names are rejected.
        foreach (var bad in new[] { "", "acme-toon", "Acme", "1abc", "_lead", "has space" })
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                libraries.Add(new ShaderLibrary(bad, new Dictionary<string, string>())));
            if (bad.Length > 0)
                Assert.Contains(bad, ex.Message, StringComparison.Ordinal);
        }

        // Direct WeslLinker.Link also rejects duplicate library names with distinct references.
        Assert.Throws<InvalidOperationException>(() => WeslLinker.Link(new LinkShaderOptions
        {
            Libraries = [IcicleLighting, duplicate],
            Root = "icicle::lighting",
            Tier = CapabilityTier.T1,
        }));

        // Clone shares registered references independently of later mutations.
        var cloned = libraries.Clone();
        var extra = new ShaderLibrary("extra_lib", new Dictionary<string, string>());
        cloned.Add(extra);
        Assert.Equal(3, cloned.All.Count);
        Assert.Equal(2, libraries.All.Count);
        Assert.True(cloned.TryGet("icicle", out var clonedIcicle));
        Assert.Same(IcicleLighting, clonedIcicle);
        Assert.False(libraries.TryGet("extra_lib", out _));
    }

    [Fact]
    public void LinkResolvesCrossLibraryImportAndMapsSourceLocations()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(IcicleLighting);
        libraries.Add(AcmeToon);

        var linked = WeslLinker.Link(new LinkShaderOptions
        {
            Libraries = libraries.All,
            Root = "acme_toon::main",
            Tier = CapabilityTier.T1,
        });

        Assert.Contains("struct Light { direction: vec3f }", linked.Code, StringComparison.Ordinal);
        Assert.Contains("fn irradiance(l: Light) -> f32", linked.Code, StringComparison.Ordinal);
        Assert.Contains("return irradiance(Light(vec3f(0.0, 1.0, 0.0)));", linked.Code, StringComparison.Ordinal);

        Assert.Equal(
            new ShaderLocation("icicle::lighting", 3, 41),
            linked.Locate(linked.Code.IndexOf("l.direction.y", StringComparison.Ordinal)));
        Assert.Equal(
            new ShaderLocation("acme_toon::main", 3, 44),
            linked.Locate(linked.Code.IndexOf("vec3f(0.0, 1.0, 0.0)", StringComparison.Ordinal)));

        // Out-of-range offsets clamp cleanly without throwing.
        _ = linked.Locate(-10);
        _ = linked.Locate(linked.Code.Length + 100);
    }

    [Fact]
    public void LinkSupportsImportFormsAliasesPackageSuperAndInlinePaths()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "core_lib",
            new Dictionary<string, string>
            {
                ["./lib.wesl"] = "const root_gain = 3.0;\nfn root_fn(x: f32) -> f32 { return x * root_gain; }\n",
                ["./math/vec.wesl"] = "import super::super::root_gain;\nfn scale(x: f32) -> f32 { return x * root_gain; }\n",
                ["./math/extra.wesl"] = "import super::vec::scale;\nfn double_scale(x: f32) -> f32 { return scale(x) * 2.0; }\n",
                ["./util.wesl"] = """
                    import package::math::{
                      vec::{
                        scale as vec_scale,
                      },
                      extra::double_scale,
                    };
                    fn combine(x: f32) -> f32 { return vec_scale(x) + double_scale(x); }
                    """,
            }));
        libraries.Add(new ShaderLibrary(
            "app_lib",
            new Dictionary<string, string>
            {
                ["./sub/entry.wesl"] = """
                    import core_lib;
                    import core_lib::util as u;
                    import core_lib::root_fn as rf;
                    fn run(v: f32) -> f32 {
                      return core_lib::root_fn(v) + rf(v) + u::combine(v) + core_lib::math::vec::scale(v);
                    }
                    """,
            }));

        var linked = libraries.Link("app_lib::sub::entry", CapabilityTier.T1);
        Assert.Contains("return root_fn(v) + root_fn(v) + combine(v) + scale(v);", linked.Code, StringComparison.Ordinal);

        // Locate maps nested subdirectory path to `<lib>::<sub>::<file>`.
        var loc = linked.Locate(linked.Code.IndexOf("root_fn(v)", StringComparison.Ordinal));
        Assert.Equal("app_lib::sub::entry", loc.Module);
        Assert.Equal(5, loc.Line);

        // super:: escaping package root throws.
        var bad = new ShaderLibraries();
        bad.Add(new ShaderLibrary(
            "escape_lib",
            new Dictionary<string, string>
            {
                ["./a.wesl"] = "import super::super::x;\nfn f() {}\n",
            }));
        var ex = Assert.Throws<InvalidOperationException>(() => bad.Link("escape_lib::a", CapabilityTier.T1));
        Assert.Contains("escapes package root", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkRenamesSameNamedDeclarationsWithoutCorruptingMembersLocalsBuiltinsOrEntryPoints()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "icicle",
            new Dictionary<string, string>
            {
                ["./pbr.wesl"] = """
                    struct Surface { albedo: vec3f }
                    fn shade() -> f32 { return 1.0; }
                    fn position(i: u32) -> vec3f { return vec3f(f32(i)); }
                    """,
            }));
        libraries.Add(new ShaderLibrary(
            "acme_toon",
            new Dictionary<string, string>
            {
                ["./model.wesl"] = """
                    struct Surface { albedo: vec3f }
                    fn shade() -> f32 { return 2.0; }
                    fn make_surface() -> Surface { return Surface(vec3f(0.5)); }
                    """,
                ["./main.wesl"] = """
                    import icicle::pbr;
                    import icicle::pbr::position;
                    import acme_toon::model;
                    import acme_toon::model::shade as toon_shade;

                    struct Out {
                      @builtin(position) position: vec4f,
                      @location(0) albedo: vec3f,
                    }

                    override gain: f32 = 1.0;

                    fn both() -> f32 {
                      let shade_1 = 0.0;
                      return pbr::shade() + model::shade() + shade_1;
                    }

                    fn shadowed_by_local(shade: f32) -> f32 {
                      let s = model::make_surface();
                      let position = position(1u);
                      return shade + toon_shade() + s.albedo.x + position.x * gain;
                    }

                    @vertex fn vs(@builtin(vertex_index) i: u32) -> Out {
                      let p = position(i);
                      return Out(vec4f(p, 1.0), vec3f(both()));
                    }
                    """,
            }));

        var code = libraries.Link("acme_toon::main", CapabilityTier.T1).Code;

        var matches = ShadeFnRegex().Matches(code);
        Assert.Equal(2, matches.Count);
        var pbrShade = matches.Single(m => m.Groups[2].Value == "1.0").Groups[1].Value;
        var modelShade = matches.Single(m => m.Groups[2].Value == "2.0").Groups[1].Value;

        Assert.NotEqual(pbrShade, modelShade);
        // Existing local identifier `shade_1` must not be chosen as a mangled name.
        Assert.NotEqual("shade_1", pbrShade);
        Assert.NotEqual("shade_1", modelShade);
        // `model::shade` is referenced inside `shadowed_by_local(shade: f32)` so it cannot keep bare `shade`.
        Assert.NotEqual("shade", modelShade);
        Assert.Contains($"return {pbrShade}() + {modelShade}() + shade_1;", code, StringComparison.Ordinal);
        Assert.Contains($"return shade + {modelShade}() + s.albedo.x + position.x * gain;", code, StringComparison.Ordinal);

        // Entry point, override, @builtin(position), and struct member name stay intact.
        Assert.Contains("@vertex fn vs(", code, StringComparison.Ordinal);
        Assert.Contains("override gain: f32 = 1.0;", code, StringComparison.Ordinal);
        Assert.Contains("@builtin(position) position: vec4f,", code, StringComparison.Ordinal);
        // `let position = position(1u);` resolves RHS before binding local `position`.
        Assert.Contains("let position = position(1u);", code, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkHandlesSelfNamedAliasedImportLikeNeutralLit()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "icicle_draw",
            new Dictionary<string, string>
            {
                ["./view_mode.wesl"] = "fn neutral_lit(x: f32) -> f32 { return x * 0.5; }\n",
            }));
        libraries.Add(new ShaderLibrary(
            "icicle_fp",
            new Dictionary<string, string>
            {
                ["./view_mode.wesl"] = """
                    import icicle_draw::view_mode::neutral_lit as neutral_lit_by;
                    fn neutral_lit(x: f32) -> f32 { return neutral_lit_by(x + 1.0); }
                    """,
            }));

        var code = libraries.Link("icicle_fp::view_mode", CapabilityTier.T1).Code;
        Assert.Contains("fn neutral_lit_1(x: f32) -> f32 { return x * 0.5; }", code, StringComparison.Ordinal);
        Assert.Contains("fn neutral_lit(x: f32) -> f32 { return neutral_lit_1(x + 1.0); }", code, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkEvaluatesCapabilityTierAndBooleanExpressionsAcrossAllContexts()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "icicle",
            new Dictionary<string, string>
            {
                ["./texture.wesl"] = """
                    @if(icicle_tier_t2) const path = 2u;
                    @elif(icicle_tier_t1) const path = 1u;
                    @else const path = 0u;
                    fn sample_path() -> u32 { return path; }
                    """,
                ["./complex.wesl"] = """
                    @if((acme_a || acme_b) && !acme_off) const mode_val = 10u;
                    @elif(acme_c && !acme_unset) const mode_val = 20u;
                    @else const mode_val = 30u;

                    struct Varyings {
                      @location(0) uv: vec2f,
                      @if(acme_vis) @location(1) @interpolate(flat) vis_id: u32,
                      @if(acme_a) @location(2) extra: f32
                      @else @location(2) extra: u32
                    }

                    fn eval(x: u32) -> u32 {
                      var acc = mode_val;
                      @if(acme_vis) acc += x;
                      @if(acme_a && !acme_off) {
                        acc += 100u;
                      } @elif(acme_b) {
                        acc += 200u;
                      } @else {
                        acc += 300u;
                      }
                      return acc;
                    }
                    """,
            }));

        var paths = new[] { CapabilityTier.T0, CapabilityTier.T1, CapabilityTier.T2 }
            .Select(tier => PathConstRegex().Match(libraries.Link("icicle::texture", tier).Code).Groups[1].Value)
            .ToArray();
        Assert.Equal(["0u", "1u", "2u"], paths);

        var branch1 = libraries.Link(
            "icicle::complex",
            CapabilityTier.T1,
            conditions: new Dictionary<string, bool> { ["acme_a"] = true, ["acme_vis"] = true }).Code;
        Assert.Contains("const mode_val = 10u;", branch1, StringComparison.Ordinal);
        Assert.Contains("vis_id: u32,", branch1, StringComparison.Ordinal);
        Assert.Contains("extra: f32", branch1, StringComparison.Ordinal);
        Assert.DoesNotContain("extra: u32", branch1, StringComparison.Ordinal);
        Assert.Contains("acc += x;", branch1, StringComparison.Ordinal);
        Assert.Contains("acc += 100u;", branch1, StringComparison.Ordinal);
        Assert.DoesNotContain("200u", branch1, StringComparison.Ordinal);
        Assert.DoesNotContain("300u", branch1, StringComparison.Ordinal);

        var branch2 = libraries.Link(
            "icicle::complex",
            CapabilityTier.T1,
            conditions: new Dictionary<string, bool> { ["acme_c"] = true, ["acme_b"] = true, ["acme_off"] = true }).Code;
        Assert.Contains("const mode_val = 20u;", branch2, StringComparison.Ordinal);
        Assert.DoesNotContain("vis_id", branch2, StringComparison.Ordinal);
        Assert.Contains("extra: u32", branch2, StringComparison.Ordinal);
        Assert.DoesNotContain("acc += x;", branch2, StringComparison.Ordinal);
        Assert.Contains("acc += 200u;", branch2, StringComparison.Ordinal);

        var fallback = libraries.Link("icicle::complex", CapabilityTier.T1).Code;
        Assert.Contains("const mode_val = 30u;", fallback, StringComparison.Ordinal);
        Assert.Contains("acc += 300u;", fallback, StringComparison.Ordinal);

        // Orphan @elif / @else throws.
        var bad = new ShaderLibraries();
        bad.Add(new ShaderLibrary("bad_lib", new Dictionary<string, string> { ["./m.wesl"] = "@else const x = 1u;\n" }));
        Assert.Throws<InvalidOperationException>(() => bad.Link("bad_lib::m", CapabilityTier.T1));
    }

    [Fact]
    public void LinkHoistsAndDeduplicatesDirectivesForReachableModulesOnly()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "icicle",
            new Dictionary<string, string>
            {
                ["./main.wesl"] = """
                    import icicle::half::one;
                    import icicle::half2::two;
                    import icicle::unused::never_called;
                    fn main_val() -> f32 { return one() + two(); }
                    """,
                ["./half.wesl"] = """
                    @if(icicle_feature_shader_f16) enable f16;
                    diagnostic(off, derivative_uniformity);
                    @if(icicle_feature_shader_f16) fn one() -> f32 { return f32(1.0h); }
                    @else fn one() -> f32 { return 1.0; }
                    """,
                ["./half2.wesl"] = """
                    @if(icicle_feature_shader_f16) enable f16, clip_distances;
                    diagnostic( off , derivative_uniformity );
                    requires readonly_and_readwrite_storage_textures;
                    fn two() -> f32 { return 2.0; }
                    """,
                ["./unused.wesl"] = """
                    enable subgroups;
                    fn never_called() -> f32 { return 0.0; }
                    """,
            }));

        var withF16 = libraries.Link("icicle::main", CapabilityTier.T1, features: ["shader-f16"]);
        var trimmed = withF16.Code.TrimStart();
        Assert.StartsWith("enable f16;", trimmed, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(withF16.Code, @"\benable f16;"));
        Assert.Equal(1, Regex.Count(withF16.Code, @"\benable clip_distances;"));
        Assert.Equal(1, Regex.Count(withF16.Code, @"\brequires readonly_and_readwrite_storage_textures;"));
        Assert.Equal(1, Regex.Count(withF16.Code, @"\bdiagnostic\s*\("));
        Assert.Contains("1.0h", withF16.Code, StringComparison.Ordinal);
        // Directive from an unreferenced module must not leak in.
        Assert.DoesNotContain("subgroups", withF16.Code, StringComparison.Ordinal);

        var without = libraries.Link("icicle::main", CapabilityTier.T1);
        Assert.DoesNotContain("enable f16;", without.Code, StringComparison.Ordinal);
        Assert.DoesNotContain("1.0h", without.Code, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkRejectsUnnamespacedTierAndFeatureConditions()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(IcicleLighting);

        var exRim = Assert.Throws<InvalidOperationException>(() =>
            libraries.Link("icicle::lighting", CapabilityTier.T1, conditions: new Dictionary<string, bool> { ["rim"] = true }));
        Assert.Contains("rim", exRim.Message, StringComparison.Ordinal);
        Assert.Contains("namespace", exRim.Message, StringComparison.Ordinal);

        var exTier = Assert.Throws<InvalidOperationException>(() =>
            libraries.Link("icicle::lighting", CapabilityTier.T1, conditions: new Dictionary<string, bool> { ["icicle_tier_t2"] = true }));
        Assert.Contains("icicle_tier_t2", exTier.Message, StringComparison.Ordinal);
        Assert.Contains("tier", exTier.Message, StringComparison.Ordinal);

        var exFeature = Assert.Throws<InvalidOperationException>(() =>
            libraries.Link("icicle::lighting", CapabilityTier.T1, conditions: new Dictionary<string, bool> { ["icicle_feature_subgroups"] = true }));
        Assert.Contains("icicle_feature_subgroups", exFeature.Message, StringComparison.Ordinal);
        Assert.Contains("feature", exFeature.Message, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() =>
            libraries.Link("icicle::lighting", CapabilityTier.T1, conditions: new Dictionary<string, bool> { ["acme_"] = true }));
        Assert.Throws<InvalidOperationException>(() =>
            libraries.Link("icicle::lighting", CapabilityTier.T1, conditions: new Dictionary<string, bool> { ["acme_bad-name"] = true }));
    }

    [Fact]
    public void LinkSubstitutesConstantsSkipsCommentsAndStringsPreservesColumnsAndRejectsMissing()
    {
        const string poolSrc =
            "// constants::ignored_line\n" +
            "/* outer /* constants::ignored_nested */ constants::ignored_outer */\n" +
            "@group(constants::pool_group) @binding(constants::pool_binding) var<storage, read> pool: array<u32>;\n" +
            "@if(acme_dead) @group(constants::dead_group) @binding(0) var<uniform> dead_u: u32;\n" +
            "fn first() -> u32 { return pool[0]; }\n";

        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "icicle",
            new Dictionary<string, string>
            {
                ["./pool.wesl"] = poolSrc,
                ["./main.wesl"] = """
                    import icicle::pool::first;
                    @compute @workgroup_size(1) fn main() { _ = first(); }
                    """,
            }));
        // Unreferenced library with its own missing constants must not break unrelated links.
        libraries.Add(new ShaderLibrary(
            "unused_pool",
            new Dictionary<string, string>
            {
                ["./lib.wesl"] = "@group(constants::other_group) @binding(constants::other_binding) var<storage, read> other: array<u32>;\n",
            }));

        var linked13 = libraries.Link(
            "icicle::main",
            CapabilityTier.T1,
            constants: new Dictionary<string, int> { ["pool_group"] = 1, ["pool_binding"] = 3 });
        var linked05 = libraries.Link(
            "icicle::main",
            CapabilityTier.T1,
            constants: new Dictionary<string, int> { ["pool_binding"] = 5, ["pool_group"] = 0 });

        Assert.Contains("@group(1) @binding(3) var<storage, read> pool: array<u32>;", linked13.Code, StringComparison.Ordinal);
        Assert.Contains("@group(0) @binding(5) var<storage, read> pool: array<u32>;", linked05.Code, StringComparison.Ordinal);

        // Column of `var<storage, read> pool` after substituted `constants::` stays exact on line 3.
        var expectedCol = "@group(constants::pool_group) @binding(constants::pool_binding) ".Length + 1;
        var varLoc = linked13.Locate(linked13.Code.IndexOf("var<storage, read> pool", StringComparison.Ordinal));
        Assert.Equal(new ShaderLocation("icicle::pool", 3, expectedCol), varLoc);

        // Missing constant referenced by a reachable active declaration throws clearly.
        var missing = Assert.Throws<InvalidOperationException>(() =>
            libraries.Link(
                "icicle::main",
                CapabilityTier.T1,
                constants: new Dictionary<string, int> { ["pool_group"] = 1 }));
        Assert.Contains("constants::pool_binding", missing.Message, StringComparison.Ordinal);
        Assert.Contains("icicle::pool", missing.Message, StringComparison.Ordinal);

        // Quoted string literal containing constants:: is ignored by the lexer.
        var strLib = new ShaderLibraries();
        strLib.Add(new ShaderLibrary(
            "str_test",
            new Dictionary<string, string>
            {
                ["./m.wesl"] = "const tag = \"constants::not_a_const\";\n",
            }));
        Assert.Contains("\"constants::not_a_const\"", strLib.Link("str_test::m", CapabilityTier.T1).Code, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkTreeShakesUnreferencedBindingsAndRespectsEntryPointsAndCycles()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "dep",
            new Dictionary<string, string>
            {
                ["./lib.wesl"] = """
                    struct UsedUniform { v: vec4f }
                    struct UnusedUniform { u: vec4f }
                    @group(0) @binding(0) var<uniform> used_buf: UsedUniform;
                    @group(0) @binding(1) var<uniform> unused_buf: UnusedUniform;
                    const wg_size = 64u;
                    const unused_const = 999u;
                    fn read_used(p: ptr<function, UsedUniform>) -> f32 { return (*p).v.x + used_buf.v.y; }
                    fn read_unused() -> f32 { return unused_buf.u.x + f32(unused_const); }
                    fn ping(n: u32) -> u32 { if (n == 0u) { return 0u; } return pong(n - 1u); }
                    fn pong(n: u32) -> u32 { return ping(n); }
                    """,
            }));
        libraries.Add(new ShaderLibrary(
            "root_pkg",
            new Dictionary<string, string>
            {
                ["./main.wesl"] = """
                    import dep::{UsedUniform, wg_size, read_used, read_unused, ping};
                    @compute @workgroup_size(wg_size) fn kept() {
                      var u = UsedUniform(vec4f(1.0));
                      _ = read_used(&u);
                      @if(acme_enable_unused) _ = read_unused();
                    }
                    @compute @workgroup_size(1) fn dropped() {
                      _ = read_unused();
                      _ = ping(1u);
                    }
                    """,
            }));

        var onlyKept = libraries.Link("root_pkg::main", CapabilityTier.T1, entryPoints: ["kept"]).Code;
        Assert.Contains("used_buf", onlyKept, StringComparison.Ordinal);
        Assert.Contains("const wg_size = 64u;", onlyKept, StringComparison.Ordinal);
        Assert.DoesNotContain("unused_buf", onlyKept, StringComparison.Ordinal);
        Assert.DoesNotContain("UnusedUniform", onlyKept, StringComparison.Ordinal);
        Assert.DoesNotContain("unused_const", onlyKept, StringComparison.Ordinal);
        Assert.DoesNotContain("fn dropped", onlyKept, StringComparison.Ordinal);

        // Mutual recursion terminates cleanly.
        var withCycle = libraries.Link("root_pkg::main", CapabilityTier.T1, entryPoints: ["dropped"]).Code;
        Assert.Contains("fn ping(", withCycle, StringComparison.Ordinal);
        Assert.Contains("fn pong(", withCycle, StringComparison.Ordinal);
        Assert.DoesNotContain("fn kept", withCycle, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkHandlesForLoopScopeShadowingAndStructMemberCommaInsertion()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "m",
            new Dictionary<string, string>
            {
                ["./a.wesl"] = "const idx = 7u;\n",
                ["./main.wesl"] = """
                    import m::a::idx as shared_idx;
                    struct Compact {
                      @if(acme_x) x: f32
                      @if(acme_y) y: u32
                    }
                    fn sum() -> u32 {
                      var total = 0u;
                      for (var idx = shared_idx; idx < 10u; idx++) {
                        total += idx;
                      }
                      return total + shared_idx;
                    }
                    """,
            }));

        var code = libraries.Link(
            "m::main",
            CapabilityTier.T1,
            conditions: new Dictionary<string, bool> { ["acme_x"] = true, ["acme_y"] = true }).Code;

        Assert.Contains("x: f32,", code, StringComparison.Ordinal);
        Assert.Contains("y: u32", code, StringComparison.Ordinal);
        Assert.Contains("for (var idx = idx; idx < 10u; idx++)", code, StringComparison.Ordinal);
        Assert.Contains("return total + idx;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkHandlesConditionalImportsInactiveSymbolsErrorsLocalPtrAndUtf16Columns()
    {
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "opt",
            new Dictionary<string, string>
            {
                ["./a.wesl"] = "const val = 1u;\n@if(opt_extra) fn extra() -> u32 { return 9u; }\n",
                ["./b.wesl"] = "const val = 2u;\n",
                ["./main.wesl"] =
                    "@if(opt_use_b) import opt::b::val;\n" +
                    "@else import opt::a::val;\n" +
                    "import opt::a::extra;\n" +
                    "/* 😀 */ fn pick() -> u32 {\n" +
                    "  let ptr = 0u;\n" +
                    "  if ptr < val { @if(opt_extra) return extra(); }\n" +
                    "  return val;\n" +
                    "}\n",
            }));

        // Importing a conditionally inactive symbol succeeds when unreferenced.
        var aLinked = libraries.Link("opt::main", CapabilityTier.T1);
        Assert.Contains("const val = 1u;", aLinked.Code, StringComparison.Ordinal);
        Assert.DoesNotContain("const val = 2u;", aLinked.Code, StringComparison.Ordinal);
        // UTF-16 column after surrogate pair emoji "/* 😀 */ " (3 + 2 + 4 = 9 code units -> col 10).
        var fnLoc = aLinked.Locate(aLinked.Code.IndexOf("fn pick()", StringComparison.Ordinal));
        Assert.Equal(new ShaderLocation("opt::main", 4, 10), fnLoc);

        var bLinked = libraries.Link(
            "opt::main",
            CapabilityTier.T1,
            conditions: new Dictionary<string, bool> { ["opt_use_b"] = true, ["opt_extra"] = true });
        Assert.Contains("const val = 2u;", bLinked.Code, StringComparison.Ordinal);
        Assert.Contains("return extra();", bLinked.Code, StringComparison.Ordinal);

        // Referencing a conditionally inactive symbol throws.
        var badRef = new ShaderLibraries();
        badRef.Add(new ShaderLibrary(
            "bad_ref",
            new Dictionary<string, string>
            {
                ["./a.wesl"] = "@if(opt_extra) fn extra() -> u32 { return 9u; }\n",
                ["./m.wesl"] = "import bad_ref::a::extra;\nfn f() -> u32 { return extra(); }\n",
            }));
        Assert.Throws<InvalidOperationException>(() => badRef.Link("bad_ref::m", CapabilityTier.T1));

        // Importing a symbol that does not exist in any branch throws immediately.
        var missingSym = new ShaderLibraries();
        missingSym.Add(new ShaderLibrary(
            "missing_sym",
            new Dictionary<string, string>
            {
                ["./a.wesl"] = "const ok = 1u;\n",
                ["./m.wesl"] = "import missing_sym::a::nope;\nfn f() {}\n",
            }));
        Assert.Throws<InvalidOperationException>(() => missingSym.Link("missing_sym::m", CapabilityTier.T1));

        // Unterminated nested block comment throws.
        var badComment = new ShaderLibraries();
        badComment.Add(new ShaderLibrary(
            "bad_comment",
            new Dictionary<string, string>
            {
                ["./m.wesl"] = "/* outer /* inner */ still open\nfn f() {}\n",
            }));
        Assert.Throws<InvalidOperationException>(() => badComment.Link("bad_comment::m", CapabilityTier.T1));
    }
}

[Collection("RenderLlvmpipeGpu")]
public sealed class WeslLinkerGpuTests
{
    private static readonly ShaderLibrary IcicleGpuLib = new(
        "icicle",
        new Dictionary<string, string>
        {
            ["./lighting.wesl"] = """
                struct Light { direction: vec3f, color: vec3f }
                fn shade(n: vec3f, l: Light) -> vec3f { return l.color * saturate(dot(n, l.direction)); }
                """,
            ["./texture.wesl"] = """
                @if(icicle_tier_t2) fn page_scale() -> f32 { return 0.5; }
                @elif(icicle_tier_t1) fn page_scale() -> f32 { return 0.25; }
                @else fn page_scale() -> f32 { return 1.0; }
                """,
        });

    private static readonly ShaderLibrary AcmeGpuLib = new(
        "acme_toon",
        new Dictionary<string, string>
        {
            ["./model.wesl"] = """
                import icicle::lighting::Light;
                fn shade(n: vec3f, l: Light) -> vec3f { return step(vec3f(0.5), l.color * dot(n, l.direction)); }
                """,
            ["./main.wesl"] = """
                import icicle::lighting;
                import icicle::lighting::Light;
                import icicle::texture::page_scale;
                import acme_toon::model;

                @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
                  let uv = vec2f(f32(i & 1u), f32(i >> 1u)) * page_scale();
                  return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
                }

                @fragment fn fs() -> @location(0) vec4f {
                  let l = Light(vec3f(0.0, 1.0, 0.0), vec3f(1.0));
                  let n = vec3f(0.0, 1.0, 0.0);
                  var lit = lighting::shade(n, l);
                  @if(acme_toon_rim) lit += model::shade(n, l);
                  return vec4f(lit, 1.0);
                }
                """,
        });

    private static async Task<IReadOnlyList<GpuCompilationMessage>> CompileAsync(IGpuDevice device, string code)
    {
        device.PushErrorScope(GpuErrorFilter.Validation);
        using var module = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "wesl-test", Code = code });
        _ = await device.PopErrorScopeAsync();
        var info = await module.GetCompilationInfoAsync();
        return info.Messages;
    }

    [Theory]
    [InlineData(CapabilityTier.T0)]
    [InlineData(CapabilityTier.T1)]
    [InlineData(CapabilityTier.T2)]
    public async Task LlvmpipeCompilesAllTierAndRimVariantsWithoutDiagnostics(CapabilityTier tier)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var libraries = new ShaderLibraries();
        libraries.Add(IcicleGpuLib);
        libraries.Add(AcmeGpuLib);

        foreach (var rim in new[] { false, true })
        {
            var linked = libraries.Link(
                "acme_toon::main",
                tier,
                conditions: new Dictionary<string, bool> { ["acme_toon_rim"] = rim });
            var messages = await CompileAsync(session.Device, linked.Code);
            Assert.Empty(messages);
        }
    }

    [Fact]
    public async Task LlvmpipeCompileErrorMapsBackToOriginalWeslModuleAndLine()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "acme_toon",
            new Dictionary<string, string>
            {
                ["./broken.wesl"] = "fn ok() -> f32 { return 1.0; }\nfn broken() -> f32 { return 1u; }\n",
            }));

        var linked = libraries.Link("acme_toon::broken", CapabilityTier.T1);
        var messages = await CompileAsync(session.Device, linked.Code);
        var error = Assert.Single(messages, m => m.Type == GpuCompilationMessageType.Error);

        var loc = linked.Locate(error.Offset);
        Assert.Equal("acme_toon::broken", loc.Module);
        Assert.Equal(2, loc.Line);
    }

    [Fact]
    public async Task LlvmpipeCompilesMultiModuleDrawStyleShaderAcrossVariants()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "icicle_geometry",
            new Dictionary<string, string>
            {
                ["./lib.wesl"] = """
                    /* nested /* block comment constants::ignored */ test */
                    @group(constants::geometry_group) @binding(constants::geometry_binding)
                    var<storage, read> geometry: array<u32>;
                    @group(0) @binding(9) var<uniform> unused_geom_cfg: vec4u;

                    fn word(idx: u32) -> u32 { return geometry[idx]; }
                    fn position(v: u32) -> vec3f {
                      return vec3f(bitcast<f32>(word(v * 3u)), bitcast<f32>(word(v * 3u + 1u)), bitcast<f32>(word(v * 3u + 2u)));
                    }
                    fn unused_helper() -> u32 { return unused_geom_cfg.x; }
                    """,
            }));
        libraries.Add(new ShaderLibrary(
            "icicle_material_table",
            new Dictionary<string, string>
            {
                ["./lib.wesl"] = """
                    @group(constants::materials_group) @binding(constants::materials_binding)
                    var<storage, read> materials: array<vec4u>;

                    struct Header { params: u32, alpha_cutoff: f32 }

                    // Intentionally collides with icicle_geometry::word.
                    fn word(slot: u32) -> vec4u { return materials[slot * 2u]; }
                    fn header(slot: u32) -> Header {
                      let r = word(slot);
                      return Header(r.x, bitcast<f32>(r.y));
                    }
                    """,
            }));
        libraries.Add(new ShaderLibrary(
            "icicle_pbr_params",
            new Dictionary<string, string>
            {
                ["./lib.wesl"] = """
                    import icicle_material_table::materials;
                    struct Params { base_color: vec3f, alpha: f32 }
                    fn load(base: u32) -> Params {
                      let row = materials[base];
                      return Params(bitcast<vec3f>(row.xyz), bitcast<f32>(row.w));
                    }
                    """,
            }));
        libraries.Add(new ShaderLibrary(
            "icicle",
            new Dictionary<string, string>
            {
                ["./shading.wesl"] = """
                    struct SurfaceInput { world: vec3f, normal: vec3f, front: bool }
                    struct LightSample { direction: vec3f, color: vec3f }
                    """,
                ["./pbr.wesl"] = """
                    import package::shading::{
                      SurfaceInput,
                      LightSample,
                    };
                    import icicle_pbr_params::Params;

                    struct Surface { albedo: vec3f, alpha: f32, normal: vec3f }
                    fn surface(p: Params, i: SurfaceInput) -> Surface {
                      return Surface(p.base_color, p.alpha, normalize(i.normal));
                    }
                    fn coverage(p: Params, i: SurfaceInput) -> f32 { return p.alpha; }
                    fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
                      return s.albedo * l.color * saturate(dot(s.normal, l.direction));
                    }
                    """,
            }));
        libraries.Add(new ShaderLibrary(
            "icicle_draw",
            new Dictionary<string, string>
            {
                ["./lib.wesl"] = """
                    import icicle_geometry::position;
                    import icicle::shading::{SurfaceInput, LightSample};

                    struct View { clip_from_world: mat4x4f, sun_dir: vec4f, sun_col: vec4f }
                    @group(0) @binding(0) var<uniform> view: View;
                    @group(0) @binding(2) var<storage, read> visible: array<vec2u>;
                    @if(icicle_tier_t0) @group(0) @binding(5) var<uniform> bucket: vec4u;

                    @if(icicle_tier_t0) fn first_visible() -> u32 { return bucket.x; }
                    @if(!icicle_tier_t0) fn first_visible() -> u32 { return 0u; }

                    struct Varyings {
                      @builtin(position) @invariant clip: vec4f,
                      @location(0) world: vec3f,
                      @location(1) @interpolate(flat) material: u32,
                      @if(icicle_vis_id) @location(2) @interpolate(flat) vis_id: u32,
                    }

                    fn vertex(vi: u32, ii: u32) -> Varyings {
                      var out: Varyings;
                      let index = first_visible() + ii;
                      let entry = visible[index];
                      let w = position(entry.y + vi);
                      out.clip = view.clip_from_world * vec4f(w, 1.0);
                      out.world = w;
                      out.material = entry.x;
                      @if(icicle_vis_id) out.vis_id = ((index << 7u) | (vi / 3u)) + 1u;
                      return out;
                    }

                    fn dynamic_light_count() -> u32 { return 1u; }
                    """,
                ["./opaque/pbr.wesl"] = """
                    import icicle::pbr as model;
                    import icicle_pbr_params as params;
                    import icicle_draw::{view, vertex, Varyings};
                    import icicle_material_table::header;
                    import icicle::shading::{SurfaceInput, LightSample};

                    // Colliding struct name with model::Surface in the entry module itself.
                    struct Surface { tag: u32 }

                    @if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, mat: u32) {
                      let h = header(mat);
                      if (model::coverage(params::load(h.params), input) < h.alpha_cutoff) { discard; }
                    }
                    @else fn alpha_test(input: SurfaceInput, mat: u32) {}

                    @vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
                      return vertex(v, i);
                    }

                    @fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> @location(0) vec4f {
                      let input = SurfaceInput(in.world, vec3f(0.0, 1.0, 0.0), front);
                      alpha_test(input, in.material);
                      let h = header(in.material);
                      let s: model::Surface = model::surface(params::load(h.params), input);
                      let marker = Surface(icicle_draw::dynamic_light_count());
                      let l = LightSample(normalize(view.sun_dir.xyz), view.sun_col.rgb);
                      var lit = model::direct(s, l, vec3f(0.0, 0.0, 1.0));
                      @if(icicle_vis_id) {
                        lit += vec3f(f32(in.vis_id & 1u) * 0.001);
                      }
                      return vec4f(lit * f32(marker.tag), s.alpha);
                    }
                    """,
            }));

        var constants = new Dictionary<string, int>
        {
            ["geometry_group"] = 0,
            ["geometry_binding"] = 1,
            ["materials_group"] = 0,
            ["materials_binding"] = 3,
        };

        foreach (var tier in new[] { CapabilityTier.T0, CapabilityTier.T1 })
        foreach (var visId in new[] { false, true })
        foreach (var alphaMask in new[] { false, true })
        {
            var linked = libraries.Link(
                "icicle_draw::opaque::pbr",
                tier,
                conditions: new Dictionary<string, bool>
                {
                    ["icicle_vis_id"] = visId,
                    ["icicle_alpha_mask"] = alphaMask,
                },
                constants: constants);

            Assert.DoesNotContain("unused_geom_cfg", linked.Code, StringComparison.Ordinal);
            Assert.Equal(tier == CapabilityTier.T0, linked.Code.Contains("var<uniform> bucket:", StringComparison.Ordinal));
            Assert.Equal(visId, linked.Code.Contains("vis_id", StringComparison.Ordinal));

            var messages = await CompileAsync(session.Device, linked.Code);
            Assert.True(
                messages.All(m => m.Type != GpuCompilationMessageType.Error),
                $"Compile failed for ({tier}, visId={visId}, alphaMask={alphaMask}):\n" +
                string.Join("\n", messages.Select(m => $"{m.Type} {m.LineNum}:{m.LinePos} {m.Message}")) +
                "\n--- WGSL ---\n" + linked.Code);
        }
    }

    [Fact]
    public async Task LlvmpipeExecutesLinkedComputePipelineWithMangledCollisionsAndConstants()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "pool_a",
            new Dictionary<string, string>
            {
                ["./lib.wesl"] = """
                    @group(constants::in_group) @binding(constants::in_binding)
                    var<storage, read> src: array<u32>;
                    @group(0) @binding(7) var<uniform> unused_binding: vec4u;
                    fn word(i: u32) -> u32 { return src[i] + 10u; }
                    fn read_a(i: u32) -> u32 { return word(i); }
                    """,
            }));
        libraries.Add(new ShaderLibrary(
            "pool_b",
            new Dictionary<string, string>
            {
                ["./helpers.wesl"] = """
                    @if(icicle_tier_t2) fn tier_bonus() -> u32 { return 3u; }
                    @elif(icicle_tier_t1) fn tier_bonus() -> u32 { return 2u; }
                    @else fn tier_bonus() -> u32 { return 1u; }
                    """,
                ["./lib.wesl"] = """
                    import package::helpers::tier_bonus;
                    fn word(v: u32) -> u32 { return v * 2u + tier_bonus(); }
                    """,
            }));
        libraries.Add(new ShaderLibrary(
            "job",
            new Dictionary<string, string>
            {
                ["./main.wesl"] = """
                    import pool_a::read_a;
                    import pool_b as model;
                    @group(constants::out_group) @binding(constants::out_binding)
                    var<storage, read_write> dst: array<u32>;

                    const wg_x = 4u;

                    @compute @workgroup_size(wg_x)
                    fn main(@builtin(global_invocation_id) gid: vec3u) {
                      let i = gid.x;
                      if (i >= arrayLength(&dst)) { return; }
                      let word = read_a(i);
                      var result = model::word(word);
                      @if(job_add_five) result += 5u;
                      dst[i] = result;
                    }
                    """,
            }));

        var linked = libraries.Link(
            "job::main",
            CapabilityTier.T1,
            conditions: new Dictionary<string, bool> { ["job_add_five"] = true },
            constants: new Dictionary<string, int>
            {
                ["in_group"] = 0,
                ["in_binding"] = 0,
                ["out_group"] = 0,
                ["out_binding"] = 1,
            });

        Assert.DoesNotContain("unused_binding", linked.Code, StringComparison.Ordinal);

        using var module = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "linked-compute", Code = linked.Code });
        var info = await module.GetCompilationInfoAsync();
        Assert.Empty(info.Messages);

        using var pipeline = await device.CreateComputePipelineAsync(new GpuComputePipelineDescriptor
        {
            Label = "linked-compute-pipe",
            Compute = new GpuProgrammableStage { Module = module, EntryPoint = "main" },
        });

        uint[] input = [1u, 2u, 3u, 4u];
        var bytes = (ulong)(input.Length * sizeof(uint));
        var inBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "in",
            Size = bytes,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
        });
        var outBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "out",
            Size = bytes,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopySrc,
        });
        device.Queue.WriteBuffer(inBuf, 0, MemoryMarshal.AsBytes(input.AsSpan()));

        using var bgl = pipeline.GetBindGroupLayout(0);
        using var bg = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "bg",
            Layout = bgl,
            Entries =
            [
                GpuBindGroupEntry.FromBuffer(0, inBuf),
                GpuBindGroupEntry.FromBuffer(1, outBuf),
            ],
        });

        using var encoder = device.CreateCommandEncoder();
        using (var pass = encoder.BeginComputePass())
        {
            pass.SetPipeline(pipeline);
            pass.SetBindGroup(0, bg);
            pass.DispatchWorkgroups(1);
            pass.End();
        }
        using var cmd = encoder.Finish();
        device.Queue.Submit([cmd]);

        var readback = await session.ReadBufferAsync(outBuf);
        var actual = MemoryMarshal.Cast<byte, uint>(readback.AsSpan()).ToArray();
        // For x in [1,2,3,4]: ((x + 10) * 2 + 2) + 5 = [29, 31, 33, 35].
        Assert.Equal([29u, 31u, 33u, 35u], actual);
    }

    [Fact]
    public async Task LlvmpipeCompilesControlFlowSwitchLoopAliasStorageTextureAndShadowing()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary(
            "cf",
            new Dictionary<string, string>
            {
                ["./lib.wesl"] = """
                    alias Scalar = f32;
                    const idx = 2u;
                    const mode_fast = 1u;
                    fn write(x: Scalar) -> Scalar { return x + 1.0; }
                    fn position(v: u32) -> Scalar { return f32(v) * 0.25; }
                    """,
                ["./main.wesl"] = """
                    import cf::{Scalar, idx as start_idx, mode_fast, write, position};
                    @group(0) @binding(0) var out_tex: texture_storage_2d<rgba16float, write>;
                    @id(0) override scale: f32 = 1.0;
                    const_assert mode_fast == 1u;

                    @compute @workgroup_size(1)
                    fn main(@builtin(global_invocation_id) gid: vec3u) {
                      let position = position(gid.x);
                      var acc: Scalar = write(position);
                      for (var idx = start_idx; idx < 4u; idx++) {
                        acc += f32(idx);
                      }
                      var k = 0u;
                      while k < 2u {
                        k += 1u;
                      }
                      loop {
                        if k >= 4u { break; }
                        continuing {
                          k += 1u;
                          break if k >= 4u;
                        }
                      }
                      switch gid.x {
                        @if(cf_fast) case mode_fast: { acc *= 2.0; }
                        default: { acc += 0.5; }
                      }
                      textureStore(out_tex, vec2u(0u, 0u), vec4f(acc * scale, 0.0, 0.0, 1.0));
                    }
                    """,
            }));

        foreach (var fast in new[] { false, true })
        {
            var linked = libraries.Link(
                "cf::main",
                CapabilityTier.T1,
                conditions: new Dictionary<string, bool> { ["cf_fast"] = fast });
            var messages = await CompileAsync(session.Device, linked.Code);
            Assert.True(
                messages.All(m => m.Type != GpuCompilationMessageType.Error),
                $"Compile failed (fast={fast}):\n" +
                string.Join("\n", messages.Select(m => $"{m.Type} {m.LineNum}:{m.LinePos} {m.Message}")) +
                "\n--- WGSL ---\n" + linked.Code);
        }
    }

    [Fact]
    public void LinkCachesIdenticalVariantsAndSeparatesConstantsConditionsAndLibraries()
    {
        var helper = new ShaderLibrary(
            "helper",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["./lib.wesl"] = "fn base_val() -> u32 { return 7u; }",
            });
        var root = new ShaderLibrary(
            "app",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["./main.wesl"] = """
                    import helper::base_val;
                    @if(app_flag)
                    fn extra() -> u32 { return 1u; }
                    @else
                    fn extra() -> u32 { return 2u; }
                    fn entry_a() -> u32 { return base_val() + extra() + u32(constants::k_a) + u32(constants::k_b); }
                    fn entry_b() -> u32 { return base_val(); }
                    """,
            });

        var first = WeslLinker.Link(new LinkShaderOptions
        {
            Libraries = [helper, root],
            Root = "app::main",
            Tier = CapabilityTier.T1,
            Features = ["feat-b", "feat-a"],
            Conditions = new Dictionary<string, bool> { ["app_flag"] = true, ["app_other"] = false },
            Constants = new Dictionary<string, int> { ["k_b"] = 20, ["k_a"] = 10 },
            EntryPoints = ["entry_b", "entry_a"],
        });
        var second = WeslLinker.Link(new LinkShaderOptions
        {
            Libraries = [root, helper],
            Root = "app::main",
            Tier = CapabilityTier.T1,
            Features = ["feat-a", "feat-b"],
            Conditions = new Dictionary<string, bool> { ["app_other"] = false, ["app_flag"] = true },
            Constants = new Dictionary<string, int> { ["k_a"] = 10, ["k_b"] = 20 },
            EntryPoints = ["entry_a", "entry_b"],
        });
        Assert.Same(first, second);

        var diffConst = WeslLinker.Link(new LinkShaderOptions
        {
            Libraries = [helper, root],
            Root = "app::main",
            Tier = CapabilityTier.T1,
            Features = ["feat-a", "feat-b"],
            Conditions = new Dictionary<string, bool> { ["app_flag"] = true, ["app_other"] = false },
            Constants = new Dictionary<string, int> { ["k_a"] = 99, ["k_b"] = 20 },
            EntryPoints = ["entry_a", "entry_b"],
        });
        Assert.NotSame(first, diffConst);
        Assert.Contains("99", diffConst.Code, StringComparison.Ordinal);

        var diffCond = WeslLinker.Link(new LinkShaderOptions
        {
            Libraries = [helper, root],
            Root = "app::main",
            Tier = CapabilityTier.T1,
            Features = ["feat-a", "feat-b"],
            Conditions = new Dictionary<string, bool> { ["app_flag"] = false, ["app_other"] = false },
            Constants = new Dictionary<string, int> { ["k_a"] = 10, ["k_b"] = 20 },
            EntryPoints = ["entry_a", "entry_b"],
        });
        Assert.NotSame(first, diffCond);
        Assert.Contains("return 2u;", diffCond.Code, StringComparison.Ordinal);

        var altHelper = new ShaderLibrary(
            "helper",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["./lib.wesl"] = "fn base_val() -> u32 { return 42u; }",
            });
        var diffLib = WeslLinker.Link(new LinkShaderOptions
        {
            Libraries = [altHelper, root],
            Root = "app::main",
            Tier = CapabilityTier.T1,
            Features = ["feat-a", "feat-b"],
            Conditions = new Dictionary<string, bool> { ["app_flag"] = true, ["app_other"] = false },
            Constants = new Dictionary<string, int> { ["k_a"] = 10, ["k_b"] = 20 },
            EntryPoints = ["entry_a", "entry_b"],
        });
        Assert.NotSame(first, diffLib);
        Assert.Contains("42u", diffLib.Code, StringComparison.Ordinal);

        Assert.Same(Icicle.Render.ForwardPlus.ForwardPlusRenderer.BuildLibrary([]), Icicle.Render.ForwardPlus.ForwardPlusRenderer.BuildLibrary([]));
        Assert.Same(Icicle.Render.OpaqueGeometry.DrawShaders.BuildLibrary([]), Icicle.Render.OpaqueGeometry.DrawShaders.BuildLibrary([]));
        Assert.Same(Icicle.Render.VisibilityBuffer.VisibilityBufferRenderer.BuildLibrary([]), Icicle.Render.VisibilityBuffer.VisibilityBufferRenderer.BuildLibrary([]));
    }

    [Fact]
    public void ShadowEntryLinksVirtualGeometryPageResidencyGuard()
    {
        var model = Icicle.Render.Materials.BuiltInShadingModels.PositionOnly;
        var libs = new ShaderLibraries();
        libs.Add(Icicle.Render.Materials.BuiltInShadingModels.IcicleLibrary);
        libs.Add(Icicle.Render.Pools.GeometryPool.Library);
        libs.Add(Icicle.Render.OpaqueGeometry.ViewUniform.Library);
        libs.Add(Icicle.Render.Pools.InstancePool.Library);
        libs.Add(Icicle.Render.Materials.MaterialTable.Library);
        libs.Add(Icicle.Render.OpaqueGeometry.DrawShaders.BuildLibrary([model]));
        libs.Add(model.ParamsLibrary);
        libs.Add(model.Shader.Library);

        var linked = libs.Link(
            $"icicle_draw::shadow::{Icicle.Render.Materials.MaterialSchema.SnakeCase(model.Id)}",
            CapabilityTier.T1,
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, bool>(StringComparer.Ordinal) { ["icicle_alpha_mask"] = false },
            Icicle.Render.OpaqueGeometry.DrawShaders.DrawConstants,
            entryPoints: ["vs_picked"]);

        Assert.Contains("page_is_resident", linked.Code, StringComparison.Ordinal);
        Assert.Contains("no_page_base", linked.Code, StringComparison.Ordinal);
        Assert.Contains("instance_deformed", linked.Code, StringComparison.Ordinal);
    }

    // Drivers write a function out again wherever it is called, and take gigabytes and seconds for what that makes of a long one.
    [Theory]
    [InlineData("icicle_vis::resolve::icicle_pbr", "resolve")]
    [InlineData("icicle_forward_plus::opaque::icicle_pbr", "fs_surface")]
    [InlineData("icicle_draw::transparent::icicle_pbr", "fs")]
    [InlineData("icicle_draw::outline::icicle_toon", "fs")]
    public void AShaderLooksUpTheLightAroundASurfaceAndTheShadowOfTheSunAtOnePlace(string module, string entry)
    {
        var models = new[] { BuiltInShadingModels.Pbr, BuiltInShadingModels.Toon };
        var libraries = new ShaderLibraries();
        libraries.Add(BuiltInShadingModels.IcicleLibrary);
        libraries.Add(GeometryPool.Library);
        libraries.Add(ViewUniform.Library);
        libraries.Add(InstancePool.Library);
        libraries.Add(MaterialTable.Library);
        libraries.Add(new ShaderLibrary("icicle_texture", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = "fn sample(handle: u32, uv: vec2f, ddx: vec2f, ddy: vec2f) -> vec4f { return vec4f(uv, ddx); }\nfn sample_level(handle: u32, uv: vec2f, lod: f32) -> vec4f { return vec4f(uv, lod, 1.0); }\n",
        }));
        libraries.Add(Barycentrics.Library);
        libraries.Add(VisibilityBufferRenderer.BuildLibrary(models));
        libraries.Add(ForwardPlusRenderer.BuildLibrary(models));
        libraries.Add(DrawShaders.BuildLibrary(models));
        foreach (var model in models) libraries.Add(model.ParamsLibrary);

        var code = libraries.Link(
            module,
            CapabilityTier.T1,
            conditions: new Dictionary<string, bool>(StringComparer.Ordinal) { ["icicle_pbr_clearcoat"] = true, [SunPages.Condition] = true },
            constants: module.StartsWith("icicle_vis", StringComparison.Ordinal) ? VisibilityBufferRenderer.ResolveConstants : DrawShaders.DrawConstants).Code;

        var starts = Regex.Matches(code, @"\bfn (\w+)\s*\(");
        var bodies = starts.Select((start, i) => (start.Groups[1].Value, code[(start.Index + start.Length)..(i + 1 < starts.Count ? starts[i + 1].Index : code.Length)])).ToDictionary();
        int Copies(string from, string of) =>
            from == of ? 1 : Regex.Matches(bodies[from], @"\b(\w+)\s*\(").Sum(call => bodies.ContainsKey(call.Groups[1].Value) ? Copies(call.Groups[1].Value, of) : 0);
        Assert.Equal((1, 1, 1), (Copies(entry, "ddgi_cage"), Copies(entry, "near_field"), Copies(entry, "soft_sun_shadow")));
    }
}
