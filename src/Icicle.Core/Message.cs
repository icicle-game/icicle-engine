using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Icicle.Core;

/// <summary>Definition of a POD buffered Message passed between Systems.</summary>
public class MessageDefinition : IDefinedEntry
{
    public static RegistryKind<MessageDefinition> Kind { get; } = new(
        "icicle.message",
        [Verb.Add]);

    private protected MessageDefinition(string id, ComponentSchema schema)
    {
        Id = id;
        Schema = schema;
    }

    public string Id { get; }
    public ComponentSchema Schema { get; }

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app) => app.Add(Kind, this);

    public static MessageDefinition Define(string id, ComponentSchema schema) => new(id, schema);

    public static MessageDefinition<T> Define<T>(string id, ComponentSchema schema) where T : unmanaged =>
        new(id, schema);

    public override string ToString() => Id;
}

/// <summary>Strongly-typed unmanaged POD <see cref="MessageDefinition"/>.</summary>
public sealed class MessageDefinition<T> : MessageDefinition where T : unmanaged
{
    internal MessageDefinition(string id, ComponentSchema schema) : base(id, schema) { }
}

/// <summary>Lazily cached lifecycle Messages for tracked Components (<see cref="ComponentDefinition.Track"/>).</summary>
public static class LifecycleMessage
{
    private sealed record Pair(MessageDefinition Added, MessageDefinition Removed);

    private static readonly ConditionalWeakTable<ComponentDefinition, Pair> Cache = new();
    private static readonly ComponentSchema EntitySchema = ComponentSchema.Create(("entity", FieldSchema.EntityRef));

    private static Pair PairOf(ComponentDefinition component)
    {
        ArgumentNullException.ThrowIfNull(component);
        if (!component.Track)
        {
            throw new InvalidOperationException(
                $"Component \"{component.Id}\" is not tracked, so it has no Lifecycle Messages.");
        }
        return Cache.GetValue(component, static c => new Pair(
            MessageDefinition.Define($"added({c.Id})", EntitySchema),
            MessageDefinition.Define($"removed({c.Id})", EntitySchema)));
    }

    public static MessageDefinition Added(ComponentDefinition component) => PairOf(component).Added;

    public static MessageDefinition Removed(ComponentDefinition component) => PairOf(component).Removed;
}

/// <summary>
/// Two-step-lifetime segmented POD Message store backed by 16-byte aligned unmanaged memory.
/// Retains values from the current and previous Step; <see cref="EndStep"/> frees expired segments.
/// </summary>
public sealed unsafe class MessageStore : IDisposable
{
    private const int SegmentBytes = 1 << 14; // 16 KiB

    private sealed class Log(MessageDefinition definition)
    {
        public MessageDefinition Definition { get; } = definition;
        public int StrideWords { get; } = Math.Max(1, definition.Schema.StrideWords);
        public int PerSegment { get; } = Math.Max(1, SegmentBytes / (Math.Max(1, definition.Schema.StrideWords) * 4));
        public nuint ByteLength { get; } = (nuint)FieldSchema.RoundUp(
            16,
            Math.Max(1, SegmentBytes / (Math.Max(1, definition.Schema.StrideWords) * 4)) *
            Math.Max(1, definition.Schema.StrideWords) * 4);
        public List<nint> Segments { get; } = [];
        public long Base { get; set; }
        public long First { get; set; }
        public long Mark { get; set; }
        public long End { get; set; }
    }

    private readonly Dictionary<MessageDefinition, Log> _logs = new(ReferenceEqualityComparer.Instance);
    private bool _disposed;

    public MessageStore(IEnumerable<MessageDefinition> messages)
    {
        foreach (var m in messages)
        {
            _logs.TryAdd(m, new Log(m));
        }
    }

    private Log LogOf(MessageDefinition m) =>
        _logs.TryGetValue(m, out var log)
            ? log
            : throw new KeyNotFoundException($"Message \"{m.Id}\" is not registered.");

    private static Span<uint> EnsureSlot(Log log, out int wordOffset)
    {
        var idx = log.End - log.Base;
        var segIdx = (int)(idx / log.PerSegment);
        while (segIdx >= log.Segments.Count)
        {
            var ptr = NativeMemory.AlignedAlloc(log.ByteLength, 16);
            NativeMemory.Clear(ptr, log.ByteLength);
            log.Segments.Add((nint)ptr);
        }
        var slotInSeg = (int)(idx % log.PerSegment);
        wordOffset = slotInSeg * log.StrideWords;
        var span = new Span<uint>((void*)log.Segments[segIdx], log.PerSegment * log.StrideWords);
        span.Slice(wordOffset, log.StrideWords).Clear();
        return span;
    }

    public void Write(MessageDefinition m, IReadOnlyDictionary<string, object?>? value = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        var span = EnsureSlot(log, out var at);
        m.Schema.WriteRecord(span, at, value);
        log.End++;
    }

    public void Write<T>(MessageDefinition<T> m, in T value) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        var span = EnsureSlot(log, out var at);
        m.Schema.WriteBlittable(span, at, in value);
        log.End++;
    }

    internal void WriteEntity(MessageDefinition m, Entity entity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        var span = EnsureSlot(log, out var at);
        span[at] = (uint)(entity.Raw & 0xFFFF_FFFFUL);
        span[at + 1] = (uint)(entity.Raw >> 32);
        log.End++;
    }

    public (long First, long End) Live(MessageDefinition m)
    {
        var log = LogOf(m);
        return (log.First, log.End);
    }

    public IEnumerable<Dictionary<string, object?>> Read(MessageDefinition m, long from, long to)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        var clampedFrom = Math.Max(from, log.First);
        var clampedTo = Math.Min(to, log.End);
        for (var seq = clampedFrom; seq < clampedTo; seq++)
        {
            yield return ReadOne(log, seq);
        }
    }

    private static Dictionary<string, object?> ReadOne(Log log, long seq)
    {
        var i = seq - log.Base;
        var seg = (int)(i / log.PerSegment);
        var at = (int)(i % log.PerSegment) * log.StrideWords;
        var span = new ReadOnlySpan<uint>((void*)log.Segments[seg], log.PerSegment * log.StrideWords);
        return log.Definition.Schema.ReadRecord(span, at);
    }

    /// <summary>Advances the two-step retention window, freeing fully expired unmanaged segments.</summary>
    public void EndStep()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var log in _logs.Values)
        {
            log.First = log.Mark;
            log.Mark = log.End;
            while (log.Segments.Count > 0 && log.Base + log.PerSegment <= log.First)
            {
                NativeMemory.AlignedFree((void*)log.Segments[0]);
                log.Segments.RemoveAt(0);
                log.Base += log.PerSegment;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var log in _logs.Values)
        {
            foreach (var seg in log.Segments)
            {
                NativeMemory.AlignedFree((void*)seg);
            }
            log.Segments.Clear();
        }
    }
}

/// <summary>Per-System reader cursor over a <see cref="MessageStore"/>; advances only when enumerated.</summary>
public sealed class MessageReader
{
    private readonly MessageStore _store;
    private readonly MessageDefinition _message;
    private long _cursor;
    private long _from;
    private long _to;

    public MessageReader(MessageStore store, MessageDefinition message)
    {
        _store = store;
        _message = message;
        _cursor = store.Live(message).First;
    }

    public bool WasIterated { get; private set; }
    public (long From, long To) Window => (_from, _to);

    public void BeginWindow()
    {
        var (first, end) = _store.Live(_message);
        _from = Math.Max(_cursor, first);
        _to = end;
        WasIterated = false;
    }

    public void ResumeWindow(long from, long to)
    {
        _from = from;
        _to = to;
        WasIterated = false;
    }

    public void MarkIteratedElsewhere() => _cursor = _to;

    public IEnumerable<Dictionary<string, object?>> Read()
    {
        WasIterated = true;
        _cursor = _to;
        return _store.Read(_message, _from, _to);
    }
}

/// <summary>Writer passed to Systems to emit buffered Messages deterministically.</summary>
public sealed class MessageWriter(Action<MessageDefinition, IReadOnlyDictionary<string, object?>?> sink, MessageDefinition message)
{
    public void Write(IReadOnlyDictionary<string, object?>? value = null) => sink(message, value);

    public void Write(params (string Name, object? Value)[] fields)
    {
        var map = new Dictionary<string, object?>(fields.Length, StringComparer.Ordinal);
        foreach (var (k, v) in fields) map[k] = v;
        sink(message, map);
    }
}
