using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Icicle.Core;

/// <summary>Definition of a POD buffered Message passed between Systems.</summary>
public class MessageDefinition : IDefinedEntry
{
    public static RegistryKind<MessageDefinition> Kind { get; } = new(
        "icicle.message",
        [Verb.Add]);

    private protected MessageDefinition(string id, ComponentSchema schema, bool local = false)
    {
        Id = id;
        Schema = schema;
        IsLocal = local;
    }

    public string Id { get; }
    public ComponentSchema Schema { get; }

    /// <summary>Whether it changes nothing for the other players of a game, as what is only heard.</summary>
    internal bool IsLocal { get; }

    /// <summary>The Component whose gain or loss a Lifecycle Message tells; null for a Message that Plugins register.</summary>
    internal ComponentDefinition? Tracks { get; private init; }

    internal static MessageDefinition Lifecycle(string verb, ComponentDefinition component, ComponentSchema schema) =>
        new($"{verb}({component.Id})", schema) { Tracks = component };

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app) => app.Add(Kind, this);

    public static MessageDefinition Define(string id, ComponentSchema schema) => new(id, schema);

    /// <summary>A Message read as a <typeparamref name="T"/>. Without <paramref name="readRow"/> and <paramref name="writeRow"/> its fields have to lie as the schema's do.</summary>
    /// <param name="local">Whether it is only heard or seen, so that in a game for several players one of them alone may be told.</param>
    public static MessageDefinition<T> Define<T>(string id, ComponentSchema schema, ReadRow<T>? readRow = null, WriteRow<T>? writeRow = null, bool local = false) where T : unmanaged =>
        new(id, schema, readRow, writeRow, local);

    /// <summary>The words of a Message with these fields; throws when it cannot be sent.</summary>
    internal uint[] WordsOf(IReadOnlyDictionary<string, object?>? values)
    {
        var words = new uint[Schema.StrideWords];
        Schema.ClearRecord(words);
        Schema.WriteRecord(words, 0, values);
        Refuse(words);
        return words;
    }

    /// <summary>Throws for a Message that whoever reads it could do nothing with, while the one who sends it can still be told.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Refuse(Span<uint> words)
    {
        if (Schema.CanBeRefused) RefuseWords(words);
    }

    private void RefuseWords(Span<uint> words)
    {
        Schema.RefuseTemporary(words, Id);
        if ((Schema.MissingAsset(words) is { } field ? $"it needs a \"{field}\"" : Schema.OutOfBounds(words)) is { } problem)
            throw new ArgumentException($"\"{Id}\" was not sent: {problem}.");
    }

    public override string ToString() => Id;
}

/// <summary>Strongly-typed unmanaged POD <see cref="MessageDefinition"/>.</summary>
public sealed class MessageDefinition<T> : MessageDefinition where T : unmanaged
{
    internal MessageDefinition(string id, ComponentSchema schema, ReadRow<T>? readRow, WriteRow<T>? writeRow, bool local) : base(id, schema, local)
    {
        Codec = new(schema, readRow, writeRow);
        IsDirect = readRow is null && writeRow is null && schema.FullMask is null && Unsafe.SizeOf<T>() == schema.StrideWords * 4;
    }

    internal RowCodec<T> Codec { get; }

    /// <summary>Whether the words of a Message are a <typeparamref name="T"/> as they stand.</summary>
    internal bool IsDirect { get; }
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
                $"Component \"{component.Id}\" is not tracked, so it has no Lifecycle Messages: declare it with Track = true.");
        }
        return Cache.GetValue(component, static c => new Pair(
            MessageDefinition.Lifecycle("added", c, EntitySchema),
            MessageDefinition.Lifecycle("removed", c, EntitySchema)));
    }

    public static MessageDefinition Added(ComponentDefinition component) => PairOf(component).Added;

    public static MessageDefinition Removed(ComponentDefinition component) => PairOf(component).Removed;
}

/// <summary>Zero-allocation contiguous segment enumerable for strongly-typed POD <see cref="MessageStore"/> reads.</summary>
public unsafe ref struct TypedMessageEnumerable<T> where T : unmanaged
{
    private readonly ReadOnlySpan<nint> _segments;
    private readonly RowCodec<T> _codec;
    private readonly int _perSegment;
    private readonly int _strideWords;
    private readonly bool _isDirect;
    private int _nextSegIdx;
    private int _initialSlot;
    private long _remaining;
    private ReadOnlySpan<T> _typedSpan;
    private ReadOnlySpan<uint> _wordSpan;
    private int _slotIndex;
    private int _segEnd;
    private T _current;

    internal TypedMessageEnumerable(
        ReadOnlySpan<nint> segments,
        RowCodec<T> codec,
        int perSegment,
        int strideWords,
        long startOffset,
        long count,
        bool isDirect)
    {
        _segments = segments;
        _codec = codec;
        _perSegment = perSegment;
        _strideWords = strideWords;
        _isDirect = isDirect;
        _nextSegIdx = count > 0 ? (int)(startOffset / perSegment) : 0;
        _initialSlot = count > 0 ? (int)(startOffset % perSegment) : 0;
        _remaining = count;
        _typedSpan = default;
        _wordSpan = default;
        _slotIndex = 0;
        _segEnd = 0;
        _current = default;
    }

    public readonly T Current => _current;

    public readonly TypedMessageEnumerable<T> GetEnumerator() => this;

    public readonly T[] ToArray()
    {
        var all = new T[_remaining];
        var at = 0;
        foreach (var message in this) all[at++] = message;
        return all;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        if (_slotIndex < _segEnd)
        {
            _current = _isDirect
                ? _typedSpan[_slotIndex++]
                : _codec.Read(_wordSpan, _slotIndex++ * _strideWords);
            return true;
        }
        return MoveNextSegment();
    }

    private bool MoveNextSegment()
    {
        if (_remaining <= 0) return false;
        var segPtr = (void*)_segments[_nextSegIdx++];
        var startSlot = _initialSlot;
        _initialSlot = 0;
        var avail = _perSegment - startSlot;
        var take = _remaining < avail ? (int)_remaining : avail;
        _remaining -= take;
        var words = new ReadOnlySpan<uint>(segPtr, _perSegment * _strideWords);
        if (_isDirect)
            _typedSpan = MemoryMarshal.Cast<uint, T>(words);
        else
            _wordSpan = words;
        _slotIndex = startSlot;
        _segEnd = startSlot + take;
        _current = _isDirect
            ? _typedSpan[_slotIndex++]
            : _codec.Read(_wordSpan, _slotIndex++ * _strideWords);
        return true;
    }
}

/// <summary>Zero-allocation contiguous segment enumerable for <see cref="Entity"/> lifecycle messages.</summary>
public unsafe ref struct EntityMessageEnumerable
{
    private readonly ReadOnlySpan<nint> _segments;
    private readonly int _perSegment;
    private readonly int _strideWords;
    private int _nextSegIdx;
    private int _initialSlot;
    private long _remaining;
    private ReadOnlySpan<uint> _wordSpan;
    private int _slotIndex;
    private int _segEnd;
    private Entity _current;

    internal EntityMessageEnumerable(
        ReadOnlySpan<nint> segments,
        int perSegment,
        int strideWords,
        long startOffset,
        long count)
    {
        _segments = segments;
        _perSegment = perSegment;
        _strideWords = strideWords;
        _nextSegIdx = count > 0 ? (int)(startOffset / perSegment) : 0;
        _initialSlot = count > 0 ? (int)(startOffset % perSegment) : 0;
        _remaining = count;
        _wordSpan = default;
        _slotIndex = 0;
        _segEnd = 0;
        _current = default;
    }

    public readonly Entity Current => _current;

    public readonly EntityMessageEnumerable GetEnumerator() => this;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        if (_slotIndex < _segEnd)
        {
            var w = _slotIndex++ * _strideWords;
            _current = new Entity(_wordSpan[w] | ((ulong)_wordSpan[w + 1] << 32));
            return true;
        }
        return MoveNextSegment();
    }

    private bool MoveNextSegment()
    {
        if (_remaining <= 0) return false;
        var segPtr = (void*)_segments[_nextSegIdx++];
        var startSlot = _initialSlot;
        _initialSlot = 0;
        var avail = _perSegment - startSlot;
        var take = _remaining < avail ? (int)_remaining : avail;
        _remaining -= take;
        _wordSpan = new ReadOnlySpan<uint>(segPtr, _perSegment * _strideWords);
        _slotIndex = startSlot;
        _segEnd = startSlot + take;
        var w = _slotIndex++ * _strideWords;
        _current = new Entity(_wordSpan[w] | ((ulong)_wordSpan[w + 1] << 32));
        return true;
    }
}

/// <summary>
/// Two-step-lifetime segmented POD Message store backed by 16-byte aligned unmanaged memory.
/// Retains values from the current and previous Step; <see cref="EndStep"/> retires expired segments.
/// </summary>
public sealed unsafe class MessageStore : IDisposable
{
    private const int SegmentBytes = 1 << 14; // 16 KiB
    private const int MaxPooledSegmentsPerLog = 32; // 512 KiB cap per active log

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
        public int Head { get; set; }
        public Stack<nint> Pool { get; } = new();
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

    private static Span<uint> EnsureSlot(Log log, out int wordOffset, bool clearSlot = true)
    {
        var idx = log.End - log.Base;
        var segIdx = log.Head + (int)(idx / log.PerSegment);
        while (segIdx >= log.Segments.Count)
        {
            var seg = log.Pool.Count > 0
                ? log.Pool.Pop()
                : (nint)NativeMemory.AlignedAlloc(log.ByteLength, 16);
            log.Segments.Add(seg);
        }
        var slotInSeg = (int)(idx % log.PerSegment);
        wordOffset = slotInSeg * log.StrideWords;
        var span = new Span<uint>((void*)log.Segments[segIdx], log.PerSegment * log.StrideWords);
        if (clearSlot) span.Slice(wordOffset, log.StrideWords).Clear();
        return span;
    }

    public void Write(MessageDefinition m, IReadOnlyDictionary<string, object?>? value = null) => WriteWords(m, m.WordsOf(value));

    public void Write<T>(MessageDefinition<T> m, in T value) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        var span = EnsureSlot(log, out var at, clearSlot: false);
        var words = span.Slice(at, log.StrideWords);
        if (m.IsDirect) MemoryMarshal.Write(MemoryMarshal.AsBytes(words), in value);
        else
        {
            words.Clear();
            m.Codec.Write(words, 0, in value);
        }
        m.Refuse(words);
        log.End++;
    }

    /// <summary>Writes a Message already in the words of its schema.</summary>
    internal void WriteWords(MessageDefinition m, ReadOnlySpan<uint> words)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        words.CopyTo(EnsureSlot(log, out var at, clearSlot: true)[at..]);
        log.End++;
    }

    internal void WriteEntity(MessageDefinition m, Entity entity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        var span = EnsureSlot(log, out var at, clearSlot: log.StrideWords != 2);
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

    public TypedMessageEnumerable<T> Read<T>(MessageDefinition<T> m, long from, long to) where T : unmanaged =>
        ReadTyped<T>(m, from, to);

    internal TypedMessageEnumerable<T> ReadTyped<T>(MessageDefinition m, long from, long to) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        var typed = m as MessageDefinition<T>;
        if (typed is null && Unsafe.SizeOf<T>() != m.Schema.Size)
        {
            throw new InvalidOperationException(
                $"Size of {typeof(T).Name} ({Unsafe.SizeOf<T>()}B) does not match message \"{m.Id}\" schema size ({m.Schema.Size}B).");
        }
        var clampedFrom = Math.Max(from, log.First);
        var clampedTo = Math.Min(to, log.End);
        var count = Math.Max(0L, clampedTo - clampedFrom);
        var segs = count > 0 ? CollectionsMarshal.AsSpan(log.Segments)[log.Head..] : ReadOnlySpan<nint>.Empty;
        return new TypedMessageEnumerable<T>(segs, typed?.Codec ?? new(m.Schema, null, null), log.PerSegment, log.StrideWords, clampedFrom - log.Base, count, IsDirect<T>(m, typed));
    }

    private static bool IsDirect<T>(MessageDefinition m, MessageDefinition<T>? typed) where T : unmanaged =>
        typed?.IsDirect ?? (m.Schema.FullMask is null && Unsafe.SizeOf<T>() == Math.Max(1, m.Schema.StrideWords) * 4);

    /// <summary>The first <paramref name="count"/> Messages of one piece of memory.</summary>
    internal static TypedMessageEnumerable<T> Typed<T>(MessageDefinition m, ReadOnlySpan<nint> piece, int count) where T : unmanaged
    {
        var typed = m as MessageDefinition<T>;
        return new(piece, typed?.Codec ?? new(m.Schema, null, null), count, Math.Max(1, m.Schema.StrideWords), 0, count, IsDirect(m, typed));
    }

    internal EntityMessageEnumerable ReadEntities(MessageDefinition m, long from, long to)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        if (m.Schema.Fields.Count == 0 || !m.Schema.Fields[0].Field.IsEntity || m.Schema.Fields[0].Field.Mask is not null)
        {
            throw new InvalidOperationException(
                $"Message \"{m.Id}\" cannot be read as Entities via ReadEntities().");
        }
        var clampedFrom = Math.Max(from, log.First);
        var clampedTo = Math.Min(to, log.End);
        var count = Math.Max(0L, clampedTo - clampedFrom);
        var segs = count > 0 ? CollectionsMarshal.AsSpan(log.Segments)[log.Head..] : ReadOnlySpan<nint>.Empty;
        return new EntityMessageEnumerable(segs, log.PerSegment, log.StrideWords, clampedFrom - log.Base, count);
    }

    /// <summary>The words of one Message that can still be read.</summary>
    internal ReadOnlySpan<uint> WordsAt(MessageDefinition m, long seq)
    {
        var log = LogOf(m);
        var (segment, slot) = Math.DivRem(seq - log.Base, log.PerSegment);
        return new((uint*)log.Segments[log.Head + (int)segment] + slot * log.StrideWords, log.StrideWords);
    }

    internal long Count(MessageDefinition m, long from, long to)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var log = LogOf(m);
        var clampedFrom = Math.Max(from, log.First);
        var clampedTo = Math.Min(to, log.End);
        return Math.Max(0L, clampedTo - clampedFrom);
    }

    private static Dictionary<string, object?> ReadOne(Log log, long seq)
    {
        var i = seq - log.Base;
        var seg = log.Head + (int)(i / log.PerSegment);
        var at = (int)(i % log.PerSegment) * log.StrideWords;
        var span = new ReadOnlySpan<uint>((void*)log.Segments[seg], log.PerSegment * log.StrideWords);
        return log.Definition.Schema.ReadRecord(span, at);
    }

    /// <summary>Advances the two-step retention window, pooling or freeing fully expired unmanaged segments.</summary>
    public void EndStep()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var log in _logs.Values)
        {
            log.First = log.Mark;
            log.Mark = log.End;
            while (log.Head < log.Segments.Count && log.Base + log.PerSegment <= log.First)
            {
                var seg = log.Segments[log.Head];
                log.Segments[log.Head] = 0;
                log.Head++;
                log.Base += log.PerSegment;
                if (log.Pool.Count < MaxPooledSegmentsPerLog)
                    log.Pool.Push(seg);
                else
                    NativeMemory.AlignedFree((void*)seg);
            }
            if (log.Head == log.Segments.Count)
            {
                log.Segments.Clear();
                log.Head = 0;
            }
            else if (log.Head >= 32 && log.Head * 2 >= log.Segments.Count)
            {
                log.Segments.RemoveRange(0, log.Head);
                log.Head = 0;
            }
        }
    }

    /// <summary>How many Messages of all kinds have been sent since the start.</summary>
    internal long Sent => _logs.Values.Sum(static log => log.End);

    /// <summary>The Messages of one kind that can still be read, and their numbers.</summary>
    internal sealed record LogImage(long First, long Mark, long End, uint[] Words);

    /// <summary>A copy of the Messages that can still be read, for <see cref="Put"/>.</summary>
    internal LogImage[] Capture()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var images = new LogImage[_logs.Count];
        var at = 0;
        foreach (var log in _logs.Values)
        {
            var words = log.End == log.First ? [] : new uint[(log.End - log.First) * log.StrideWords];
            for (long seq = log.First, written = 0; seq < log.End;)
            {
                var (segment, slot) = Math.DivRem(seq - log.Base, log.PerSegment);
                var count = Math.Min(log.PerSegment - slot, log.End - seq);
                new ReadOnlySpan<uint>((uint*)log.Segments[log.Head + (int)segment] + slot * log.StrideWords, (int)count * log.StrideWords)
                    .CopyTo(words.AsSpan((int)written));
                seq += count;
                written += count * log.StrideWords;
            }
            images[at++] = new(log.First, log.Mark, log.End, words);
        }
        return images;
    }

    /// <summary>Puts copied Messages in the place of those there are now.</summary>
    internal void Put(LogImage[] images)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var at = 0;
        foreach (var log in _logs.Values)
        {
            var image = images[at++];
            for (; log.Head < log.Segments.Count; log.Head++) log.Pool.Push(log.Segments[log.Head]);
            log.Segments.Clear();
            log.Head = 0;
            (log.Base, log.First, log.Mark, log.End) = (image.First, image.First, image.Mark, image.First);
            for (; log.End < image.End; log.End++)
                image.Words.AsSpan((int)(log.End - image.First) * log.StrideWords, log.StrideWords).CopyTo(EnsureSlot(log, out var word, clearSlot: false)[word..]);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var log in _logs.Values)
        {
            for (var i = log.Head; i < log.Segments.Count; i++)
            {
                if (log.Segments[i] != 0) NativeMemory.AlignedFree((void*)log.Segments[i]);
            }
            log.Segments.Clear();
            log.Head = 0;
            while (log.Pool.Count > 0)
            {
                NativeMemory.AlignedFree((void*)log.Pool.Pop());
            }
        }
    }
}

/// <summary>Per-System reader cursor over a <see cref="MessageStore"/>; advances only when enumerated.</summary>
public sealed unsafe class MessageReader
{
    private readonly MessageStore _store;
    private readonly MessageDefinition _message;
    private long _cursor;
    private long _from;
    private long _to;
    private List<uint>? _late;
    // Where the enumerators find the late ones and those of the window in one piece.
    private uint[] _all = [];
    private readonly nint[] _segment = new nint[1];

    public MessageReader(MessageStore store, MessageDefinition message)
    {
        _store = store;
        _message = message;
        _cursor = store.Live(message).First;
    }

    /// <summary>The number of the first Message it has not read.</summary>
    internal long Cursor { get => _cursor; set => _cursor = value; }

    internal MessageDefinition Message => _message;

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

    public void MarkIteratedElsewhere() => (WasIterated, _cursor) = (true, _to);

    /// <summary>Adds a Message that came while its System did not run, because a Step was made again. It is read before those of the window.</summary>
    internal void AddLate(ReadOnlySpan<uint> words) => (_late ??= []).AddRange(words);

    /// <summary>Leaves none in the window.</summary>
    internal void SkipWindow() => _from = _cursor = _to;

    internal void ForgetLate() => _late?.Clear();

    /// <summary>For a reader of the same System on another thread.</summary>
    internal void ShareLate(MessageReader other) => _late = other._late;

    /// <summary>Where to read when there are late ones: all of them, and then the window.</summary>
    private ReadOnlySpan<nint> WithLate(out int count)
    {
        var stride = Stride;
        count = _late!.Count / stride + (int)(_to - _from);
        if (_all.Length < count * stride) _all = GC.AllocateUninitializedArray<uint>(Math.Max(64, 2 * count * stride), pinned: true);
        _late.CopyTo(_all);
        for (var (seq, at) = (_from, _late.Count); seq < _to; seq++, at += stride) _store.WordsAt(_message, seq).CopyTo(_all.AsSpan(at));
        _segment[0] = (nint)System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(_all, 0);
        return _segment;
    }

    private void Iterate() => (WasIterated, _cursor) = (true, _to);

    /// <summary>A Message without fields has a word too.</summary>
    private int Stride => Math.Max(1, _message.Schema.StrideWords);

    public IEnumerable<Dictionary<string, object?>> Read()
    {
        Iterate();
        var window = _store.Read(_message, _from, _to);
        if (_late is not { Count: > 0 } late) return window;
        var (words, stride) = (late.ToArray(), Stride);
        return Enumerable.Range(0, words.Length / stride).Select(i => _message.Schema.ReadRecord(words, i * stride)).Concat(window);
    }

    public TypedMessageEnumerable<T> Read<T>() where T : unmanaged
    {
        if (_message.GetType() != typeof(MessageDefinition) && _message is not MessageDefinition<T>)
        {
            throw new InvalidOperationException(
                $"Message \"{_message.Id}\" is typed and cannot be read as {typeof(T).Name}.");
        }
        var result = _late is { Count: > 0 } ? MessageStore.Typed<T>(_message, WithLate(out var count), count) : _store.ReadTyped<T>(_message, _from, _to);
        Iterate();
        return result;
    }

    public EntityMessageEnumerable ReadEntities()
    {
        var result = _late is { Count: > 0 } ? new EntityMessageEnumerable(WithLate(out var count), count, _message.Schema.StrideWords, 0, count) : _store.ReadEntities(_message, _from, _to);
        Iterate();
        return result;
    }

    public long DrainCount()
    {
        var count = _store.Count(_message, _from, _to) + (_late?.Count ?? 0) / Stride;
        Iterate();
        return count;
    }
}

/// <summary>Writer passed to Systems to emit buffered Messages deterministically. Each Message reaches the sink in the words of its schema.</summary>
public sealed class MessageWriter(Action<MessageDefinition, uint[]> sink, MessageDefinition message)
{
    public void Write(IReadOnlyDictionary<string, object?>? value = null) => sink(message, message.WordsOf(value));

    public void Write(params (string Name, object? Value)[] fields)
    {
        var map = new Dictionary<string, object?>(fields.Length, StringComparer.Ordinal);
        foreach (var (k, v) in fields) map[k] = v;
        Write(map);
    }

    public void Write<T>(MessageDefinition<T> typed, in T value) where T : unmanaged
    {
        var words = new uint[typed.Schema.StrideWords];
        typed.Codec.Write(words, 0, in value);
        typed.Refuse(words);
        sink(typed, words);
    }
}
