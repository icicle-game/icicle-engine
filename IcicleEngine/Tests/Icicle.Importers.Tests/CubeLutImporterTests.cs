using System.Buffers.Binary;
using System.Text;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.Features;

namespace Icicle.Importers.Tests;

public sealed class CubeLutImporterTests
{
    private static async Task<ColorLut> ImportAsync(string text)
    {
        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]> { ["look.cube"] = Encoding.UTF8.GetBytes(text) });
        var imported = await ImportPipeline.ImportAssetAsync(CubeLutImporter.Definition, "look.cube", p => source.ReadAsync(p));
        return ColorLut.Decode(imported.Assets[""]);
    }

    [Fact]
    public async Task ACubeFileBecomesAColorLutWithRedChangingFastest()
    {
        var lut = await ImportAsync("\uFEFF" + """
            # made by hand
            TITLE "Eight colors"
            LUT_3D_SIZE 2
            LUT_3D_INPUT_RANGE 0.0 1.0
            DOMAIN_MIN 0.0 0.0 0.0
            DOMAIN_MAX 1.0 1.0 1.0

            0 0 0
            0.5 0 0
            0 1 0
            1 1	0
            0 0 1
            1 0 1
            0 1 1
            1.25 1e0 -0.5
            """);

        Assert.Equal(2, lut.Size);
        float At(int texel, int channel) => (float)BinaryPrimitives.ReadHalfLittleEndian(lut.Texels.AsSpan((texel * 4 + channel) * 2));
        Assert.Equal(0.5f, At(1, 0));
        Assert.Equal(1f, At(2, 1));
        Assert.Equal(1f, At(4, 2));
        Assert.Equal([1.25f, 1f, -0.5f, 1f], [At(7, 0), At(7, 1), At(7, 2), At(7, 3)]);
        Assert.Contains(RenderAssets.ColorLut.Id, CubeLutImporter.Definition.Produces);
    }

    [Theory]
    [InlineData("LUT_1D_SIZE 2\n0 0 0\n1 1 1", "1D LUT")]
    [InlineData("LUT_3D_SIZE 66\n0 0 0", "from 2 to 65")]
    [InlineData("0 0 0\nLUT_3D_SIZE 2", "before LUT_3D_SIZE")]
    [InlineData("LUT_3D_SIZE 2\n0 0 0\n1 1 1", "2 of 2³")]
    [InlineData("LUT_3D_SIZE 2\n0 0 0\n0 0 0\n0 0 0\n0 0 0\n0 0 0\n0 0 0\n0 0 0\n0 0 0\n0 0 0", "more than 2³")]
    [InlineData("LUT_3D_SIZE 2\nDOMAIN_MAX 2 2 2\n0 0 0", "from 0 to 1")]
    [InlineData("LUT_3D_SIZE 2\nLUT_3D_INPUT_RANGE 0 2\n0 0 0", "from 0 to 1")]
    [InlineData("LUT_3D_SIZE 2\n0 0 0\nLUT_3D_SIZE 2", "a second time")]
    [InlineData("LUT_3D_SIZE 2\n0 zero 0", "\"0 zero 0\" is not three numbers")]
    [InlineData("LUT_3D_SIZE 2\n0 0 NaN", "is not three numbers")]
    [InlineData("TITLE \"empty\"", "no LUT_3D_SIZE")]
    public async Task ACubeFileThatCannotBeReadSaysWhy(string text, string why)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => ImportAsync(text));
        Assert.Contains("look.cube", error.Message);
        Assert.Contains(why, error.Message);
    }
}
