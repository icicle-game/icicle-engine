using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using static Icicle.Gpu.GpuBindGroupEntry;
using static Icicle.Gpu.GpuTextureFormat;

internal sealed class StationView(World world, IGpuDevice device) : IViewFeature
{
    public string Id => "tide.render";
    public IReadOnlyList<string>? Before => null;
    public IReadOnlyList<string>? After => null;

    public void Setup(IGraphBuilder graph, ViewContext view)
    {
        if (!CameraView.TryFromContext(view, out var camera) || camera is null) return;
        var renderer = graph.PerView("plant", () => new StationRenderer(device));
        renderer.Draw(graph, view, camera, Game.Player(world));
    }
}

internal sealed class StationRenderer : IDisposable
{
    private const GpuTextureFormat Depth = Depth32Float;
    private readonly IGpuDevice _device;
    private readonly Stack<IDisposable> _resources = [];
    private readonly IGpuBuffer _vertices, _indices, _frame;
    private readonly IGpuTexture _sun;
    private readonly IGpuTextureView _noise, _trees;
    private readonly IGpuSampler _repeat, _compare;
    private readonly uint _count;
    private readonly IGpuRenderPipeline _occluders, _gbuffer, _waterline, _light, _glow;
    private readonly Dictionary<GpuTextureFormat, IGpuRenderPipeline> _output = [];
    private readonly IGpuShaderModule _shader;
    private bool _ready;

    private T Keep<T>(T resource) where T : IDisposable
    {
        _resources.Push(resource);
        return resource;
    }

    public void Dispose()
    {
        while (_resources.TryPop(out var resource)) resource.Dispose();
    }

    public StationRenderer(IGpuDevice device)
    {
        _device = device;
        try
        {
            var station = new Station();
            _vertices = Upload(station.Vertices, GpuBufferUsage.Vertex);
            _indices = Upload(station.Indices, GpuBufferUsage.Index);
            _count = (uint)station.Indices.Count;
            _frame = Keep(device.CreateBuffer(new() { Size = 128, Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst }));
            _sun = Keep(device.CreateTexture(new()
            {
                Label = "Station daylight", Format = Depth, Size = new(4096, 4096),
                Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding,
            }));
            var map = Keep(device.CreateTexture(new()
            {
                Label = "Weathering and waves", Format = Rgba8Unorm, Size = new(1024, 1024), MipLevelCount = 11,
                Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.TextureBinding,
            }));
            Weathering.Upload(device, map);
            _noise = Keep(map.CreateView());
            var trees = Keep(device.CreateTexture(new()
            {
                Label = "Fir needles", Format = Rgba8Unorm, Size = new(1024, 1024), MipLevelCount = 11,
                Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.TextureBinding,
            }));
            Canopy.Upload(device, trees);
            _trees = Keep(trees.CreateView());
            _repeat = Keep(device.CreateSampler(new()
            {
                AddressModeU = GpuAddressMode.Repeat, AddressModeV = GpuAddressMode.Repeat,
                MagFilter = GpuFilterMode.Linear, MinFilter = GpuFilterMode.Linear, MipmapFilter = GpuFilterMode.Linear,
            }));
            _compare = Keep(device.CreateSampler(new()
            {
                Compare = GpuCompareFunction.GreaterEqual, MagFilter = GpuFilterMode.Linear, MinFilter = GpuFilterMode.Linear,
            }));
            _shader = Keep(device.CreateShaderModule(new() { Label = "Tidal station", Code = StationShader.Source }));
            var diagnostics = _shader.GetCompilationInfoAsync();
            if (diagnostics.IsCompletedSuccessfully)
                foreach (var message in diagnostics.Result.Messages)
                    if (message.Type == GpuCompilationMessageType.Error) throw new InvalidOperationException(message.Message);
            _occluders = Pipeline("sunVertex", null);
            _waterline = Pipeline("mirror", "bank", Rgba16Float);
            _light = Pipeline("fullscreen", "lighting", Rgba16Float);
            _glow = Pipeline("fullscreen", "bloom", Rgba16Float);
            _gbuffer = Pipeline("sceneVertex", "surface", Rgba8Unorm, Rgba16Float);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private IGpuBuffer Upload<T>(List<T> data, GpuBufferUsage usage) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(data));
        var buffer = Keep(_device.CreateBuffer(new() { Size = (ulong)bytes.Length, Usage = usage | GpuBufferUsage.CopyDst }));
        _device.Queue.WriteBuffer(buffer, 0, bytes);
        return buffer;
    }

    private IGpuRenderPipeline Pipeline(string vertex, string? fragment, params GpuTextureFormat[] formats)
    {
        bool mesh = vertex != "fullscreen";
        return Keep(_device.CreateRenderPipeline(new()
        {
            Label = fragment ?? vertex,
            Vertex = new()
            {
                Module = _shader, EntryPoint = vertex,
                Buffers = mesh ? [new GpuVertexBufferLayout
                {
                    ArrayStride = 32, Attributes =
                    [
                        new() { ShaderLocation = 0, Offset = 0, Format = GpuVertexFormat.Float32x3 },
                        new() { ShaderLocation = 1, Offset = 12, Format = GpuVertexFormat.Float32x3 },
                        new() { ShaderLocation = 2, Offset = 24, Format = GpuVertexFormat.Uint32 },
                        new() { ShaderLocation = 3, Offset = 28, Format = GpuVertexFormat.Uint32 },
                    ],
                }] : null,
            },
            DepthStencil = mesh ? new()
            {
                Format = Depth, DepthWriteEnabled = true,
                DepthCompare = GpuCompareFunction.Greater,
            } : null,
            Fragment = fragment is null ? null : new()
            {
                Module = _shader, EntryPoint = fragment,
                Targets = Array.ConvertAll(formats, format => new GpuColorTargetState { Format = format }),
            },
        }));
    }

    private void Geometry(IGpuRenderPassEncoder pass, IGpuRenderPipeline pipeline)
    {
        pass.SetPipeline(pipeline);
        pass.SetVertexBuffer(0, _vertices);
        pass.SetIndexBuffer(_indices, GpuIndexFormat.Uint32);
        pass.DrawIndexed(_count);
    }

    private void Bind(IGpuRenderPassEncoder pass, IPassResources res, IGpuRenderPipeline pipeline, params GpuBindGroupEntry[] entries)
    {
        using var layout = pipeline.GetBindGroupLayout(0);
        var group = res.TrackTransient(_device.CreateBindGroup(new() { Layout = layout, Entries = entries }));
        pass.SetBindGroup(0, group);
    }

    public void Draw(IGraphBuilder graph, ViewContext view, CameraView camera, Visitor visitor)
    {
        var format = view.View.Target.Format;
        if (!_output.TryGetValue(format, out var output))
            _output[format] = output = Pipeline("fullscreen", "develop", format);
        bool srgb = format is Rgba8UnormSrgb or Bgra8UnormSrgb;
        Span<float> frame = stackalloc float[32];
        frame.Clear();
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 4; col++)
                frame[col * 4 + row] = camera.Transform[row * 4 + col];
        frame[15] = 1;
        frame[16] = camera.Projection[0];
        frame[17] = camera.Projection[5];
        frame[18] = view.Width;
        frame[19] = view.Height;
        frame[20] = visitor.Time;
        frame[21] = srgb ? 1 : 0;
        frame[22] = visitor.Running;
        _device.Queue.WriteBuffer(_frame, 0, MemoryMarshal.AsBytes(frame));

        var shadow = graph.ImportTexture("station.sun", _sun);
        if (!_ready)
        {
            graph.RasterPass("tide.sun", new() { Depth = shadow }, (pass, _) =>
            {
                Geometry(pass, _occluders);
                _ready = true;
            });
        }
        uint[] size = [Math.Max(1,view.Width/2), Math.Max(1,view.Height/2)];
        var reflection = graph.CreateTexture("station.reflection", new() { Size = size, Format = Rgba16Float });
        var reflectZ = graph.CreateTexture("station.reflectZ", new() { Size = size, Format = Depth, ClearDepth = 0 });
        if (MathF.Abs(frame[12]) >= 13 || frame[14] > -.1f || frame[14] < -68)
        {
            graph.RasterPass("tide.reflection", new() { Color = [reflection], Depth = reflectZ }, (pass, res) =>
            {
                Bind(pass, res, _waterline, FromBuffer(0, _frame), FromTextureView(8, _trees), FromSampler(6, _repeat));
                Geometry(pass, _waterline);
            });
        }
        else graph.RasterPass("tide.reflection.clear", new() { Color = [reflection] }, (_, _) => { });
        var depth = graph.CreateTexture("station.depth", new() { Format = Depth, ClearDepth = 0 });
        var paint = graph.CreateTexture("station.paint", new() { Format = Rgba8Unorm });
        var normals = graph.CreateTexture("station.normal", new() { Format = Rgba16Float });
        graph.RasterPass("tide.geometry", new() { Color = [paint, normals], Depth = depth }, (pass, res) =>
        {
            Bind(pass, res, _gbuffer, FromBuffer(0, _frame), FromTextureView(5, _noise), FromTextureView(8, _trees), FromSampler(6, _repeat));
            Geometry(pass, _gbuffer);
        });
        var hdr = graph.CreateTexture("station.hdr", new() { Format = Rgba16Float });
        graph.RasterPass("tide.lighting", new()
        {
            Color = [hdr],
            Reads = [Sample(depth), Sample(paint), Sample(normals), Sample(shadow), Sample(reflection)],
        }, (pass, res) =>
        {
            GpuBindGroupEntry Source(uint binding, GraphTexture tex) =>
                FromTextureView(binding, res.TrackTransient(res.Texture(tex).CreateView()));
            pass.SetPipeline(_light);
            Bind(pass, res, _light, FromBuffer(0, _frame), Source(1, depth), Source(2, paint), Source(3, normals), Source(4, shadow),
                FromTextureView(5, _noise), FromSampler(6, _repeat), FromSampler(7, _compare), Source(9, reflection));
            pass.Draw(3);
        });

        uint[] small = [Math.Max(1,view.Width/4), Math.Max(1,view.Height/4)];
        var glow = graph.CreateTexture("station.glow", new() { Size = small, Format = Rgba16Float });
        graph.RasterPass("tide.bloom", new() { Color = [glow], Reads = [Sample(hdr)] }, (pass, res) =>
        {
            pass.SetPipeline(_glow);
            Bind(pass, res, _glow, FromBuffer(0, _frame), FromSampler(6, _repeat),
                FromTextureView(10, res.TrackTransient(res.Texture(hdr).CreateView())));
            pass.Draw(3);
        });
        graph.RasterPass("tide.film", new()
        {
            Color = [view.Target], Reads = [Sample(hdr), Sample(glow), Sample(depth), Sample(normals), Sample(paint)],
        }, (pass, res) =>
        {
            GpuBindGroupEntry Source(uint binding, GraphTexture tex) =>
                FromTextureView(binding, res.TrackTransient(res.Texture(tex).CreateView()));
            pass.SetPipeline(output);
            Bind(pass, res, output, FromBuffer(0, _frame), Source(1, depth), Source(2, paint), Source(3, normals),
                FromSampler(6, _repeat), Source(10, hdr), Source(11, glow));
            pass.Draw(3);
        });
    }

    private static GraphAccess Sample(GraphTexture texture) => GraphAccess.Read(texture, GraphTextureUsage.Sampled);
}
