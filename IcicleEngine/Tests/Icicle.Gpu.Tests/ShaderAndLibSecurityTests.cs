using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Native;
using Icicle.WebGpu.Native;

namespace Icicle.Gpu.Tests;

public sealed class NativeLibSecurityTests
{
    [Fact]
    public void TryResolveFromEnvValueRejectsRelativePathAndAcceptsAbsolutePath()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"icicle-libsec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var fileName = NativeLibSearch.PlatformFileName("wgpu_native");
            var absFile = Path.Combine(tmp, fileName);
            File.WriteAllBytes(absFile, []);

            var relFile = Path.GetRelativePath(Environment.CurrentDirectory, absFile);
            Assert.False(Path.IsPathFullyQualified(relFile));
            Assert.True(File.Exists(relFile));

            Assert.Null(NativeBindings.TryResolveFromEnvValue(relFile));
            Assert.Equal(absFile, NativeBindings.TryResolveFromEnvValue(absFile));
            Assert.Equal(absFile, NativeBindings.TryResolveFromEnvValue(Path.Combine(tmp, "legacy_wrapper.so")));
            Assert.Equal(absFile, NativeBindings.TryResolveFromEnvValue(tmp));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ResolvePathRejectsRelativeEnvVarOverride()
    {
        const string envName = "ICICLE_TEST_NATIVE_LIB_OVERRIDE";
        var tmp = Path.Combine(Path.GetTempPath(), $"icicle-libenv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        var prev = Environment.GetEnvironmentVariable(envName);
        try
        {
            var fileName = NativeLibSearch.PlatformFileName("icicle_fake_unique_lib");
            var absFile = Path.Combine(tmp, fileName);
            File.WriteAllBytes(absFile, []);
            var relFile = Path.GetRelativePath(Environment.CurrentDirectory, absFile);
            Assert.False(Path.IsPathFullyQualified(relFile));

            Environment.SetEnvironmentVariable(envName, relFile);
            Assert.Null(NativeLibSearch.ResolvePath("icicle_fake_unique_lib", envName));

            Environment.SetEnvironmentVariable(envName, absFile);
            Assert.Equal(absFile, NativeLibSearch.ResolvePath("icicle_fake_unique_lib", envName));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, prev);
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ResolvePathSkipsAncestorWalkWhenStandaloneAndPrefersBesideExe()
    {
        var root = Path.Combine(Path.GetTempPath(), $"icicle-libwalk-{Guid.NewGuid():N}");
        var ancestorBuild = Path.Combine(root, "Native", "Build");
        var appDir = Path.Combine(root, "a", "b", "c");
        Directory.CreateDirectory(ancestorBuild);
        Directory.CreateDirectory(appDir);
        try
        {
            const string baseName = "icicle_probe_test";
            var fileName = NativeLibSearch.PlatformFileName(baseName);
            var ancestorLib = Path.Combine(ancestorBuild, fileName);
            File.WriteAllBytes(ancestorLib, []);

            // Standalone mode (allowDevAncestorProbe: false) never walks up to ancestor Native/Build.
            Assert.Null(NativeLibSearch.ResolvePath(baseName, envVar: null, appDir, allowDevAncestorProbe: false));

            // Dev mode (allowDevAncestorProbe: true) resolves ancestor Native/Build.
            Assert.Equal(ancestorLib, NativeLibSearch.ResolvePath(baseName, envVar: null, appDir, allowDevAncestorProbe: true));

            // RID native dir works even in standalone mode when opted in (e.g. Jolt).
            var ridDir = Path.Combine(appDir, "runtimes", RuntimeInformation.RuntimeIdentifier, "native");
            Directory.CreateDirectory(ridDir);
            var ridLib = Path.Combine(ridDir, fileName);
            File.WriteAllBytes(ridLib, []);
            Assert.Null(NativeLibSearch.ResolvePath(baseName, envVar: null, appDir, allowDevAncestorProbe: false, includeRidNative: false));
            Assert.Equal(ridLib, NativeLibSearch.ResolvePath(baseName, envVar: null, appDir, allowDevAncestorProbe: false, includeRidNative: true));

            // Library beside the executable takes precedence over RID and ancestor directories.
            var besideExe = Path.Combine(appDir, fileName);
            File.WriteAllBytes(besideExe, []);
            Assert.Equal(besideExe, NativeLibSearch.ResolvePath(baseName, envVar: null, appDir, allowDevAncestorProbe: false, includeRidNative: true));
            Assert.Equal(besideExe, NativeLibSearch.ResolvePath(baseName, envVar: null, appDir, allowDevAncestorProbe: true));

            // Directory-valued env override requires fully-qualified path and allowEnvDirectory.
            Assert.Null(NativeLibSearch.TryResolveEnvPath("relative/dir", fileName, allowDirectory: true));
            Assert.Null(NativeLibSearch.TryResolveEnvPath(ancestorBuild, fileName, allowDirectory: false));
            Assert.Equal(ancestorLib, NativeLibSearch.TryResolveEnvPath(ancestorBuild, fileName, allowDirectory: true));

            Assert.Equal(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories, NativeLibSearch.SafeSearchPath);
            Assert.Equal(RuntimeFeature.IsDynamicCodeSupported, NativeLibSearch.AllowDevAncestorProbe);
            Assert.Throws<DllNotFoundException>(() => NativeLibSearch.Load("icicle_definitely_missing_lib_xyz"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

[Collection("LlvmpipeGpu")]
public sealed class ShaderAndLibSecurityGpuTests
{
    [Fact]
    public async Task DefaultShaderModuleEnforcesRuntimeBoundsChecks()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter!.RequestDeviceAsync();

        // Workgroup struct with fixed array `a` (len 4) followed by `secret` at slot 4.
        // With Naga runtime index checks (default Trusted=false), reading wg.a[4] is clamped/zeroed
        // rather than leaking wg.secret (0xCAFEBABE).
        const uint sentinel = 0xCAFEBABEu;
        using var dst = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "dst",
            Size = 16,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopySrc | GpuBufferUsage.CopyDst,
        });
        uint[] initDst = [4u, 0x12345678u, sentinel, 0u];
        device.Queue.WriteBuffer(dst, 0, MemoryMarshal.AsBytes(initDst.AsSpan()));

        using var staging = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "staging",
            Size = 16,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.CopyDst,
        });

        const string wgsl = """
            struct Local {
                a: array<u32, 4>,
                secret: u32,
            }
            var<workgroup> wg: Local;
            @group(0) @binding(0) var<storage, read_write> dst: array<u32>;

            @compute @workgroup_size(1)
            fn main() {
                wg.a[0] = 10u;
                wg.a[1] = 11u;
                wg.a[2] = 12u;
                wg.a[3] = 13u;
                wg.secret = dst[2];
                let idx = dst[0];
                dst[1] = wg.a[idx];
            }
            """;

        var desc = new GpuShaderModuleDescriptor { Label = "oob-check", Code = wgsl };
        Assert.False(desc.Trusted);
        using var module = device.CreateShaderModule(desc);
        using var pipeline = device.CreateComputePipeline(new GpuComputePipelineDescriptor
        {
            Label = "oob-pipe",
            Compute = new GpuProgrammableStage { Module = module, EntryPoint = "main" },
        });
        using var bg = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "oob-bg",
            Layout = pipeline.GetBindGroupLayout(0),
            Entries = [new GpuBindGroupEntry { Binding = 0, Buffer = dst, Offset = 0, Size = 16 }],
        });

        using (var enc = device.CreateCommandEncoder())
        {
            using var pass = enc.BeginComputePass();
            pass.SetPipeline(pipeline);
            pass.SetBindGroup(0, bg);
            pass.DispatchWorkgroups(1);
            pass.End();
            enc.CopyBufferToBuffer(dst, 0, staging, 0, 16);
            using var cmd = enc.Finish();
            device.Queue.Submit([cmd]);
        }

        await staging.MapAsync(GpuMapMode.Read);
        var observed = BinaryPrimitives.ReadUInt32LittleEndian(staging.GetMappedRange(0, 16).Slice(4, 4));
        staging.Unmap();

        Assert.NotEqual(sentinel, observed);
        Assert.Equal(13u, observed); // Restrict policy clamps wg.a[4] to wg.a[3].

        // Explicit Trusted=true uses wgpuDeviceCreateShaderModuleTrusted (no Naga runtime checks).
        var trustedDesc = new GpuShaderModuleDescriptor { Label = "oob-trusted", Code = wgsl, Trusted = true };
        Assert.True(trustedDesc.Trusted);
        using var trustedModule = device.CreateShaderModule(trustedDesc);
        using var trustedPipeline = device.CreateComputePipeline(new GpuComputePipelineDescriptor
        {
            Label = "oob-trusted-pipe",
            Compute = new GpuProgrammableStage { Module = trustedModule, EntryPoint = "main" },
        });
        using var trustedBg = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "oob-trusted-bg",
            Layout = trustedPipeline.GetBindGroupLayout(0),
            Entries = [new GpuBindGroupEntry { Binding = 0, Buffer = dst, Offset = 0, Size = 16 }],
        });
        device.Queue.WriteBuffer(dst, 0, MemoryMarshal.AsBytes(initDst.AsSpan()));
        using (var enc = device.CreateCommandEncoder())
        {
            using var pass = enc.BeginComputePass();
            pass.SetPipeline(trustedPipeline);
            pass.SetBindGroup(0, trustedBg);
            pass.DispatchWorkgroups(1);
            pass.End();
            enc.CopyBufferToBuffer(dst, 0, staging, 0, 16);
            using var cmd = enc.Finish();
            device.Queue.Submit([cmd]);
        }

        await staging.MapAsync(GpuMapMode.Read);
        var trustedObserved = BinaryPrimitives.ReadUInt32LittleEndian(staging.GetMappedRange(0, 16).Slice(4, 4));
        staging.Unmap();

        Assert.Equal(sentinel, trustedObserved);
    }

    [Fact]
    public async Task ReadOnlyMappedRangeAndMemoryDoNotMutateNativeConstBuffer()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter!.RequestDeviceAsync();
        using var buffer = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "ro-map",
            Size = 16,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.CopyDst,
        });
        byte[] initial = [0x11, 0x22, 0x33, 0x44, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        device.Queue.WriteBuffer(buffer, 0, initial);
        device.Queue.Submit([]);
        await device.Queue.OnSubmittedWorkDoneAsync();

        await buffer.MapAsync(GpuMapMode.Read, 0, 16);
        var span = buffer.GetMappedRange(0, 16);
        Assert.Equal(0x11, span[0]);
        span[0] = 0xFF;
        Assert.Equal(0x11, buffer.GetMappedRange(0, 16)[0]);

        var mem = buffer.GetMappedMemory(0, 16);
        Assert.Equal(0x22, mem.Span[1]);
        mem.Span[1] = 0xEE;
        Assert.Equal(0x22, buffer.GetMappedRange(0, 16)[1]);
        using (var pin = mem.Slice(2).Pin())
        {
            unsafe { Assert.Equal(0x33, *(byte*)pin.Pointer); }
        }

        buffer.Unmap();
        Assert.Throws<ObjectDisposedException>(() => _ = mem.Span);
        Assert.Throws<ObjectDisposedException>(() => _ = mem.Pin());
    }

    [Fact]
    public async Task ConcurrentGetMappedRangeAndUnmapDoesNotFailWithUnexpectedErrors()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter!.RequestDeviceAsync();
        using var buffer = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "race-map",
            Size = 64,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.CopyDst,
        });

        var unexpected = 0;
        for (var iter = 0; iter < 150; iter++)
        {
            await buffer.MapAsync(GpuMapMode.Read, 0, 64);
            using var go = new ManualResetEventSlim(false);
            var reader = Task.Run(() =>
            {
                go.Wait();
                for (var i = 0; i < 32; i++)
                {
                    try
                    {
                        if (buffer.GetMappedRange(0, 64).Length != 64)
                            Interlocked.Increment(ref unexpected);
                        var m = buffer.GetMappedMemory(0, 64);
                        if (m.Span.Length != 64)
                            Interlocked.Increment(ref unexpected);
                    }
                    catch (GpuException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch { Interlocked.Increment(ref unexpected); break; }
                }
            });

            go.Set();
            Thread.SpinWait(iter & 15);
            buffer.Unmap();
            await reader;
        }

        Assert.Equal(0, unexpected);
    }

    [Fact]
    public async Task PipelineCacheForwardsTrustedAndIsolatesIdenticalCode()
    {
        const string code = "@compute @workgroup_size(1) fn main() {}";
        var untrusted = ShaderSource.RawShader("user.cs", code);
        var trusted = ShaderSource.RawShader("engine.cs", code, trusted: true);
        Assert.False(untrusted.Trusted);
        Assert.True(trusted.Trusted);

        var device = new FakeGpuDevice([]);
        var cache = new PipelineCache(device);
        var state = new ComputePipelineState { Label = "p" };

        var first = cache.Compute("trusted", new ComputePipelineRequest(() => trusted, state));
        var second = cache.Compute("untrusted", new ComputePipelineRequest(() => untrusted, state));
        var third = cache.Compute("trusted-dup", new ComputePipelineRequest(() => ShaderSource.RawShader("engine.dup", code, trusted: true), state));
        await cache.ReadyAsync();

        Assert.Equal([true, false], device.ShaderModuleTrustedFlags);
        Assert.Equal(2, device.ShaderModuleCreates);
        Assert.NotSame(first, second);
        Assert.Same(first, third);
    }
}
