using Icicle.Gpu;

namespace Icicle.Gpu.Tests;

public sealed class GpuSessionScopeTests
{
    private sealed class Derived(string name, List<string> log) : IDisposable
    {
        public int Disposals;

        public void Dispose()
        {
            Disposals++;
            lock (log) log.Add(name);
        }
    }

    private sealed class First(Derived inner) : IDisposable
    {
        public Derived Inner { get; } = inner;
        public void Dispose() => Inner.Dispose();
    }

    [Fact]
    public void SharedCreatesOneObjectPerTypeAndSession()
    {
        var log = new List<string>();
        using var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        var creates = 0;

        var a = session.Shared(_ => { creates++; return new First(new Derived("a", log)); });
        var b = session.Shared(_ => { creates++; return new First(new Derived("b", log)); });

        Assert.Same(a, b);
        Assert.Equal(1, creates);
        using var other = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        Assert.NotSame(a, other.Shared(_ => new First(new Derived("c", log))));
    }

    private sealed class Second(Derived inner) : IDisposable
    {
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public async Task ConcurrentFirstCallsCreateTheSharedObjectOnce()
    {
        var log = new List<string>();
        using var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        var creates = 0;
        using var start = new ManualResetEventSlim(false);
        var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return session.Shared(_ =>
            {
                Interlocked.Increment(ref creates);
                Thread.Sleep(20);
                return new First(new Derived("a", log));
            });
        })).ToArray();
        start.Set();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, creates);
        Assert.All(results, r => Assert.Same(results[0], r));
    }

    [Fact]
    public void SessionDisposesSharedObjectsInReverseCreationOrder()
    {
        var log = new List<string>();
        var device = new FakeGpuDevice([]);
        var session = GpuSession.CreateBorrowed(device);
        // Second is created inside First's create, so First depends on it and goes first.
        session.Shared(s =>
        {
            s.Shared(_ => new Second(new Derived("second", log)));
            return new First(new Derived("first", log));
        });
        session.OnDispose(() => log.Add("callback"));

        session.Dispose();

        Assert.Equal(["callback", "first", "second"], log);
    }

    [Fact]
    public void SharedOnADisposedSessionDisposesTheObjectAtOnce()
    {
        var log = new List<string>();
        var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        session.Dispose();
        var creates = 0;

        var shared = session.Shared(_ => { creates++; return new First(new Derived("late", log)); });
        var again = session.Shared(_ => { creates++; return new First(new Derived("late", log)); });

        Assert.Same(shared, again);
        Assert.Equal(1, creates);
        Assert.Equal(1, shared.Inner.Disposals);
    }

    [Fact]
    public void SharedObjectsCreatingBuffersLeaveNoneBehindOnADisposedSession()
    {
        var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        session.Dispose();

        session.Shared(s => new OwnedBuffer(s.CreateBuffer(new GpuBufferDescriptor { Label = "dummy", Size = 16, Usage = GpuBufferUsage.Uniform })));

        Assert.Equal(0, session.Stats().Buffers);
    }

    private sealed class OwnedBuffer(IGpuBuffer buffer) : IDisposable
    {
        public void Dispose()
        {
            buffer.Destroy();
            buffer.Dispose();
        }
    }

    private static IGpuTexture CreateTexture(GpuSession session) => session.CreateTexture(new GpuTextureDescriptor
    {
        Label = "t",
        Size = new(4, 4),
        Format = GpuTextureFormat.Rgba8Unorm,
        Usage = GpuTextureUsage.TextureBinding,
    });

    private static IGpuBuffer CreateBuffer(GpuSession session) =>
        session.CreateBuffer(new GpuBufferDescriptor { Label = "b", Size = 16, Usage = GpuBufferUsage.Uniform });

    [Fact]
    public void DestroyingATrackedResourceDisposesItsDerivedObjectsInReverseOrderOnce()
    {
        var log = new List<string>();
        using var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        var texture = CreateTexture(session);
        var buffer = CreateBuffer(session);
        var view = new Derived("view", log);
        session.DisposeWith(texture, view);
        session.DisposeWith(texture, new Derived("group", log));
        session.DisposeWith(buffer, new Derived("bufferGroup", log));

        texture.Destroy();
        texture.Dispose();
        buffer.Dispose();

        Assert.Equal(["group", "view", "bufferGroup"], log);
        Assert.Equal(1, view.Disposals);
    }

    [Fact]
    public void DisposeWithAnAlreadyDestroyedResourceDisposesAtOnce()
    {
        var log = new List<string>();
        using var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        var buffer = CreateBuffer(session);
        buffer.Destroy();

        session.DisposeWith(buffer, new Derived("late", log));

        Assert.Equal(["late"], log);
    }

    [Fact]
    public void DisposeWithRejectsAResourceThisSessionDoesNotTrack()
    {
        using var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        using var other = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        var raw = new FakeGpuDevice([]).CreateTexture(new GpuTextureDescriptor
        {
            Label = "raw",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.TextureBinding,
        });

        Assert.Throws<ArgumentException>(() => session.DisposeWith(raw, new Derived("x", [])));
        Assert.Throws<ArgumentException>(() => session.DisposeWith(CreateBuffer(other), new Derived("y", [])));
    }

    [Fact]
    public async Task DisposingTheSessionDisposesDerivedObjectsOfLiveResources()
    {
        var log = new List<string>();
        var borrowed = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        borrowed.DisposeWith(CreateTexture(borrowed), new Derived("borrowed", log));
        var owned = await GpuSession.CreateAsync(new FakeGpu(new FakeGpuAdapter()));
        owned.DisposeWith(CreateBuffer(owned), new Derived("owned", log));

        borrowed.Dispose();
        owned.Dispose();

        Assert.Equal(["borrowed", "owned"], log);
    }

    private sealed class Throwing : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("derived failure");
    }

    [Fact]
    public void AThrowingDerivedObjectStillLetsTheResourceAndTheOthersGo()
    {
        var log = new List<string>();
        using var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        var buffer = CreateBuffer(session);
        session.DisposeWith(buffer, new Derived("kept", log));
        session.DisposeWith(buffer, new Throwing());

        var ex = Assert.Throws<InvalidOperationException>(buffer.Destroy);

        Assert.Equal("derived failure", ex.Message);
        Assert.Equal(["kept"], log);
        Assert.True(GpuUnwrap.Unwrap<FakeGpuBuffer>(buffer).Destroyed);
        Assert.Equal(0, session.Stats().Buffers);
    }
}
