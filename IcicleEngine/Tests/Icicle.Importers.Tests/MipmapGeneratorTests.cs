namespace Icicle.Importers.Tests;

public sealed class MipmapGeneratorTests
{
    [Theory]
    [InlineData(256, 256, 6, false, true, "47a93f4fbc761cfe")]
    [InlineData(256, 256, 6, false, false, "1430fc2cc618dd41")]
    [InlineData(300, 200, 6, false, true, "6bd1c65f641e67eb")]
    [InlineData(300, 200, 2, false, false, "df6764b4a9f972e6")]
    [InlineData(300, 200, 2, true, true, "0d181c898a84e369")]
    [InlineData(1, 1, 2, false, true, "8f8d5afc703d0226")]
    [InlineData(7, 3000, 2, false, true, "7b99eed73e563a49")]
    [InlineData(1024, 1024, 2, false, true, "a9d2c2bb8ed7a43f")]
    [InlineData(1500, 1500, 2, false, true, "2108d05471afe935")]
    public void GeneratesWrapMipChainMatchingGoldenDigests(
        int width, int height, int colorType, bool nearest, bool srgb, string expectedDigest)
    {
        byte[] png = TestHelpers.BuildSyntheticPng(width, height, depth: 8, colorType: colorType);
        DecodedImage img = PngCodec.Decode(png);
        int tier = MipmapGenerator.ChooseSizeTier(img.Width, img.Height);
        byte[][] levels = MipmapGenerator.GenerateMipChain(img.Pixels, img.Width, img.Height, tier, nearest, srgb);
        Assert.Equal(expectedDigest, TestHelpers.Sha256Prefix(levels));
    }

    [Fact]
    public void SrgbLutRoundTripsEvery8BitValue()
    {
        Assert.Equal(256, MipmapGenerator.SrgbToLinearLut.Length);
        Assert.Equal(65536, MipmapGenerator.LinearToSrgbLut.Length);
        for (int i = 0; i < 256; i++)
        {
            float lin = MipmapGenerator.SrgbToLinearLut[i];
            byte back = MipmapGenerator.LinearToSrgbLut[(int)(uint)(lin * 65535.0 + 0.5)];
            Assert.Equal((byte)i, back);
        }
    }

    [Fact]
    public void SrgbVsLinearMipAveragingAndChainLength()
    {
        // 2x2 black-and-white checkerboard: linear avg is 0.5 -> sRGB ~188, linear mode -> 128.
        byte[] checker =
        [
            0, 0, 0, 255,     255, 255, 255, 255,
            255, 255, 255, 0, 0, 0, 0, 255,
        ];
        byte[][] srgbMips = MipmapGenerator.GenerateMipChain(checker, 2, 2, 2, nearest: false, srgb: true);
        byte[][] linMips = MipmapGenerator.GenerateMipChain(checker, 2, 2, 2, nearest: false, srgb: false);

        Assert.Equal(2, srgbMips.Length);
        Assert.Equal(16, srgbMips[0].Length);
        Assert.Equal(4, srgbMips[1].Length);
        Assert.Equal(188, srgbMips[1][0]);
        Assert.Equal(191, srgbMips[1][3]); // alpha always averaged linearly: 3*255/4 = 191.25 -> 191

        Assert.Equal(128, linMips[1][0]);
        Assert.Equal(191, linMips[1][3]);

        // Packed chain concatenates all levels.
        byte[] packed = MipmapGenerator.GeneratePackedMipChain(checker, 2, 2, 2, nearest: false, srgb: true);
        Assert.Equal(TestHelpers.ConcatBytes(srgbMips[0], srgbMips[1]), packed);
    }

    [Fact]
    public void NearestPreservesDiscreteColorsWhileBilinearBlends()
    {
        byte[] twoByOne = [0, 0, 0, 255, 255, 255, 255, 255];
        byte[][] near = MipmapGenerator.GenerateMipChain(twoByOne, 2, 1, 4, nearest: true, srgb: false);
        byte[][] lin = MipmapGenerator.GenerateMipChain(twoByOne, 2, 1, 4, nearest: false, srgb: false);

        Assert.Equal(3, near.Length); // 4, 2, 1
        for (int i = 0; i < near[0].Length; i += 4)
            Assert.True(near[0][i] is 0 or 255);

        Assert.Contains(Enumerable.Range(0, 4).Select(x => lin[0][x * 4]), v => v is > 0 and < 255);

        Assert.Throws<ArgumentOutOfRangeException>(() => MipmapGenerator.GenerateMipChain(twoByOne, 2, 1, 3));
        Assert.Throws<ArgumentException>(() => MipmapGenerator.GenerateMipChain(twoByOne[..4], 2, 1, 2));
    }
}
