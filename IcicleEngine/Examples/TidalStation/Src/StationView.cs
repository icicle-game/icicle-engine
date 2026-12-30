using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using static Icicle.Gpu.GpuBindGroupEntry;
using static Icicle.Gpu.GpuTextureFormat;

internal sealed class StationView(World world, IGpuDevice device) : IViewFeature
{
    private bool _loaded;

    private sealed class Cache : IDisposable
    {
        public StationRenderer? Renderer;
        public void Dispose() => Renderer?.Dispose();
    }

    public string Id => "tide.render";
    public IReadOnlyList<string>? Before => null;
    public IReadOnlyList<string>? After => null;

    public void Setup(IGraphBuilder graph, ViewContext view)
    {
        if (!CameraView.TryFromContext(view, out var camera) || camera is null) return;
        // A packaged Desktop game can present before the asynchronous content loads commit.
        if (!_loaded)
        {
            var assets = world.GetObjectResource<AssetStore>(CoreResources.Assets)!;
            bool pending = false;
            void Check(ComponentDefinition component, string field) =>
                world.Query(new QuerySpec([QueryTerm.Read(component)])).ForEach((_, row) =>
                    pending |= assets.GetState((uint)row.Read(component)![field]!) == AssetState.Loading);
            Check(Game.Displays, "atlas");
            Check(Game.Displays, "rock");
            Check(Game.Displays, "branches");
            Check(MeshRendererComponents.MeshRenderer, "mesh");
            if (pending) return;
            _loaded = true;
        }
        var cache = graph.PerView("plant", static () => new Cache());
        if (cache.Renderer is { } existing && camera.Path.Id == "tide.scene" && !existing.SyncScene(world))
        {
            existing.Dispose();
            cache.Renderer = null;
        }
        cache.Renderer ??= new StationRenderer(device, new Station(world));
        cache.Renderer.Draw(graph, view, camera, world, Game.Player(world));
    }
}

internal sealed partial class StationRenderer : IDisposable
{
    private const GpuTextureFormat Depth = Depth32Float;
    private readonly IGpuDevice _device;
    private readonly Stack<IDisposable> _resources = [];
    private readonly IGpuBuffer _vertices, _indices, _frame;
    private readonly IGpuTexture _sun, _valley, _clearance;
    private readonly IGpuTextureView _noise, _atlas, _branches, _rock;
    private const int FrameFloats = 60 + 6 * 124;
    private readonly IGpuSampler _repeat, _compare;
    private readonly uint _count;
    private readonly Dictionary<Entity, (int Start, MeshData Mesh, float[] Matrix, bool Rotor)> _parts;
    private readonly List<(Entity Entity, int Start, MeshData Mesh, Vertex[] Buffer)> _rotors;
    private readonly IGpuRenderPipeline _occluders, _forest, _underneath, _gbuffer, _waterline, _light, _glow, _resolve;
    private readonly float[] _previous = new float[24];
    private int _phase, _frames;
    private Effect _previousEffects;
    private int _previousAa;
    private long _sampleStart;
    private float _fps;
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

    public StationRenderer(IGpuDevice device, Station station)
    {
        _device = device;
        try
        {
            var grid = station.BakeLighting();
            _origin = new(grid.Origin.X, grid.Origin.Y, grid.Origin.Z);
            _step = new(grid.Spacing.X, grid.Spacing.Y, grid.Spacing.Z);
            _irradiance = UploadLighting(grid);
            _vertices = Upload(station.Vertices, GpuBufferUsage.Vertex);
            _indices = Upload(station.Indices, GpuBufferUsage.Index);
            _rotors = station.Rotors;
            _parts = station.Parts;
            _count = (uint)station.Indices.Count;
            _frame = Keep(device.CreateBuffer(new() { Size = FrameFloats * 4, Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst }));
            _sun = Keep(device.CreateTexture(new()
            {
                Label = "Station daylight", Format = Depth, Size = new(4096, 4096),
                Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding,
            }));
            _clearance = Keep(device.CreateTexture(new()
            {
                Label = "Control room floor clearance", Format = Depth, Size = new(1536, 1536),
                Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding,
            }));
            var map = Keep(device.CreateTexture(new()
            {
                Label = "Weathering and waves", Format = Rgba8Unorm, Size = new(1024, 1024), MipLevelCount = 11,
                Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.TextureBinding,
            }));
            Weathering.Upload(device, map);
            _noise = Keep(map.CreateView());
            _atlas = Upload(station.Atlas, "Control panels");
            _rock = Upload(station.Rock, "Cliff grain");
            _branches = Upload(station.Branches, "Boughs");
            _valley = Keep(device.CreateTexture(new()
            {
                Label = "Valley daylight", Format = Depth, Size = new(4096, 4096),
                Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding,
            }));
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
            _occluders = Pipeline("sunVertex", "cutout");
            _forest = Pipeline("valleyVertex", "cutout");
            _underneath = Pipeline("underneath", null);
            _waterline = Pipeline("mirror", "bank", Rgba16Float);
            _light = Pipeline("fullscreen", "lighting", Rgba16Float);
            _resolve = Pipeline("fullscreen", "resolve", Rgba16Float);
            _glow = Pipeline("fullscreen", "bloom", Rgba16Float);
            _gbuffer = Pipeline("sceneVertex", "surface", Rgba8Unorm, Rgba16Float);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private IGpuTextureView Upload(BakedTexture image, string label)
    {
        var panels = Keep(_device.CreateTexture(new()
        {
            Label = label, Format = image.EffectiveFormat,
            Size = new((uint)image.Width, (uint)image.Height), MipLevelCount = (uint)image.Levels.Count,
            Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.TextureBinding,
        }));
        for (int i = 0; i < image.Levels.Count; i++)
        {
            uint w = (uint)Math.Max(1, image.Width >> i), h = (uint)Math.Max(1, image.Height >> i);
            _device.Queue.WriteTexture(new() { Texture = panels, MipLevel = (uint)i }, image.Levels[i],
                new() { BytesPerRow = w * 4 }, new(w, h));
        }
        return Keep(panels.CreateView());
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

    // Only the Scene view needs to track arbitrary edits. Rebuild on membership or mesh changes.
    public bool SyncScene(World world)
    {
        var assets = world.GetObjectResource<AssetStore>(CoreResources.Assets)!;
        var hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        int count = 0;
        bool valid = true;
        world.Query(Station.MeshQuery).ForEach((entity, row) =>
        {
            if (!valid || !VisibilityComponents.Drawn(
                    row.GetField<string>(VisibilityComponents.InheritedVisibility, "state"), hidden, entity)) return;
            count++;
            if (!_parts.TryGetValue(entity, out var part) || part.Rotor != row.Has(Game.Rotor) ||
                !ReferenceEquals(assets.GetData(row.GetField<uint>(MeshRendererComponents.MeshRenderer, "mesh")), part.Mesh))
            {
                valid = false;
                return;
            }
            if (part.Rotor) return;
            var matrix = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
            if (part.Matrix.AsSpan().SequenceEqual(matrix)) return;
            int size = part.Mesh.Positions.Length / 3;
            var buffer = ArrayPool<Vertex>.Shared.Rent(size);
            try
            {
                var vertices = buffer.AsSpan(0, size);
                Station.Transform(part.Mesh, matrix, vertices);
                _device.Queue.WriteBuffer(_vertices, (ulong)(part.Start * Marshal.SizeOf<Vertex>()), MemoryMarshal.AsBytes(vertices));
                matrix.CopyTo(part.Matrix, 0);
                _ready = false;
            }
            finally { ArrayPool<Vertex>.Shared.Return(buffer); }
        });
        return valid && count == _parts.Count;
    }

    public void Draw(IGraphBuilder graph, ViewContext view, CameraView camera, World world, Visitor visitor)
    {
        foreach (var (entity, start, mesh, buffer) in _rotors)
        {
            Station.Transform(mesh, TransformMath.CurrentGlobalMatrix(world, entity), buffer);
            _device.Queue.WriteBuffer(_vertices, (ulong)(start * Marshal.SizeOf<Vertex>()), MemoryMarshal.AsBytes(buffer.AsSpan()));
        }
        var format = view.View.Target.Format;
        if (!_output.TryGetValue(format, out var output))
            _output[format] = output = Pipeline("fullscreen", "develop", format);
        bool srgb = format is Rgba8UnormSrgb or Bgra8UnormSrgb;
        Span<float> frame = stackalloc float[FrameFloats];
        frame.Clear();
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 4; col++)
                frame[col * 4 + row] = camera.Transform[row * 4 + col];
        frame[15] = 1;
        frame[16] = camera.Projection[0];
        frame[17] = camera.Projection[5];
        frame[18] = view.Width;
        frame[19] = view.Height;
        var now = Stopwatch.GetTimestamp();
        if (_sampleStart == 0) _sampleStart = now;
        else
        {
            _frames++;
            double elapsed = Stopwatch.GetElapsedTime(_sampleStart, now).TotalSeconds;
            if (elapsed >= .5)
            {
                _fps = (float)Math.Round(_frames / elapsed);
                _frames = 0;
                _sampleStart = now;
            }
        }
        frame[58] = visitor.ShowFps && !visitor.Graphics.Open ? Math.Min(9999, _fps) : -1;
        visitor.Speeds.CopyTo(frame[52..]);
        visitor.History.CopyTo(frame[60..]);
        frame[20] = visitor.Time;
        frame[21] = srgb ? 1 : 0;
        frame[22] = visitor.Running;
        frame[23] = visitor.Indirect ? 1 : 0;
        _origin.CopyTo(frame[24..]);
        _step.CopyTo(frame[28..]);
        var history = graph.History("station.history", new GraphTextureDescriptor() { Format = Rgba16Float });
        var graphics = visitor.Graphics;
        var effects = graphics.Effects & ~Effect.Fps;
        bool reset = graphics.Antialiasing != 2 || _previousAa != graphics.Antialiasing || effects != _previousEffects
            || !_ready || !history.HasState || !frame[16..20].SequenceEqual(_previous.AsSpan(16,4))
            || frame[22] != _previous[22]
            || Vector3.DistanceSquared(new(frame[12..]), new(_previous.AsSpan(12))) > 1
            || Vector3.Dot(new(frame[8..]), new(_previous.AsSpan(8))) < .97f;
        ReadOnlySpan<Vector2> samples = [new(1,-3),new(-1,3),new(5,1),new(-3,-5),
                                        new(-5,5),new(-7,-1),new(3,7),new(7,-7)];
        var jitter = reset ? Vector2.Zero : samples[_phase]/8;
        frame[27] = reset ? 0 : 1;
        frame[31] = reset ? 0 : _phase;
        _previous.AsSpan(0,16).CopyTo(frame[32..]);
        jitter.CopyTo(frame[48..]);
        frame[50] = graphics.Antialiasing;
        frame[51] = (int)effects;
        // Picking and screenshots redraw the view without committing a new history texture.
        if (graph.Advances)
        {
            _phase = reset ? 0 : (_phase + 1) % samples.Length;
            _previousEffects = effects;
            _previousAa = graphics.Antialiasing;
            frame[..24].CopyTo(_previous);
        }
        _device.Queue.WriteBuffer(_frame, 0, MemoryMarshal.AsBytes(frame));

        var shadow = graph.ImportTexture("station.sun", _sun);
        var valley = graph.ImportTexture("station.valley", _valley);
        var clearance = graph.ImportTexture("station.clearance", _clearance);
        if (!_ready)
        {
            graph.RasterPass("tide.clearance", new() { Depth = clearance }, (pass, _) =>
                Geometry(pass, _underneath));
            graph.RasterPass("tide.valley", new() { Depth = valley }, (pass, res) =>
            {
                Bind(pass, res, _forest, FromSampler(6, _repeat), FromTextureView(16, _branches));
                Geometry(pass, _forest);
            });
            graph.RasterPass("tide.sun", new() { Depth = shadow }, (pass, res) =>
            {
                Bind(pass, res, _occluders, FromSampler(6, _repeat), FromTextureView(16, _branches));
                Geometry(pass, _occluders);
                _ready = true;
            });
        }
        uint[] size = [Math.Max(1,view.Width/2), Math.Max(1,view.Height/2)];
        var reflection = graph.CreateTexture("station.reflection", new() { Size = size, Format = Rgba16Float });
        var reflectZ = graph.CreateTexture("station.reflectZ", new() { Size = size, Format = Depth, ClearDepth = 0 });
        if (graphics.Enabled(Effect.Water) && (MathF.Abs(frame[12]) >= 13 || frame[14] > -.1f || frame[14] < -68))
        {
            graph.RasterPass("tide.reflection", new() { Color = [reflection], Depth = reflectZ, Reads = [Sample(valley)] }, (pass, res) =>
            {
                Bind(pass, res, _waterline, FromBuffer(0, _frame), FromSampler(6, _repeat),
                    FromTextureView(16, _branches), FromSampler(7, _compare), FromTextureView(8, res.TrackTransient(res.Texture(valley).CreateView())));
                Geometry(pass, _waterline);
            });
        }
        else graph.RasterPass("tide.reflection.clear", new() { Color = [reflection] }, (_, _) => { });
        var depth = graph.CreateTexture("station.depth", new() { Format = Depth, ClearDepth = 0 });
        var paint = graph.CreateTexture("station.paint", new() { Format = Rgba8Unorm });
        var normals = graph.CreateTexture("station.normal", new() { Format = Rgba16Float });
        graph.RasterPass("tide.geometry", new() { Color = [paint, normals], Depth = depth }, (pass, res) =>
        {
            Bind(pass, res, _gbuffer, FromBuffer(0, _frame), FromTextureView(16, _branches), FromTextureView(5, _noise), FromSampler(6, _repeat));
            Geometry(pass, _gbuffer);
        });
        var current = graph.CreateTexture("station.hdr", new() { Format = Rgba16Float });
        graph.RasterPass("tide.lighting", new()
        {
            Color = [current],
            Reads = [Sample(depth), Sample(paint), Sample(normals), Sample(shadow), Sample(valley), Sample(clearance), Sample(reflection)],
        }, (pass, res) =>
        {
            GpuBindGroupEntry Source(uint binding, GraphTexture tex) =>
                FromTextureView(binding, res.TrackTransient(res.Texture(tex).CreateView()));
            pass.SetPipeline(_light);
            Bind(pass, res, _light, FromBuffer(0, _frame), Source(1, depth), Source(2, paint), Source(3, normals), Source(4, shadow),
                FromTextureView(5, _noise), FromSampler(6, _repeat), FromSampler(7, _compare), Source(8, valley), Source(9, reflection),
                FromTextureView(17, _rock), FromTextureView(15, _atlas), FromTextureView(12, _irradiance), Source(14, clearance));
            pass.Draw(3);
        });

        var hdr = history.Current;
        graph.RasterPass("tide.resolve", new()
        {
            Color = [hdr], Reads = [Sample(depth), Sample(paint), Sample(current), Sample(history.Previous)],
        }, (pass, res) =>
        {
            GpuBindGroupEntry Source(uint binding, GraphTexture tex) =>
                FromTextureView(binding, res.TrackTransient(res.Texture(tex).CreateView()));
            pass.SetPipeline(_resolve);
            Bind(pass, res, _resolve, FromBuffer(0, _frame), Source(1, depth), Source(2, paint),
                FromSampler(6, _repeat), Source(10, current), Source(13, history.Previous));
            pass.Draw(3);
        });
        uint[] small = [Math.Max(1,view.Width/4), Math.Max(1,view.Height/4)];
        var glow = graph.CreateTexture("station.glow", new() { Size = small, Format = Rgba16Float });
        if (!graphics.Enabled(Effect.Bloom))
            graph.RasterPass("tide.bloom.clear", new() { Color = [glow] }, (_, _) => { });
        else graph.RasterPass("tide.bloom", new() { Color = [glow], Reads = [Sample(hdr)] }, (pass, res) =>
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
                FromSampler(6, _repeat), Source(10, hdr), Source(11, glow), FromTextureView(15, _atlas));
            pass.Draw(3);
        });
    }

    private static GraphAccess Sample(GraphTexture texture) => GraphAccess.Read(texture, GraphTextureUsage.Sampled);
}
