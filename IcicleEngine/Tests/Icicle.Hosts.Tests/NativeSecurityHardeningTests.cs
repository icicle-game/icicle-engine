using System.Runtime.InteropServices;
using System.Text;
using Icicle.Host.Desktop;

namespace Icicle.Hosts.Tests;

public sealed class NativeSecurityHardeningTests
{
    private const uint InvalidJoltHandle = 0xFFFFFFFFu;
    private const uint OverInt32Max = (uint)int.MaxValue + 1u;

    [Fact]
    public void DesktopSetEnv_RejectsDisallowedNamesAndAllowsSafeIcicleKeys()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var addon = DesktopNativeAddon.Load();
        const string disallowed = "ICICLE_UNLISTED_SECURITY_PROBE";
        const string withEquals = "ICICLE_GLFW_PLATFORM=evil";
        const string allowed = "ICICLE_DLSS_SHA256";
        var savedAllowed = ReadNativeEnvLinux(allowed);

        try
        {
            addon.SetEnv(disallowed, "injected");
            Assert.Null(ReadNativeEnvLinux(disallowed));

            addon.SetEnv("LD_PRELOAD", "/tmp/evil.so");
            Assert.NotEqual("/tmp/evil.so", ReadNativeEnvLinux("LD_PRELOAD"));

            addon.SetEnv(withEquals, "1");
            Assert.Null(ReadNativeEnvLinux(withEquals));

            addon.SetEnv(string.Empty, "x");

            var pin = new string('a', 64);
            addon.SetEnv(allowed, pin);
            Assert.Equal(pin, ReadNativeEnvLinux(allowed));

            addon.SetEnv(allowed, null);
            Assert.Null(ReadNativeEnvLinux(allowed));
        }
        finally
        {
            addon.SetEnv(allowed, savedAllowed);
            if (ReadNativeEnvLinux(disallowed) is not null)
                UnsetNativeEnvLinux(disallowed);
            if (ReadNativeEnvLinux("LD_PRELOAD") == "/tmp/evil.so")
                UnsetNativeEnvLinux("LD_PRELOAD");
        }
    }

    [Fact]
    public void DesktopUpscaler_DlssRejectsUnpinnedAndRelativePaths()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var addon = DesktopNativeAddon.Load();
        var savedSo = ReadNativeEnvLinux("ICICLE_DLSS_SO");
        var savedSha = ReadNativeEnvLinux("ICICLE_DLSS_SHA256");

        try
        {
            // Missing env var must fail without trying unverified bare names.
            addon.SetEnv("ICICLE_DLSS_SO", null);
            addon.SetEnv("ICICLE_DLSS_SHA256", null);
            Assert.Equal(0UL, CreateDlssRaw(out var unsetErr));
            Assert.Contains("ICICLE_DLSS_SHA256", unsetErr, StringComparison.Ordinal);

            // Absolute path without SHA-256 pin must be refused.
            addon.SetEnv("ICICLE_DLSS_SO", "/nonexistent/libnvidia-ngx-dlss.so");
            addon.SetEnv("ICICLE_DLSS_SHA256", null);
            Assert.Equal(0UL, CreateDlssRaw(out var noPinErr));
            Assert.Contains("Refused untrusted", noPinErr, StringComparison.Ordinal);

            // Relative path even with 64-hex pin must be refused.
            addon.SetEnv("ICICLE_DLSS_SO", "libnvidia-ngx-dlss.so");
            addon.SetEnv("ICICLE_DLSS_SHA256", new string('0', 64));
            Assert.Equal(0UL, CreateDlssRaw(out var relErr));
            Assert.Contains("Refused untrusted", relErr, StringComparison.Ordinal);
        }
        finally
        {
            addon.SetEnv("ICICLE_DLSS_SO", savedSo);
            addon.SetEnv("ICICLE_DLSS_SHA256", savedSha);
        }
    }

    private static ulong CreateDlssRaw(out string error)
    {
        var id = DesktopNativeBindings.icicle_desktop_create_upscaler_context(
            "dlss", 640u, 360u, 1280u, 720u, "quality", 1, 1, 0, 0, 0, 0, 0, 0, 0);
        error = DesktopNativeBindings.ReadTlsString(DesktopNativeBindings.icicle_desktop_last_error());
        return id;
    }

    [Fact]
    public void DesktopAudio_PlayVoiceRejectsInvalidOffsetAndClampsHugeFiniteOffset()
    {
        var addon = DesktopNativeAddon.Load();
        var handle = addon.AudioCreate(headlessNull: true);
        Assert.NotEqual(0UL, handle);
        try
        {
            var wav = BuildMinimalMonoPcmWav(sampleRate: 8000, sampleCount: 80);
            Assert.True(addon.AudioLoadClip(handle, 1u, wav));

            Assert.False(addon.AudioPlayVoice(handle, 1u, 1u, 1f, 1f, false, -0.5f, false, 0, 0, 0, 1, 10, 1));
            Assert.False(addon.AudioPlayVoice(handle, 2u, 1u, 1f, 1f, false, float.NaN, false, 0, 0, 0, 1, 10, 1));
            Assert.False(addon.AudioPlayVoice(handle, 3u, 1u, 1f, 1f, false, float.PositiveInfinity, false, 0, 0, 0, 1, 10, 1));
            Assert.True(addon.AudioPlayVoice(handle, 4u, 1u, 1f, 1f, false, 1e30f, false, 0, 0, 0, 1, 10, 1));
            addon.AudioStopVoice(handle, 4u);
        }
        finally
        {
            addon.AudioDestroy(handle);
        }
    }

    [Fact]
    public unsafe void NativeJolt_RejectsOversizedWorldAndHullParams_AndHandlesConcurrentAccess()
    {
        var path = ResolveNativeLib("icicle_jolt");
        Assert.True(NativeLibrary.TryLoad(path, out var lib), $"Failed to load {path}");
        try
        {
            var worldCreate = (delegate* unmanaged[Cdecl]<uint, uint, uint, int, uint, uint, uint>)
                NativeLibrary.GetExport(lib, "ij_world_create");
            var worldDestroy = (delegate* unmanaged[Cdecl]<uint, void>)
                NativeLibrary.GetExport(lib, "ij_world_destroy");
            var worldStep = (delegate* unmanaged[Cdecl]<uint, float, int, void>)
                NativeLibrary.GetExport(lib, "ij_world_step");
            var worldSetGravity = (delegate* unmanaged[Cdecl]<uint, float, float, float, void>)
                NativeLibrary.GetExport(lib, "ij_world_set_gravity");
            var bodyCreate = (delegate* unmanaged[Cdecl]<uint, byte*, float*, uint, uint>)
                NativeLibrary.GetExport(lib, "ij_body_create");
            var worldGetStats = (delegate* unmanaged[Cdecl]<uint, byte*, uint>)
                NativeLibrary.GetExport(lib, "ij_world_get_stats");

            // Oversized max_bodies, worker_threads, body_pairs, negative workers rejected cleanly.
            Assert.Equal(0u, worldCreate(1_000_001u, 64u, 64u, 0, 4u, 2u));
            Assert.Equal(0u, worldCreate(uint.MaxValue, 64u, 64u, 0, 4u, 2u));
            Assert.Equal(0u, worldCreate(64u, 64u, 64u, 129, 4u, 2u));
            Assert.Equal(0u, worldCreate(64u, 64u, 64u, -1, 4u, 2u));
            Assert.Equal(0u, worldCreate(64u, uint.MaxValue, 64u, 0, 4u, 2u));

            var world = worldCreate(64u, 256u, 256u, 0, 4u, 2u);
            Assert.NotEqual(0u, world);
            try
            {
                // 168-byte IjBodyDesc: offset 12 is_planar, offset 32 shape_kind (3=polygon2D, 4=hull3D).
                var desc = stackalloc byte[168];
                new Span<byte>(desc, 168).Clear();
                *(uint*)(desc + 12) = 1u;
                *(uint*)(desc + 32) = 3u;
                float dummyVert = 0f;
                Assert.Equal(InvalidJoltHandle, bodyCreate(world, desc, &dummyVert, 65_537u));
                Assert.Equal(InvalidJoltHandle, bodyCreate(world, desc, &dummyVert, uint.MaxValue));

                *(uint*)(desc + 12) = 0u;
                *(uint*)(desc + 32) = 4u;
                Assert.Equal(InvalidJoltHandle, bodyCreate(world, desc, &dummyVert, 65_537u));

                // Concurrent native calls on the same world serialize via per-world mutex without crashing.
                var errors = new Exception?[4];
                var threads = new Thread[4];
                for (var t = 0; t < threads.Length; t++)
                {
                    var tid = t;
                    threads[t] = new Thread(() =>
                    {
                        try
                        {
                            var statsBuf = new byte[40];
                            fixed (byte* pStats = statsBuf)
                            {
                                for (var i = 0; i < 40; i++)
                                {
                                    if (tid % 2 == 0)
                                        worldStep(world, 1f / 60f, 1);
                                    else
                                    {
                                        worldSetGravity(world, 0f, -9.81f - (i & 1), 0f);
                                        Assert.Equal(1u, worldGetStats(world, pStats));
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            errors[tid] = ex;
                        }
                    });
                    threads[t].Start();
                }
                foreach (var th in threads) th.Join();
                Assert.All(errors, e => Assert.Null(e));
            }
            finally
            {
                worldDestroy(world);
            }
        }
        finally
        {
            NativeLibrary.Free(lib);
        }
    }

    [Fact]
    public unsafe void NativeText_RejectsOverflowingAnalyzeAndOutOfRangeFaceIndexSizeAndBin()
    {
        var path = ResolveNativeLib("icicle_text");
        Assert.True(NativeLibrary.TryLoad(path, out var lib), $"Failed to load {path}");
        try
        {
            var faceLoad = (delegate* unmanaged[Cdecl]<byte*, uint, uint, uint, int>)
                NativeLibrary.GetExport(lib, "itx_face_load");
            var faceUnload = (delegate* unmanaged[Cdecl]<int, int>)
                NativeLibrary.GetExport(lib, "itx_face_unload");
            var getInstance = (delegate* unmanaged[Cdecl]<int, float, float, int>)
                NativeLibrary.GetExport(lib, "itx_instance");
            var alloc = (delegate* unmanaged[Cdecl]<uint, byte*>)
                NativeLibrary.GetExport(lib, "itx_alloc");
            var free = (delegate* unmanaged[Cdecl]<byte*, void>)
                NativeLibrary.GetExport(lib, "itx_free");
            var analyze = (delegate* unmanaged[Cdecl]<uint*, uint, int*, uint, uint*, byte*, int>)
                NativeLibrary.GetExport(lib, "itx_analyze_codepoints");
            var raster = (delegate* unmanaged[Cdecl]<int, uint, uint, uint, byte*>)
                NativeLibrary.GetExport(lib, "itx_raster");

            var fontBytes = File.ReadAllBytes(ResolveBundledFont("Inter.ttf"));
            var mem = alloc((uint)fontBytes.Length);
            Assert.True(mem != null);
            fontBytes.CopyTo(new Span<byte>(mem, fontBytes.Length));

            // index > INT32_MAX must return -1 without wrapping FT_Long negative.
            Assert.Equal(-1, faceLoad(mem, (uint)fontBytes.Length, OverInt32Max, 1u));
            Assert.Equal(-1, faceLoad(mem, OverInt32Max, 0u, 1u));

            var face = faceLoad(mem, (uint)fontBytes.Length, 0u, 1u);
            if (face < 0)
            {
                free(mem);
                Assert.Fail("Expected valid Inter.ttf face load.");
            }
            try
            {
                var inst = getInstance(face, 400f, 14f);
                Assert.True(inst >= 0);

                // Huge cp_count * inst_count must return -1 before indexing buffers.
                uint cp = 'A';
                byte cov = 0;
                Assert.Equal(-1, analyze(&cp, 100_000u, &inst, 100_000u, null, &cov));

                // Out-of-range size26_6 (0, > 4096*64, > INT32_MAX) and bin (> 15) must return null.
                Assert.True(raster(inst, 1u, 0u, 0u) == null);
                Assert.True(raster(inst, 1u, 4097u * 64u, 0u) == null);
                Assert.True(raster(inst, 1u, OverInt32Max, 0u) == null);
                Assert.True(raster(inst, 1u, 16u * 64u, 16u) == null);
                Assert.True(raster(inst, 1u, 16u * 64u, 0x1000_0000u) == null);
            }
            finally
            {
                faceUnload(face);
            }
        }
        finally
        {
            NativeLibrary.Free(lib);
        }
    }

    private static byte[] BuildMinimalMonoPcmWav(int sampleRate, int sampleCount)
    {
        var dataBytes = sampleCount * 2;
        var wav = new byte[44 + dataBytes];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8);
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16);
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), sampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), sampleRate * 2);
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (short)2);
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (short)16);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), dataBytes);
        return wav;
    }

    private static string ResolveNativeLib(string baseName)
    {
        var fileName = OperatingSystem.IsWindows() ? $"{baseName}.dll"
            : OperatingSystem.IsMacOS() ? $"lib{baseName}.dylib"
            : $"lib{baseName}.so";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Native", "Build", fileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return fileName;
    }

    private static string ResolveBundledFont(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Src", "Icicle.Text.Fonts", "Fonts", fileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate bundled font {fileName}.");
    }

    private static unsafe string? ReadNativeEnvLinux(string name)
    {
        var main = NativeLibrary.GetMainProgramHandle();
        var fn = (delegate* unmanaged[Cdecl]<byte*, nint>)NativeLibrary.GetExport(main, "getenv");
        var utf8 = Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = utf8)
        {
            var res = fn(p);
            return res == 0 ? null : Marshal.PtrToStringUTF8(res);
        }
    }

    private static unsafe void UnsetNativeEnvLinux(string name)
    {
        var main = NativeLibrary.GetMainProgramHandle();
        var fn = (delegate* unmanaged[Cdecl]<byte*, int>)NativeLibrary.GetExport(main, "unsetenv");
        var utf8 = Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = utf8)
            _ = fn(p);
    }
}
