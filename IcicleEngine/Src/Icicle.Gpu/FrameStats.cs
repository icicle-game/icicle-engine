using System.Runtime.InteropServices;

namespace Icicle.Gpu;

public enum GpuUnavailableReason
{
    Unsupported,
    NoSamples,
}

/// <summary>Frame statistics over the trailing one-second sliding window.</summary>
public sealed record FrameStats
{
    public double SampleMs { get; init; }
    public double CompletedFps { get; init; }
    public double? RequestedFps { get; init; }
    public int InFlight { get; init; }
    public double? GpuFrameMs { get; init; }
    public int GpuSamples { get; init; }
    public GpuUnavailableReason? GpuUnavailable { get; init; }
}

public sealed record GpuPassTime(
    string Id,
    string Feature,
    string View,
    double StartMs,
    double Ms);

/// <summary>GPU timing profile for a single rendered frame.</summary>
public sealed record GpuFrameProfile
{
    public required int Step { get; init; }
    public required double Ms { get; init; }
    /// <summary>True when all non-zero raw timestamp ticks have zero low 16 bits (65.536 us quantization).</summary>
    public bool Quantized { get; init; }
    public IReadOnlyList<GpuPassTime>? Passes { get; init; }
}

public interface IFrameProfileSink
{
    bool PassTiming { get; }
    void Keep(GpuFrameProfile profile);
}

internal readonly record struct TimedPassInfo(string Id, string Feature, string View);

/// <summary>Pure in-memory 1-second sliding window for Frame Stats and Frame Pacing.</summary>
public sealed class FrameWindow
{
    private const double WindowMs = 1000.0;

    private sealed class PendingFrame(double at)
    {
        public double At { get; } = at;
    }

    private readonly record struct GpuSample(double At, double Ms);

    private readonly Func<double> _now;
    private readonly bool _timestampsSupported;
    private readonly double _started;
    private readonly Lock _sync = new();
    private readonly List<double> _completions = [];
    private readonly List<double> _requests = [];
    private readonly List<GpuSample> _samples = [];
    private readonly HashSet<PendingFrame> _pending = [];

    public FrameWindow(Func<double> now, bool timestampsSupported = true)
    {
        _now = now;
        _timestampsSupported = timestampsSupported;
        _started = now();
    }

    /// <summary>Records a submitted frame and returns a callback invoked once its GPU work settles.</summary>
    public Action<bool> Submitted()
    {
        var frame = new PendingFrame(_now());
        lock (_sync)
        {
            _pending.Add(frame);
        }
        return completed =>
        {
            lock (_sync)
            {
                if (!_pending.Remove(frame) || !completed) return;
                var at = _now();
                _completions.Add(at);
                PruneLocked(at);
            }
        };
    }

    /// <summary>Records a measured GPU frame time in milliseconds; returns false for out-of-range samples.</summary>
    public bool RecordGpuTime(double ms)
    {
        if (!(ms >= 0.0 && ms <= WindowMs)) return false;
        lock (_sync)
        {
            var at = _now();
            _samples.Add(new GpuSample(at, ms));
            PruneLocked(at);
            return true;
        }
    }

    /// <summary>Counts a driver frame request and returns whether fewer than 2 frames are currently in flight.</summary>
    public bool Ready()
    {
        lock (_sync)
        {
            var at = _now();
            _requests.Add(at);
            PruneLocked(at);
            return InFlightLocked(at) < 2;
        }
    }

    public FrameStats Read()
    {
        lock (_sync)
        {
            var at = _now();
            PruneLocked(at);
            var span = Math.Min(WindowMs, at - _started);
            double Rate(int n) => span > 0.0 ? n * 1000.0 / span : 0.0;

            double? gpuFrameMs = null;
            GpuUnavailableReason? unavailable = null;
            if (_samples.Count > 0)
            {
                double sum = 0;
                for (var i = 0; i < _samples.Count; i++)
                    sum += _samples[i].Ms;
                gpuFrameMs = sum / _samples.Count;
            }
            else
            {
                unavailable = _timestampsSupported ? GpuUnavailableReason.NoSamples : GpuUnavailableReason.Unsupported;
            }

            return new FrameStats
            {
                SampleMs = span,
                CompletedFps = Rate(_completions.Count),
                RequestedFps = _requests.Count > 0 ? Rate(_requests.Count) : null,
                InFlight = InFlightLocked(at),
                GpuFrameMs = gpuFrameMs,
                GpuSamples = _samples.Count,
                GpuUnavailable = unavailable,
            };
        }
    }

    private void PruneLocked(double at)
    {
        var cutoff = at - WindowMs;

        var ci = 0;
        while (ci < _completions.Count && _completions[ci] <= cutoff) ci++;
        if (ci > 0) _completions.RemoveRange(0, ci);

        var ri = 0;
        while (ri < _requests.Count && _requests[ri] <= cutoff) ri++;
        if (ri > 0) _requests.RemoveRange(0, ri);

        var si = 0;
        while (si < _samples.Count && _samples[si].At <= cutoff) si++;
        if (si > 0) _samples.RemoveRange(0, si);
    }

    private int InFlightLocked(double at)
    {
        var count = 0;
        foreach (var f in _pending)
        {
            if (at - f.At <= WindowMs) count++;
        }
        return count;
    }
}

/// <summary>Collects frame rates, backpressure, and 3-slot timestamp query profiles for one <see cref="GpuSession"/>.</summary>
public sealed class FrameStatsCollector : IDisposable
{
    private const int SlotCount = 3;
    private const uint MaxQueries = 4096;

    private sealed class Slot
    {
        public required int Index { get; init; }
        public uint Count { get; set; }
        public required IGpuQuerySet QuerySet { get; set; }
        public required IGpuBuffer Resolve { get; set; }
        public required IGpuBuffer Readback { get; set; }
        public bool Busy { get; set; }

        public void DestroyResources()
        {
            QuerySet.Destroy();
            QuerySet.Dispose();
            Resolve.Destroy();
            Resolve.Dispose();
            Readback.Destroy();
            Readback.Dispose();
        }
    }

    private readonly GpuSession _session;
    private readonly IFrameProfileSink _profiles;
    private readonly bool _supported;
    private readonly FrameWindow _window;
    private readonly double _timestampPeriod;
    private readonly Lock _slotLock = new();
    private Slot[]? _slots;

    public FrameStatsCollector(GpuSession session, Func<double> now, IFrameProfileSink profiles)
    {
        _session = session;
        _profiles = profiles;
        _supported = session.Features.Contains("timestamp-query");
        _window = new FrameWindow(now, _supported);
        _timestampPeriod = session.Device.Queue.TimestampPeriod > 0 ? session.Device.Queue.TimestampPeriod : 1.0;
    }

    public bool Ready() => _window.Ready();
    public FrameStats Read() => _window.Read();

    public void Dispose()
    {
        lock (_slotLock)
        {
            if (_slots is null) return;
            foreach (var slot in _slots)
                slot.DestroyResources();
            _slots = null;
        }
    }

    internal void RecordFrame(
        IGpuCommandEncoder encoder,
        int passes,
        int? step,
        Func<Func<TimedPassInfo, GpuPassTimestampWrites?>, IGpuCommandEncoder> encode,
        Action submit)
    {
        var wantPasses = step.HasValue && _profiles.PassTiming;
        var slot = AcquireSlot(passes, wantPasses);
        var timedPasses = slot is not null && wantPasses ? new List<TimedPassInfo>(passes) : null;
        var readbackStarted = false;
        try
        {
            if (slot is not null)
            {
                using var beginPass = encoder.BeginComputePass(new GpuComputePassDescriptor
                {
                    Label = "frame timing begin",
                    TimestampWrites = new GpuPassTimestampWrites(slot.QuerySet, BeginningOfPassWriteIndex: 0),
                });
                beginPass.End();
            }

            var finalEncoder = encode(info =>
            {
                if (slot is null || timedPasses is null) return null;
                var k = (uint)timedPasses.Count;
                if (4u + 2u * k > slot.Count) return null;
                timedPasses.Add(info);
                return new GpuPassTimestampWrites(slot.QuerySet, 2u + 2u * k, 3u + 2u * k);
            });

            var used = 2u + 2u * (uint)(timedPasses?.Count ?? 0);
            if (slot is not null)
            {
                using var endPass = finalEncoder.BeginComputePass(new GpuComputePassDescriptor
                {
                    Label = "frame timing end",
                    TimestampWrites = new GpuPassTimestampWrites(slot.QuerySet, EndOfPassWriteIndex: 1),
                });
                endPass.End();
                finalEncoder.ResolveQuerySet(slot.QuerySet, 0, used, slot.Resolve, 0);
                finalEncoder.CopyBufferToBuffer(slot.Resolve, 0, slot.Readback, 0, 8UL * used);
            }

            submit();

            var settle = _window.Submitted();
            _ = TrackWorkDoneAsync(_session.Device.Queue.OnSubmittedWorkDoneAsync(), settle);

            if (slot is not null)
            {
                var byteCount = 8UL * used;
                var mapTask = slot.Readback.MapAsync(GpuMapMode.Read, 0, byteCount);
                readbackStarted = true;
                _ = CompleteReadbackAsync(mapTask, slot, used, byteCount, step, timedPasses);
            }
        }
        finally
        {
            if (slot is not null && !readbackStarted)
            {
                lock (_slotLock) slot.Busy = false;
            }
        }
    }

    private async Task CompleteReadbackAsync(
        Task mapTask,
        Slot slot,
        uint used,
        ulong byteCount,
        int? step,
        List<TimedPassInfo>? timedPasses)
    {
        ulong[] stamps;
        try
        {
            await mapTask.ConfigureAwait(false);
            // Dispose frees the buffer under the same lock, and the times are read straight from its memory.
            lock (_slotLock)
            {
                try
                {
                    var bytes = slot.Readback.GetMappedRange(0, byteCount);
                    stamps = MemoryMarshal.Cast<byte, ulong>(bytes).Slice(0, (int)used).ToArray();
                }
                finally
                {
                    slot.Readback.Unmap();
                    slot.Busy = false;
                }
            }
        }
        catch
        {
            lock (_slotLock) slot.Busy = false;
            return;
        }

        if (stamps.Length < 2) return;
        var begin = stamps[0];
        var end = stamps[1];
        if (end < begin) return;
        var ms = ToMs(end - begin);
        if (!_window.RecordGpuTime(ms)) return;
        if (!step.HasValue) return;

        var hasNonZero = false;
        var allQuantized = true;
        for (var i = 0; i < stamps.Length; i++)
        {
            var t = stamps[i];
            if (t == 0) continue;
            hasNonZero = true;
            if ((t & 0xFFFFUL) != 0)
            {
                allQuantized = false;
                break;
            }
        }

        List<GpuPassTime>? passTimes = null;
        if (timedPasses is not null)
        {
            passTimes = new List<GpuPassTime>(timedPasses.Count);
            for (var k = 0; k < timedPasses.Count; k++)
            {
                var from = stamps[2 + 2 * k];
                var to = stamps[3 + 2 * k];
                if (to < from) continue;
                var info = timedPasses[k];
                passTimes.Add(new GpuPassTime(info.Id, info.Feature, info.View, ToMs(from - begin), ToMs(to - from)));
            }
        }

        _profiles.Keep(new GpuFrameProfile
        {
            Step = step.Value,
            Ms = ms,
            Quantized = hasNonZero && allQuantized,
            Passes = passTimes,
        });
    }

    private static async Task TrackWorkDoneAsync(Task workDone, Action<bool> settle)
    {
        try
        {
            await workDone.ConfigureAwait(false);
            settle(true);
        }
        catch
        {
            settle(false);
        }
    }

    private double ToMs(ulong ticks) => ticks * _timestampPeriod / 1e6;

    private static ulong AlignedQueryBytes(uint queries) => ((8UL * queries + 255UL) / 256UL) * 256UL;

    private Slot AllocateSlot(int index, uint count) => new()
    {
        Index = index,
        Count = count,
        QuerySet = _session.Device.CreateQuerySet(new GpuQuerySetDescriptor
        {
            Label = $"frame timing {index}",
            Type = GpuQueryType.Timestamp,
            Count = count,
        }),
        Resolve = _session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = $"frame timing resolve {index}",
            Size = AlignedQueryBytes(count),
            Usage = GpuBufferUsage.QueryResolve | GpuBufferUsage.CopySrc,
        }),
        Readback = _session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = $"frame timing readback {index}",
            Size = AlignedQueryBytes(count),
            Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.MapRead,
        }),
    };

    private Slot? AcquireSlot(int passes, bool wantPasses)
    {
        if (!_supported) return null;
        lock (_slotLock)
        {
            if (_slots is null)
            {
                _slots = new Slot[SlotCount];
                for (var i = 0; i < SlotCount; i++)
                    _slots[i] = AllocateSlot(i, 2);
            }

            Slot? free = null;
            for (var i = 0; i < _slots.Length; i++)
            {
                if (!_slots[i].Busy)
                {
                    free = _slots[i];
                    break;
                }
            }
            if (free is null) return null;

            var needed = Math.Min(MaxQueries, 2u + 2u * (uint)Math.Max(0, passes));
            if (wantPasses && free.Count < needed)
            {
                var nextPow2 = 1u;
                while (nextPow2 < needed && nextPow2 < MaxQueries) nextPow2 <<= 1;
                var allocated = AllocateSlot(free.Index, Math.Min(nextPow2, MaxQueries));
                free.DestroyResources();
                free.Count = allocated.Count;
                free.QuerySet = allocated.QuerySet;
                free.Resolve = allocated.Resolve;
                free.Readback = allocated.Readback;
            }
            free.Busy = true;
            return free;
        }
    }
}
