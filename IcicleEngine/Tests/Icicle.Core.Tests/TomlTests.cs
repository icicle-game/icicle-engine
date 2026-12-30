using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class TomlTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate IcicleEngine.slnx.");
    }

    [Fact]
    public void ParsesAllRealTomlFilesAcrossExamplesAndTemplatesWithZeroErrors()
    {
        var root = FindRepoRoot();
        string[] extensions = [".scene", ".material", ".vfx", ".anim", ".import", ".run", ".uid"];
        var files = new List<string>();
        foreach (var folder in new[] { "Templates", "Examples" })
        {
            var dir = Path.Combine(root, folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, "project.icicle", StringComparison.Ordinal) ||
                    extensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                {
                    files.Add(file);
                }
            }
        }

        Assert.True(files.Count >= 90, $"Expected at least 90 real TOML files, found {files.Count}.");

        var errors = new List<string>();
        foreach (var file in files)
        {
            try
            {
                var text = File.ReadAllText(file);
                var doc = TomlCodec.Parse(text);
                Assert.NotNull(doc);
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetRelativePath(root, file)}: {ex.Message}");
            }
        }
        Assert.Empty(errors);
    }

    [Fact]
    public void ParsesToml10And11SyntaxIncludingStringsNumbersTablesAndInlineTables()
    {
        const string input = """"
            # Leading comment
            bare_key-1 = "hello \b\t\n\f\r\"\\ \u0041 \U0001F600 \e"
            "quoted.key" = 'literal \n "quote"'
            '' = "empty key"
            a.b.c = 42
            ml_basic = """
            line1 \
              line2 ""ok"" """
            ml_literal = '''
            raw\path
            ''two'' '''
            dec_int = +1_000_000
            neg_int = -99_1
            hex_int = 0xdead_beef
            oct_int = 0o755
            bin_int = 0b1101_0110
            flt_exp = 1.5e-3
            flt_neg0 = -0.0
            flt_inf = inf
            flt_ninf = -inf
            flt_nan = nan
            flag_t = true
            flag_f = false
            arr = [
              1,
              2,
              3, # trailing comma
            ]
            inline_ml = {
              x = 1,
              y.z = "ok",
            }

            [section."dotted.sub"]
            v = 10

            [[items]]
            name = "first"
            [items.meta]
            k = 1

            [[items]]
            name = "second"
            """";

        var doc = TomlParser.Parse(input);
        Assert.Equal("hello \b\t\n\f\r\"\\ A 😀 \u001b", doc["bare_key-1"]!.GetValue<string>());
        Assert.Equal("literal \\n \"quote\"", doc["quoted.key"]!.GetValue<string>());
        Assert.Equal("empty key", doc[""]!.GetValue<string>());
        Assert.Equal(42L, doc["a"]!["b"]!["c"]!.GetValue<long>());
        Assert.Equal("line1 line2 \"\"ok\"\" ", doc["ml_basic"]!.GetValue<string>());
        Assert.Equal("raw\\path\n''two'' ", doc["ml_literal"]!.GetValue<string>());
        Assert.Equal(1_000_000L, doc["dec_int"]!.GetValue<long>());
        Assert.Equal(-991L, doc["neg_int"]!.GetValue<long>());
        Assert.Equal(0xdead_beefL, doc["hex_int"]!.GetValue<long>());
        Assert.Equal(493L, doc["oct_int"]!.GetValue<long>());
        Assert.Equal(214L, doc["bin_int"]!.GetValue<long>());
        Assert.Equal(1.5e-3, doc["flt_exp"]!.GetValue<double>(), 12);
        var neg0 = doc["flt_neg0"]!.GetValue<double>();
        Assert.True(neg0 == 0.0 && double.IsNegative(neg0));
        Assert.True(double.IsPositiveInfinity(doc["flt_inf"]!.GetValue<double>()));
        Assert.True(double.IsNegativeInfinity(doc["flt_ninf"]!.GetValue<double>()));
        Assert.True(double.IsNaN(doc["flt_nan"]!.GetValue<double>()));
        Assert.True(doc["flag_t"]!.GetValue<bool>());
        Assert.False(doc["flag_f"]!.GetValue<bool>());
        Assert.Equal([1L, 2L, 3L], doc["arr"]!.AsArray().Select(n => n!.GetValue<long>()));
        Assert.Equal(1L, doc["inline_ml"]!["x"]!.GetValue<long>());
        Assert.Equal("ok", doc["inline_ml"]!["y"]!["z"]!.GetValue<string>());
        Assert.Equal(10L, doc["section"]!["dotted.sub"]!["v"]!.GetValue<long>());
        var items = doc["items"]!.AsArray();
        Assert.Equal(2, items.Count);
        Assert.Equal("first", items[0]!["name"]!.GetValue<string>());
        Assert.Equal(1L, items[0]!["meta"]!["k"]!.GetValue<long>());
        Assert.Equal("second", items[1]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void EmitsCanonicalTomlGuidedBySchemaWithArrayTablesOperatorsAndNullConventions()
    {
        var f32 = new JsonObject { ["type"] = "number" };
        var leaf = new JsonObject { ["type"] = new JsonArray("string", "null") };
        var schema = new JsonObject
        {
            ["properties"] = new JsonObject
            {
                ["id"] = new JsonObject { ["type"] = "string" },
                ["format"] = new JsonObject { ["type"] = "string" },
                ["components"] = new JsonObject { ["type"] = "object" },
                ["entities"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["id"] = new JsonObject { ["type"] = "string" },
                            ["components"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["icicle.Transform"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["translation"] = new JsonObject { ["type"] = "array", ["items"] = f32 },
                                        },
                                    },
                                    ["icicle.Slots"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["clip"] = new JsonObject { ["type"] = "array", ["items"] = leaf },
                                            ["target"] = leaf.DeepClone(),
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            },
        };

        var doc = new JsonObject
        {
            ["format"] = "icicle.scene@1",
            ["id"] = "abc1234567",
            ["components"] = new JsonObject { ["icicle.Transform"] = 1 },
            ["entities"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "hero",
                    ["components"] = new JsonObject
                    {
                        ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(1, -0.0, 2.5) },
                        ["icicle.Slots"] = new JsonObject
                        {
                            ["clip"] = new JsonArray("icicle.animationClip:a", null),
                            ["target"] = null,
                        },
                    },
                },
                new JsonObject
                {
                    ["id"] = "empty",
                    ["components"] = new JsonObject(),
                }),
        };

        var text = TomlCodec.Emit(doc, schema);
        Assert.StartsWith("id = \"abc1234567\"\nformat = \"icicle.scene@1\"\n", text, StringComparison.Ordinal);
        Assert.Contains("[[entities]]\nid = \"hero\"\n", text, StringComparison.Ordinal);
        Assert.Contains("translation = [1.0, -0.0, 2.5]\n", text, StringComparison.Ordinal);
        Assert.Contains("clip = [\"icicle.animationClip:a\", \"\"]\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("target =", text, StringComparison.Ordinal);
        Assert.Contains("[entities.components]\n", text, StringComparison.Ordinal);

        // Operator objects ($-prefixed keys) remain inline.
        var opText = TomlEmitter.Emit(new JsonObject
        {
            ["culled"] = new JsonObject { ["$null"] = true },
            ["t"] = new JsonObject { ["$a"] = 1, ["b"] = 2 },
        });
        Assert.Equal("culled = { \"$null\" = true }\n\n[t]\n\"$a\" = 1\nb = 2\n", opText);

        // Round-trip negative zero, nan, inf, and control character escapes.
        var special = new JsonObject
        {
            ["s"] = "\u0000\b\t\n\f\r\u001f\u007f\"\\中",
            ["n0"] = -0.0,
            ["nan"] = double.NaN,
            ["inf"] = double.PositiveInfinity,
            ["ninf"] = double.NegativeInfinity,
        };
        var specialBack = TomlParser.Parse(TomlEmitter.Emit(special));
        Assert.Equal("\u0000\b\t\n\f\r\u001f\u007f\"\\中", specialBack["s"]!.GetValue<string>());
        Assert.True(double.IsNegative(specialBack["n0"]!.GetValue<double>()));
        Assert.True(double.IsNaN(specialBack["nan"]!.GetValue<double>()));
        Assert.True(double.IsPositiveInfinity(specialBack["inf"]!.GetValue<double>()));
        Assert.True(double.IsNegativeInfinity(specialBack["ninf"]!.GetValue<double>()));
    }

    [Fact]
    public void RejectsValuesNestedDeeperThanSixtyFourLevelsWithSyntaxError()
    {
        // A small stack keeps a missing depth limit from overflowing far beyond the test.
        Exception? arrays = null, tables = null;
        JsonObject? atLimit = null;
        var thread = new Thread(() =>
        {
            arrays = Record.Exception(() => TomlParser.Parse("a = " + new string('[', 100_000)));
            tables = Record.Exception(() => TomlParser.Parse("a = " + string.Concat(Enumerable.Repeat("{ b = ", 100_000))));
            atLimit = TomlParser.Parse("a = " + new string('[', 64) + new string(']', 64));
        }, maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();

        Assert.Contains("nested deeper than 64", Assert.IsType<TomlSyntaxError>(arrays).Message);
        Assert.Contains("nested deeper than 64", Assert.IsType<TomlSyntaxError>(tables).Message);
        Assert.NotNull(atLimit);
    }

    [Theory]
    [InlineData("x = { KEY = 1 }")]
    [InlineData("KEY = 1")]
    [InlineData("[KEY]")]
    [InlineData("[[KEY]]")]
    [InlineData("[t]\nKEY = 1")]
    public void RejectsDottedKeysAndTableHeadersNestedDeeperThanSixtyFourLevels(string template)
    {
        var deep = template.Replace("KEY", string.Join('.', Enumerable.Repeat("a", 100)), StringComparison.Ordinal);
        Assert.Contains("nested deeper than 64", Assert.Throws<TomlSyntaxError>(() => TomlParser.Parse(deep)).Message);

        var atLimit = template.Replace("KEY", string.Join('.', Enumerable.Repeat("a", 60)), StringComparison.Ordinal);
        Assert.NotNull(TomlParser.Parse(atLimit));
    }

    [Theory]
    [InlineData("KEY = 1")]
    [InlineData("[KEY]")]
    [InlineData("[[KEY]]")]
    public void RejectsAVeryLongDottedKeyWithoutBuildingItsTables(string template)
    {
        const int segments = 400_000;
        var deep = template.Replace("KEY", string.Join('.', Enumerable.Repeat("a", segments)), StringComparison.Ordinal);
        var allocated = Allocations.Measure(() => Assert.Throws<TomlSyntaxError>(() => TomlParser.Parse(deep)));
        // A segment costs its string and a list slot; a table for it would cost more than twice this limit.
        Assert.True(allocated < 64L * segments, $"allocated {allocated / segments} B per segment");
    }

    [Fact]
    public void CountsTableHeaderDepthTowardKeysInsideTheTable()
    {
        var path = string.Join('.', Enumerable.Repeat("a", 40));
        Assert.Contains("nested deeper than 64", Assert.Throws<TomlSyntaxError>(() => TomlParser.Parse($"[{path}]\n{path} = 1")).Message);
    }

    [Fact]
    public void RejectsInvalidTomlSyntaxWithLineAndColumnAndInvalidEmitValuesWithPath()
    {
        var syn = Assert.Throws<TomlSyntaxError>(() => TomlParser.Parse("a = 1\nx = [1, 2"));
        Assert.Equal(2, syn.Line);
        Assert.True(syn.Column >= 9);

        Assert.Throws<TomlSyntaxError>(() => TomlParser.Parse("a = 1\na = 2"));
        Assert.Throws<TomlSyntaxError>(() => TomlParser.Parse("a = 01"));
        Assert.Throws<TomlSyntaxError>(() => TomlParser.Parse("a = 1__2"));
        Assert.Throws<TomlSyntaxError>(() => TomlParser.Parse("a = \"\\uD800\""));
        Assert.Throws<TomlSyntaxError>(() => TomlParser.Parse("a = { b = 1 }\n[a]\nc = 2"));

        var surr = Assert.Throws<TomlValueError>(() => TomlEmitter.Emit(new JsonObject
        {
            ["a"] = new JsonObject { ["b"] = new JsonArray("ok", "x\ud800") },
        }));
        Assert.Equal("a.b[1]", surr.Path);

        var badNull = Assert.Throws<TomlValueError>(() => TomlEmitter.Emit(new JsonObject
        {
            ["items"] = new JsonArray(1, null),
        }));
        Assert.Equal("items[1]", badNull.Path);
    }
}
