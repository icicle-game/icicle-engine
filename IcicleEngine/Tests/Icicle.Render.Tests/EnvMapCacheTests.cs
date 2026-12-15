using System.Numerics;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Gi;
using Icicle.Render.Textures;

namespace Icicle.Render.Tests;

public sealed class EnvMapCacheTests
{
    private static Vector3 SampleMipNearest(BakedTexture tex, int mip, Vector3 dir)
    {
        var size = tex.Width >> mip;
        var oct = EnvMapCache.OctEncode(Vector3.Normalize(dir));
        var u = oct.X * 0.5f + 0.5f;
        var v = oct.Y * 0.5f + 0.5f;
        var x = Math.Clamp((int)MathF.Floor(u * size), 0, size - 1);
        var y = Math.Clamp((int)MathF.Floor(v * size), 0, size - 1);
        var bytes = tex.Levels[mip];
        var idx = (y * size + x) * 4;
        return EnvMapCache.DecodeRgbm(bytes[idx], bytes[idx + 1], bytes[idx + 2], bytes[idx + 3]);
    }

    private static float Luminance(Vector3 rgb) => 0.2126f * rgb.X + 0.7152f * rgb.Y + 0.0722f * rgb.Z;

    private static float MipMaxLuminance(BakedTexture tex, int mip)
    {
        var bytes = tex.Levels[mip];
        var max = 0f;
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var lum = Luminance(EnvMapCache.DecodeRgbm(bytes[i], bytes[i + 1], bytes[i + 2], bytes[i + 3]));
            if (lum > max) max = lum;
        }
        return max;
    }

    private static float MipLuminanceStdDev(BakedTexture tex, int mip)
    {
        var bytes = tex.Levels[mip];
        var count = bytes.Length / 4;
        double sum = 0;
        double sumSq = 0;
        for (var i = 0; i < bytes.Length; i += 4)
        {
            double lum = Luminance(EnvMapCache.DecodeRgbm(bytes[i], bytes[i + 1], bytes[i + 2], bytes[i + 3]));
            sum += lum;
            sumSq += lum * lum;
        }
        var mean = sum / count;
        return (float)Math.Sqrt(Math.Max(0.0, sumSq / count - mean * mean));
    }

    [Fact]
    public void OctahedralEncodeDecode_RoundTripsUnitDirectionsAcrossAllOctants()
    {
        Vector3[] directions =
        [
            Vector3.UnitX, -Vector3.UnitX,
            Vector3.UnitY, -Vector3.UnitY,
            Vector3.UnitZ, -Vector3.UnitZ,
            Vector3.Normalize(new Vector3(1, 1, 1)),
            Vector3.Normalize(new Vector3(-1, 1, 1)),
            Vector3.Normalize(new Vector3(1, -1, 1)),
            Vector3.Normalize(new Vector3(-1, -1, 1)),
            Vector3.Normalize(new Vector3(1, 1, -1)),
            Vector3.Normalize(new Vector3(-1, 1, -1)),
            Vector3.Normalize(new Vector3(1, -1, -1)),
            Vector3.Normalize(new Vector3(-1, -1, -1)),
            Vector3.Normalize(new Vector3(0.37f, -0.82f, -0.44f)),
        ];

        foreach (var d in directions)
        {
            var oct = EnvMapCache.OctEncode(d);
            Assert.InRange(oct.X, -1.0001f, 1.0001f);
            Assert.InRange(oct.Y, -1.0001f, 1.0001f);
            var decoded = EnvMapCache.OctDecode(oct.X, oct.Y);
            Assert.True(Vector3.Dot(d, decoded) > 0.99999f, $"Round-trip mismatch for {d}: got {decoded}");
        }
    }

    [Fact]
    public void RgbmEncodeDecode_RoundTripsHdrValuesUpToMaxRange()
    {
        var zero = EnvMapCache.EncodeRgbm(0f, 0f, 0f);
        Assert.Equal(Vector3.Zero, EnvMapCache.DecodeRgbm(zero.R, zero.G, zero.B, zero.A));

        Vector3[] samples =
        [
            new(0.18f, 0.34f, 0.72f),
            new(1.0f, 0.96f, 0.88f),
            new(8.5f, 4.2f, 1.5f),
            new(24.0f, 20.0f, 16.0f),
            new(32.0f, 32.0f, 32.0f),
        ];

        foreach (var s in samples)
        {
            var (r, g, b, a) = EnvMapCache.EncodeRgbm(s.X, s.Y, s.Z);
            var decoded = EnvMapCache.DecodeRgbm(r, g, b, a);
            var tol = MathF.Max(0.08f, MathF.Max(s.X, MathF.Max(s.Y, s.Z)) * 0.025f);
            Assert.InRange(decoded.X, s.X - tol, s.X + tol);
            Assert.InRange(decoded.Y, s.Y - tol, s.Y + tol);
            Assert.InRange(decoded.Z, s.Z - tol, s.Z + tol);
        }

        var nan = EnvMapCache.EncodeRgbm(float.NaN, -5f, float.NegativeInfinity);
        Assert.Equal(Vector3.Zero, EnvMapCache.DecodeRgbm(nan.R, nan.G, nan.B, nan.A));
    }

    [Fact]
    public void BakeSkyEnvMap_ProducesFullMipChainWithMonotonicRoughnessBlurringAndDistinctZenithVsGround()
    {
        var sky = new SkySettings
        {
            Mode = SkyMode.Procedural,
            ZenithColor = [0.10f, 0.30f, 0.90f],
            HorizonColor = [0.60f, 0.75f, 0.95f],
            GroundColor = [0.12f, 0.08f, 0.05f],
            SunDiscSize = 0.04f,
            SunDiscIntensity = 20f,
            AmbientIntensity = 1f,
        };
        var sunDir = Vector3.Normalize(new Vector3(0.4f, 0.85f, 0.33f));
        var baked = EnvMapCache.BakeSkyEnvMap(sky, sunDir, new Vector3(3f, 3f, 3f));

        Assert.Equal(EnvMapCache.Size, baked.Width);
        Assert.Equal(EnvMapCache.Size, baked.Height);
        Assert.Equal(TextureColorSpace.Linear, baked.ColorSpace);
        Assert.Equal(TextureUsage.Wrap, baked.Usage);
        Assert.Equal(SamplerKind.LinearClamp, baked.Sampler);
        Assert.Equal(9, baked.Levels.Count);
        for (var mip = 0; mip < 9; mip++)
        {
            var dim = EnvMapCache.Size >> mip;
            Assert.Equal(dim * dim * 4, baked.Levels[mip].Length);
        }

        // Zenith reflects blue sky; ground reflects dark warm ground.
        var zenith = SampleMipNearest(baked, 0, Vector3.UnitY);
        var ground = SampleMipNearest(baked, 0, -Vector3.UnitY);
        Assert.True(zenith.Z > zenith.X * 2f, $"Expected blue zenith, got {zenith}");
        Assert.True(Luminance(zenith) > Luminance(ground) * 2f, $"Expected brighter zenith than ground: {zenith} vs {ground}");

        // Peak HDR sun luminance and luminance standard deviation monotonically decrease across roughness mips 0..7.
        var prevPeak = float.MaxValue;
        var prevStd = float.MaxValue;
        for (var mip = 0; mip <= EnvMapCache.MaxRoughnessMip; mip++)
        {
            var peak = MipMaxLuminance(baked, mip);
            var std = MipLuminanceStdDev(baked, mip);
            Assert.True(peak <= prevPeak + 0.05f, $"Mip {mip} peak {peak} exceeded mip {mip - 1} peak {prevPeak}");
            Assert.True(std <= prevStd + 0.02f, $"Mip {mip} stddev {std} exceeded mip {mip - 1} stddev {prevStd}");
            prevPeak = peak;
            prevStd = std;
        }
        Assert.True(MipMaxLuminance(baked, 0) > MipMaxLuminance(baked, EnvMapCache.MaxRoughnessMip) * 3f);

        // Solid sky mode produces uniform radiance across directions and mips.
        var solidSky = sky with { Mode = SkyMode.Solid, HorizonColor = [0.25f, 0.50f, 0.75f] };
        var solidBaked = EnvMapCache.BakeSkyEnvMap(solidSky, sunDir, new Vector3(3f, 3f, 3f));
        var solidUp = SampleMipNearest(solidBaked, 0, Vector3.UnitY);
        var solidDown = SampleMipNearest(solidBaked, 4, -Vector3.UnitY);
        Assert.True(Vector3.Distance(solidUp, solidDown) < 0.08f, $"Expected uniform solid sky, got {solidUp} vs {solidDown}");
    }

    [Fact]
    public void EnvMapKey_IgnoresAmbientIntensityAndIgnoresSunOutsideProceduralMode()
    {
        var grad = new SkySettings { Mode = SkyMode.Gradient, AmbientIntensity = 1f };
        var grad2 = grad with { AmbientIntensity = 2.5f };
        var k1 = EnvMapCache.ComputeKey(grad, new Lighting([0f, 1f, 0f], [3f, 3f, 3f], [0f, 0f, 0f], [0f, 0f, 0f]));
        var k2 = EnvMapCache.ComputeKey(grad2, new Lighting([1f, 0f, 0f], [10f, 0f, 0f], [0f, 0f, 0f], [0f, 0f, 0f]));
        Assert.Equal(k1, k2);

        var proc = new SkySettings { Mode = SkyMode.Procedural };
        var p1 = EnvMapCache.ComputeKey(proc, new Lighting([0f, 1f, 0f], [3f, 3f, 3f], [0f, 0f, 0f], [0f, 0f, 0f]));
        var p2 = EnvMapCache.ComputeKey(proc, new Lighting([1f, 0f, 0f], [3f, 3f, 3f], [0f, 0f, 0f], [0f, 0f, 0f]));
        Assert.NotEqual(p1, p2);
    }

    [Fact]
    public void Resolve_BakesAgainOnlyWhenTheSkyChangesOrItsMapIsNoLongerPlaced()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 4, 1), bindGroup: 1);
        using var textures = new TextureTable(pages.White);
        using var cache = new EnvMapCache(pages, textures);
        var lighting = Lighting.Default;
        var sky1 = new SkySettings { Mode = SkyMode.Solid, HorizonColor = [0.2f, 0.4f, 0.8f] };
        var sky2 = new SkySettings { Mode = SkyMode.Solid, HorizonColor = [0.8f, 0.3f, 0.1f] };

        // A failed bake for a new sky leaves the old map placed and cached.
        var first = cache.Resolve(sky1, lighting);
        device.FailWriteTexture = true;
        Assert.Throws<InvalidOperationException>(() => cache.Resolve(sky2, lighting));
        device.FailWriteTexture = false;
        Assert.Equal(first.Handle, cache.Resolve(sky1, lighting).Handle);
        Assert.Equal(1, cache.BakeCount);

        cache.Release();
        cache.Resolve(sky1, lighting);
        Assert.Equal(2, cache.BakeCount);

        // Switching between a baked HDRI map and a procedural sky drops the other one's cache key.
        cache.ResolveBaked(MakeQuickBakedEnvMap(), 1f);
        Assert.Equal(1, cache.UploadCount);
        cache.Resolve(sky1, lighting);
        Assert.Equal(3, cache.BakeCount);

        // Under a one-layer budget a failed swap has already freed the old map, so its sky bakes again.
        using var tightPages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 4, 1), bindGroup: 1);
        tightPages.Budgets = new Dictionary<string, ulong>(StringComparer.Ordinal)
        {
            ["wrap/rgba8unorm/256"] = new TexturePageGroup(GpuTextureFormat.Rgba8Unorm, 256, 1, TextureUsage.Wrap).LayerBytes(),
        };
        using var tightTextures = new TextureTable(tightPages.White);
        using var tight = new EnvMapCache(tightPages, tightTextures);
        tight.Resolve(sky1, lighting);
        device.FailWriteTexture = true;
        Assert.Throws<InvalidOperationException>(() => tight.Resolve(sky2, lighting));
        device.FailWriteTexture = false;
        Assert.NotEqual(0u, tight.Resolve(sky1, lighting).Handle);
        Assert.Equal(2, tight.BakeCount);
    }

    private static BakedEnvMap MakeQuickBakedEnvMap()
    {
        var levels = new byte[9][];
        for (var mip = 0; mip < 9; mip++)
        {
            var dim = EnvMapCache.Size >> mip;
            levels[mip] = new byte[dim * dim * 4];
        }
        return new BakedEnvMap
        {
            Size = EnvMapCache.Size,
            MaxRange = EnvMapCache.RgbMMaxRange,
            Levels = levels,
            SkyAmbient = Vector3.One,
            GroundAmbient = Vector3.One,
            Sh9 = new Vector3[9],
        };
    }

    private static ExtractedReflectionProbe MakeProbe(ulong entity, BakedEnvMap? assetEnv = null) => new(
        Entity: entity,
        WorldPosition: Vector3.Zero,
        AxisX: Vector3.UnitX,
        AxisY: Vector3.UnitY,
        AxisZ: Vector3.UnitZ,
        HalfExtents: new Vector3(4f, 4f, 4f),
        BlendDistance: 0.5f,
        BoxProjection: false,
        Intensity: 1f,
        Priority: 0,
        CaptureOffset: Vector3.Zero,
        EnvMapHandle: 0u,
        AssetEnvMap: assetEnv);

    [Fact]
    public void ReflectionProbeRuntimeStore_DoesNotLeakKeyIndicesWhenPagesAddThrows()
    {
        using var device = new FaultingGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = new TexturePages(
            session,
            new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 4, 1),
            bindGroup: 1,
            groups:
            [
                new TexturePageGroup(GpuTextureFormat.Rgba8Unorm, 256, Layers: DdgiBinding.MaxReflectionProbes, TextureUsage.Wrap),
                new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 2048, Layers: 1, TextureUsage.Atlas),
            ]);
        using var textures = new TextureTable(pages.White);
        using var store = new ReflectionProbeRuntimeStore();

        var env = MakeQuickBakedEnvMap();
        var probe = MakeProbe(1ul, env);

        device.FailWriteTexture = true;
        for (var i = 0; i < DdgiBinding.MaxReflectionProbes + 2; i++)
            Assert.Throws<InvalidOperationException>(() => store.SyncAndPack([probe], session, pages, textures));

        // After repeated upload failures, all 16 probe key slots must still be available.
        device.FailWriteTexture = false;
        var probes = new ExtractedReflectionProbe[DdgiBinding.MaxReflectionProbes];
        for (var i = 0; i < probes.Length; i++)
            probes[i] = MakeProbe((ulong)(i + 1), MakeQuickBakedEnvMap());

        var (bytes, count) = store.SyncAndPack(probes, session, pages, textures);
        Assert.NotNull(bytes);
        Assert.Equal(DdgiBinding.MaxReflectionProbes, count);
    }

    [Fact]
    public void ReflectionProbeRuntimeStore_ClearAndDisposeSkipDeadOrDisposedPagesWithoutCreatingWhitePlaceholder()
    {
        // Path A: TexturePages disposed before Clear() — must not touch disposed pages or lazily create pages.White.
        {
            using var device = new FaultingGpuDevice();
            using var session = GpuSession.CreateBorrowed(device);
            var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 4, 1), bindGroup: 1);
            using var textures = new TextureTable();
            using var store = new ReflectionProbeRuntimeStore();

            var env = MakeQuickBakedEnvMap();
            store.SetBaked(1ul, env);
            var (_, count) = store.SyncAndPack([MakeProbe(1ul)], session, pages, textures);
            Assert.Equal(1, count);

            pages.Dispose();
            device.FailCreateTexture = true;
            device.FailWriteTexture = true;

            Assert.Equal(1, store.Clear(1ul));
        }

        // Path B: GPU device lost before Dispose() — must detach cleanly without touching dead pages or pages.White.
        {
            using var device = new FaultingGpuDevice();
            using var session = GpuSession.CreateBorrowed(device);
            using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 4, 1), bindGroup: 1);
            using var textures = new TextureTable();
            using var store = new ReflectionProbeRuntimeStore();

            var env = MakeQuickBakedEnvMap();
            store.SetBaked(2ul, env);
            var (_, count) = store.SyncAndPack([MakeProbe(2ul)], session, pages, textures);
            Assert.Equal(1, count);

            device.TriggerLost();
            device.FailCreateTexture = true;
            device.FailWriteTexture = true;

            store.Dispose();
        }
    }
}
