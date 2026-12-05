using Icicle.Gpu;

namespace Icicle.Render.Pools;

/// <summary>Records commands copying contents from an old buffer into its larger replacement.</summary>
public delegate void MoveContents(IGpuCommandEncoder encoder, IGpuBuffer from, IGpuBuffer to);

/// <summary>A GPU buffer that is recreated whenever its contents outgrow it; empty until first <see cref="Grow"/>.</summary>
public sealed class GrowableBuffer : IDisposable
{
    /// <summary>Default mover copying the entire old buffer starting at offset 0.</summary>
    public static readonly MoveContents KeepContents = (encoder, from, to) =>
        encoder.CopyBufferToBuffer(from, 0, to, 0, from.Size);

    private readonly GpuSession _session;
    private readonly string _label;
    private readonly GpuBufferUsage _usage;
    private IGpuBuffer? _buffer;

    public GrowableBuffer(GpuSession session, string label, GpuBufferUsage usage)
    {
        _session = session;
        _label = label;
        _usage = usage;
    }

    /// <summary>Replaced whenever the buffer grows; throws if accessed before first <see cref="Grow"/>.</summary>
    public IGpuBuffer Buffer => _buffer ?? throw new InvalidOperationException($"GrowableBuffer \"{_label}\" has not been allocated yet.");

    /// <summary>Whether an underlying buffer has been allocated.</summary>
    public bool IsAllocated => _buffer is not null;

    /// <summary>Allocated byte size (0 before first <see cref="Grow"/>).</summary>
    public ulong Size => _buffer?.Size ?? 0UL;

    /// <summary>Reallocates to <paramref name="bytes"/>, optionally migrating contents via <paramref name="move"/>.</summary>
    public IGpuBuffer Grow(ulong bytes, MoveContents? move = null)
    {
        var old = _buffer;
        var next = _session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = _label,
            Size = bytes,
            Usage = _usage,
        });
        if (old is not null && move is not null)
        {
            using var encoder = _session.Device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = $"{_label}.grow" });
            move(encoder, old, next);
            using var cmd = encoder.Finish();
            _session.Device.Queue.Submit([cmd]);
        }
        if (old is not null)
        {
            old.Destroy();
            old.Dispose();
        }
        _buffer = next;
        return next;
    }

    public void Destroy()
    {
        if (_buffer is not null)
        {
            _buffer.Destroy();
            _buffer.Dispose();
        }
        _buffer = null;
    }

    public void Dispose() => Destroy();

    /// <summary>Returns a refusal reason if <paramref name="sizes"/> exceed device limits or <paramref name="budget"/>; otherwise null.</summary>
    public static string? StorageRefusal(
        GpuSession session,
        string name,
        ReadOnlySpan<ulong> sizes,
        ulong? budget = null)
    {
        var limits = session.Device.Limits;
        var most = Math.Min(limits.MaxStorageBufferBindingSize, limits.MaxBufferSize);
        ulong biggest = 0;
        ulong total = 0;
        for (var i = 0; i < sizes.Length; i++)
        {
            if (sizes[i] > biggest) biggest = sizes[i];
            total += sizes[i];
        }
        if (biggest > most)
            return $"{name} needs {biggest} bytes, more than the {most} the device allows a storage buffer.";
        if (budget is ulong b && total > b)
            return $"{name} needs {total} bytes, more than its Residency Budget of {b}.";
        return null;
    }

    /// <summary>Computes grown integer capacities (doubling short axes when allowed, else exact); returns null if no growth is needed.</summary>
    public static int[]? GrownCapacity(
        ReadOnlySpan<int> capacity,
        ReadOnlySpan<int> need,
        Func<int[], string?> refusal)
    {
        var anyShort = false;
        for (var i = 0; i < need.Length; i++)
        {
            if (need[i] > capacity[i])
            {
                anyShort = true;
                break;
            }
        }
        if (!anyShort) return null;

        var exact = capacity.ToArray();
        var doubled = capacity.ToArray();
        for (var i = 0; i < need.Length; i++)
        {
            if (need[i] > capacity[i])
            {
                exact[i] = need[i];
                var d = (long)capacity[i] * 2L;
                doubled[i] = (int)Math.Min(int.MaxValue, Math.Max(d, need[i]));
            }
        }
        if (refusal(doubled) is null) return doubled;
        var reason = refusal(exact);
        if (reason is not null) throw new ArgumentOutOfRangeException(nameof(need), reason);
        return exact;
    }
}
