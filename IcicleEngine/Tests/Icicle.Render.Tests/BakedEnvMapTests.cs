using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Textures;

namespace Icicle.Render.Tests;

public sealed class BakedEnvMapTests
{
    private static Vector3 SampleOctNearest(BakedEnvMap env, int mip, Vector3 dir)
    {
        var size = env.Size >> mip;
        var oct = EnvMapCache.OctEncode(Vector3.Normalize(dir));
        var u = oct.X * 0.5f + 0.5f;
        var v = oct.Y * 0.5f + 0.5f;
        var x = Math.Clamp((int)MathF.Floor(u * size), 0, size - 1);
        var y = Math.Clamp((int)MathF.Floor(v * size), 0, size - 1);
        var bytes = env.Levels[mip];
        var idx = (y * size + x) * 4;
        return EnvMapCache.DecodeRgbm(bytes[idx], bytes[idx + 1], bytes[idx + 2], bytes[idx + 3]);
    }

    private static float[] MakeTwoToneEquirect(int width, int height, Vector3 topColor, Vector3 bottomColor)
    {
        var rgb = new float[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            var c = y < height / 2 ? topColor : bottomColor;
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 3;
                rgb[i] = c.X;
                rgb[i + 1] = c.Y;
                rgb[i + 2] = c.Z;
            }
        }
        return rgb;
    }

    [Fact]
    public void BakedEnvMapCodec_RoundTripsValidPayloadAndFailsClosedOnCorruptedInput()
    {
        var rgb = MakeTwoToneEquirect(64, 32, new Vector3(0.4f, 0.8f, 2.0f), new Vector3(0.3f, 0.15f, 0.05f));
        var baked = EnvMapCache.BakeEquirectangularEnvMap(rgb, 64, 32);

        var bytes = BakedEnvMapCodec.Encode(baked);
        var decoded = BakedEnvMapCodec.Decode(bytes);

        Assert.Equal(EnvMapCache.Size, decoded.Size);
        Assert.Equal(EnvMapCache.RgbMMaxRange, decoded.MaxRange);
        Assert.Equal(9, decoded.Levels.Count);
        for (var mip = 0; mip < 9; mip++)
            Assert.Equal(baked.Levels[mip], decoded.Levels[mip]);
        Assert.Equal(baked.SkyAmbient, decoded.SkyAmbient);
        Assert.Equal(baked.GroundAmbient, decoded.GroundAmbient);
        Assert.Equal(9, decoded.Sh9.Length);
        for (var i = 0; i < 9; i++)
            Assert.Equal(baked.Sh9[i], decoded.Sh9[i]);

        // Fail closed on bad magic, unsupported version, and truncated payload.
        Assert.Throws<InvalidDataException>(() => BakedEnvMapCodec.Decode([0, 1, 2, 3]));
        var badMagic = bytes.ToArray();
        badMagic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => BakedEnvMapCodec.Decode(badMagic));
        var badVer = bytes.ToArray();
        badVer[4] = 99;
        Assert.Throws<InvalidDataException>(() => BakedEnvMapCodec.Decode(badVer));
        Assert.Throws<InvalidDataException>(() => BakedEnvMapCodec.Decode(bytes.AsSpan(0, bytes.Length - 1)));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(128)]
    [InlineData(512)]
    public void BakedEnvMapCodec_RejectsNon256SizesOnEncodeAndDecode(int size)
    {
        var mipCount = System.Numerics.BitOperations.Log2((uint)size) + 1;
        var levels = new byte[mipCount][];
        var pixelBytes = 0;
        for (var mip = 0; mip < mipCount; mip++)
        {
            var dim = Math.Max(1, size >> mip);
            levels[mip] = new byte[dim * dim * 4];
            pixelBytes += levels[mip].Length;
        }

        var invalidEnv = new BakedEnvMap
        {
            Size = size,
            MaxRange = EnvMapCache.RgbMMaxRange,
            Levels = levels,
            SkyAmbient = Vector3.One,
            GroundAmbient = Vector3.One,
            Sh9 = new Vector3[BakedEnvMap.Sh9Count],
        };
        Assert.Throws<InvalidDataException>(() => BakedEnvMapCodec.Encode(invalidEnv));

        // Craft a structurally complete raw IENV payload with the non-256 size and verify Decode fails closed.
        const int headerBytes = 152;
        var raw = new byte[headerBytes + pixelBytes];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(0, 4), BakedEnvMapCodec.Magic);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4, 4), BakedEnvMapCodec.FormatVersion);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(8, 4), (uint)size);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(12, 4), (uint)mipCount);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(16, 4), EnvMapCache.RgbMMaxRange);
        Assert.Throws<InvalidDataException>(() => BakedEnvMapCodec.Decode(raw));
    }

    [Fact]
    public void BakeEquirectangularEnvMap_PreservesOrientationSkyGroundAmbientSh9AndGgxBlur()
    {
        // Paint distinct colors per compass direction: +Y=blue, -Y=brown, -Z (center u=0.5)=bright red spot, +X (u=0.75)=green.
        const int w = 128;
        const int h = 64;
        var rgb = new float[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            var theta = ((y + 0.5f) / h) * MathF.PI;
            var sinT = MathF.Sin(theta);
            var cosT = MathF.Cos(theta);
            for (var x = 0; x < w; x++)
            {
                var u = (x + 0.5f) / w;
                var phi = (u - 0.5f) * 2f * MathF.PI;
                var dir = new Vector3(sinT * MathF.Sin(phi), cosT, -sinT * MathF.Cos(phi));
                Vector3 col;
                if (Vector3.Dot(dir, -Vector3.UnitZ) > 0.96f)
                    col = new Vector3(16f, 0.2f, 0.2f);
                else if (Vector3.Dot(dir, Vector3.UnitX) > 0.90f)
                    col = new Vector3(0.1f, 4f, 0.1f);
                else if (dir.Y >= 0f)
                    col = new Vector3(0.1f, 0.3f, 1.2f);
                else
                    col = new Vector3(0.4f, 0.2f, 0.05f);
                var i = (y * w + x) * 3;
                rgb[i] = col.X;
                rgb[i + 1] = col.Y;
                rgb[i + 2] = col.Z;
            }
        }

        var baked = EnvMapCache.BakeEquirectangularEnvMap(rgb, w, h);
        Assert.Equal(EnvMapCache.Size, baked.Size);
        Assert.Equal(9, baked.Levels.Count);

        var negZ = SampleOctNearest(baked, 0, -Vector3.UnitZ);
        var posX = SampleOctNearest(baked, 0, Vector3.UnitX);
        var posY = SampleOctNearest(baked, 0, Vector3.UnitY);
        var negY = SampleOctNearest(baked, 0, -Vector3.UnitY);

        Assert.True(negZ.X > 10f && negZ.X > negZ.Z * 5f, $"Expected bright red at -Z, got {negZ}");
        Assert.True(posX.Y > 2.5f && posX.Y > posX.X * 5f, $"Expected bright green at +X, got {posX}");
        Assert.True(posY.Z > posY.X * 4f, $"Expected blue zenith at +Y, got {posY}");
        Assert.True(negY.X > negY.Z * 3f, $"Expected warm brown ground at -Y, got {negY}");

        // SkyAmbient reflects cool blue sky; GroundAmbient reflects warm brown ground.
        Assert.True(baked.SkyAmbient.Z > baked.GroundAmbient.Z * 3f, $"Sky={baked.SkyAmbient}, Ground={baked.GroundAmbient}");

        // Uniform HDRI verifies exact E/pi irradiance normalization for SkyAmbient, GroundAmbient, and SH9.
        var uniform = MakeTwoToneEquirect(32, 16, new Vector3(0.6f, 1.2f, 2.4f), new Vector3(0.6f, 1.2f, 2.4f));
        var bakedUniform = EnvMapCache.BakeEquirectangularEnvMap(uniform, 32, 16);
        Assert.InRange(bakedUniform.SkyAmbient.X, 0.57f, 0.63f);
        Assert.InRange(bakedUniform.SkyAmbient.Y, 1.14f, 1.26f);
        Assert.InRange(bakedUniform.SkyAmbient.Z, 2.28f, 2.52f);
        Assert.InRange(bakedUniform.GroundAmbient.Z, 2.28f, 2.52f);
        var shUp = bakedUniform.EvaluateSh9Irradiance(Vector3.UnitY);
        var shSide = bakedUniform.EvaluateSh9Irradiance(Vector3.UnitX);
        Assert.InRange(shUp.Y, 1.14f, 1.26f);
        Assert.InRange(shSide.Z, 2.28f, 2.52f);

        // GGX prefiltering blurs the sharp red peak monotonically into rougher mips.
        var peakMip0 = SampleOctNearest(baked, 0, -Vector3.UnitZ).X;
        var peakMip6 = SampleOctNearest(baked, 6, -Vector3.UnitZ).X;
        Assert.True(peakMip0 > peakMip6 * 3f, $"Expected sharp peak at mip 0 ({peakMip0}) vs blurred mip 6 ({peakMip6})");
    }

    [Fact]
    public void BakeEquirectangularAndCubemap_ClampMaxLuminanceToRgbmRangeAndMatchArrayVsSpanOverloads()
    {
        var bright = MakeTwoToneEquirect(32, 16, new Vector3(100f, 100f, 100f), new Vector3(100f, 100f, 100f));

        // High maxLuminance (> RgbMMaxRange) must clamp to RgbMMaxRange (32) so Sh9 & SkyAmbient agree with RGBM.
        var clampedHigh = EnvMapCache.BakeEquirectangularEnvMap(bright, 32, 16, maxLuminance: 500f);
        Assert.InRange(clampedHigh.SkyAmbient.X, 30.5f, EnvMapCache.RgbMMaxRange + 0.5f);
        Assert.InRange(clampedHigh.EvaluateSh9Irradiance(Vector3.UnitY).X, 30.5f, EnvMapCache.RgbMMaxRange + 0.5f);

        // Low maxLuminance (< 1) clamps up to 1.0 consistently.
        var clampedLow = EnvMapCache.BakeEquirectangularEnvMap(bright, 32, 16, maxLuminance: 0.1f);
        Assert.InRange(clampedLow.SkyAmbient.X, 0.95f, 1.05f);

        // Array overload and ReadOnlySpan overload produce bit-exact identical output.
        var fromArray = EnvMapCache.BakeEquirectangularEnvMap(bright, 32, 16, maxLuminance: 16f);
        var fromSpan = EnvMapCache.BakeEquirectangularEnvMap(bright.AsSpan(), 32, 16, maxLuminance: 16f);
        Assert.Equal(fromArray.SkyAmbient, fromSpan.SkyAmbient);
        Assert.Equal(fromArray.GroundAmbient, fromSpan.GroundAmbient);
        Assert.Equal(fromArray.Sh9, fromSpan.Sh9);
        for (var mip = 0; mip < fromArray.Levels.Count; mip++)
            Assert.Equal(fromArray.Levels[mip], fromSpan.Levels[mip]);

        // Cubemap path also clamps maxLuminance to [1, RgbMMaxRange].
        var faces = new float[6][];
        for (var f = 0; f < 6; f++)
        {
            faces[f] = new float[8 * 8 * 3];
            Array.Fill(faces[f], 100f);
        }
        var cubeHigh = EnvMapCache.BakeCubemapEnvMap(faces, 8, maxLuminance: 500f);
        Assert.InRange(cubeHigh.SkyAmbient.X, 30.5f, EnvMapCache.RgbMMaxRange + 0.5f);
        Assert.InRange(cubeHigh.EvaluateSh9Irradiance(Vector3.UnitY).X, 30.5f, EnvMapCache.RgbMMaxRange + 0.5f);
    }

    [Fact]
    public void BakeCubemapEnvMap_MapsAllSixFacesWithoutAxisInversion()
    {
        const int faceSize = 32;
        Vector3[] faceColors =
        [
            new(8f, 0f, 0f),  // +X: red
            new(0f, 8f, 0f),  // -X: green
            new(0f, 0f, 8f),  // +Y: blue
            new(6f, 6f, 0f),  // -Y: yellow
            new(0f, 6f, 6f),  // +Z: cyan
            new(6f, 0f, 6f),  // -Z: magenta
        ];
        var faces = new float[6][];
        for (var f = 0; f < 6; f++)
        {
            var buf = new float[faceSize * faceSize * 3];
            for (var i = 0; i < faceSize * faceSize; i++)
            {
                buf[i * 3] = faceColors[f].X;
                buf[i * 3 + 1] = faceColors[f].Y;
                buf[i * 3 + 2] = faceColors[f].Z;
            }
            faces[f] = buf;
        }

        var baked = EnvMapCache.BakeCubemapEnvMap(faces, faceSize);
        Vector3[] axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        for (var f = 0; f < 6; f++)
        {
            var sampled = SampleOctNearest(baked, 0, axes[f]);
            Assert.True(
                Vector3.Distance(sampled, faceColors[f]) < 0.25f,
                $"Face {f} ({axes[f]}) mismatch: expected {faceColors[f]}, got {sampled}");
        }
    }

    [Fact]
    public async Task RenderAssetsEnvMapAndThumbnailer_RoundTripAndDrawPanoramaPreview()
    {
        await using var app = App.Create(new AppOptions(Plugins: [RenderAssetsPlugin.Plugin]));
        await app.StartAsync();
        var rgb = MakeTwoToneEquirect(32, 16, new Vector3(0.2f, 0.6f, 4.0f), new Vector3(1.5f, 0.3f, 0.1f));
        var baked = EnvMapCache.BakeEquirectangularEnvMap(rgb, 32, 16);

        Assert.Equal("icicle.envMap", RenderAssets.EnvMap.Id);
        Assert.Equal(1, RenderAssets.EnvMap.BakedVersion);
        var encoded = RenderAssets.EnvMap.Encode!(baked);
        var handle = app.Assets.Create("icicle.envMap:test_sky", BakedEnvMapCodec.Decode(encoded));
        app.Step(1.0 / 60.0);

        var thumb = await Thumbnailers.EnvMapThumbnailer.DrawAsync(app, handle, 32);
        Assert.Equal(32, thumb.Width);
        Assert.Equal(16, thumb.Height);
        // Top row of panorama preview should be blueish; bottom row should be reddish-warm.
        var topIdx = (2 * thumb.Width + 16) * 4;
        var botIdx = (13 * thumb.Width + 16) * 4;
        Assert.True(thumb.Pixels[topIdx + 2] > thumb.Pixels[topIdx], "Expected blue sky in top half of envMap thumbnail");
        Assert.True(thumb.Pixels[botIdx] > thumb.Pixels[botIdx + 2], "Expected warm ground in bottom half of envMap thumbnail");
    }

    [Fact]
    public void ViewUniform_Stays336BytesAndPacksEnvRotationCosSinInEnvZw()
    {
        Assert.Equal(336, ViewUniform.Bytes);
        var view = new CameraView
        {
            Id = "test",
            Camera = Entity.None,
            Path = new RenderPath("test", []),
            Target = null!,
            Viewport = (0, 0, 64, 64),
            Projection = (float[])ViewMath.Identity4x4.Clone(),
            Transform = (float[])ViewMath.Identity3x4.Clone(),
        };
        var mats = ViewUniform.ComputeMatrices(view, [0f, 1f, 0f], 50f, 512);

        var defBytes = ViewUniform.Pack(view, mats, Lighting.Default, ViewMode.Lit, 0f);
        Assert.Equal(336, defBytes.Length);
        var defF = MemoryMarshal.Cast<byte, float>(defBytes);
        Assert.Equal(1f, defF[82], 5);
        Assert.Equal(0f, defF[83], 5);

        var angle = 1.1f;
        var (sinA, cosA) = MathF.SinCos(angle);
        var rotBytes = ViewUniform.Pack(view, mats, Lighting.Default, ViewMode.Lit, 0f, envRotCos: cosA, envRotSin: sinA);
        Assert.Equal(336, rotBytes.Length);
        var rotF = MemoryMarshal.Cast<byte, float>(rotBytes);
        Assert.Equal(cosA, rotF[82], 5);
        Assert.Equal(sinA, rotF[83], 5);
    }

    [Fact]
    public async Task ReflectionProbeExtraction_SortsDeterministicallyAndPacks1552ByteUbo()
    {
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, VisibilityPlugin.Plugin, LightingPlugin.Plugin]));
        await app.StartAsync();
        var world = app.World;

        // Default ReflectionProbe verifies XOR-masked defaults.
        var pLowLarge = world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 1f, 2f, 3f })),
            LightingComponents.ReflectionProbe.Init());
        var pHigh = world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { -2f, 0f, 0f })),
            LightingComponents.ReflectionProbe.Init(("priority", 10), ("halfExtents", new[] { 4f, 4f, 4f }), ("blendDistance", 0.5f), ("boxProjection", 0u), ("intensity", 2f), ("captureOffset", new[] { 0.5f, 1f, -0.5f })));
        var pLowSmall = world.Spawn(
            CoreComponents.Transform.Init(),
            LightingComponents.ReflectionProbe.Init(("priority", 0), ("halfExtents", new[] { 2f, 2f, 2f })));

        app.Step(1.0 / 60.0);
        var extracted = world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting)!;
        Assert.Equal(3, extracted.ReflectionProbes.Count);

        // Sort order: priority DESC -> smallest volume ASC -> entity ASC.
        Assert.Equal(pHigh.Raw, extracted.ReflectionProbes[0].Entity);
        Assert.Equal(pLowSmall.Raw, extracted.ReflectionProbes[1].Entity);
        Assert.Equal(pLowLarge.Raw, extracted.ReflectionProbes[2].Entity);

        // Check defaults on pLowLarge.
        var defProbe = extracted.ReflectionProbes[2];
        Assert.Equal(new Vector3(5f, 5f, 5f), defProbe.HalfExtents);
        Assert.Equal(1f, defProbe.BlendDistance);
        Assert.True(defProbe.BoxProjection);
        Assert.Equal(1f, defProbe.Intensity);
        Assert.Equal(0, defProbe.Priority);
        Assert.Equal(Vector3.Zero, defProbe.CaptureOffset);
        Assert.Equal(new Vector3(1f, 2f, 3f), defProbe.WorldPosition);

        // Check UBO byte size == 1552 and fields packed cleanly.
        Assert.Equal(1552, DdgiBinding.ReflectionProbeUniformBytes);
        var packed = ReflectionProbeRuntimeStore.PackUniforms(extracted.ReflectionProbes, static _ => (42u, 7f));
        Assert.Equal(1552, packed.Length);
        Assert.Equal(3u, MemoryMarshal.Cast<byte, uint>(packed)[0]);
    }
}
