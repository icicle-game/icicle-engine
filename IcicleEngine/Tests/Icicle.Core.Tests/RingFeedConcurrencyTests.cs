using System.Collections.Concurrent;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class RingFeedConcurrencyTests
{
    private readonly record struct IntegrityEntry(long Sequence, long ChecksumA, long ChecksumB, string Tag)
    {
        public static IntegrityEntry Create(long seq) =>
            new(seq, seq * 31L + 7L, seq ^ 0x5A5A5A5A5A5A5A5AL, $"seq-{seq}");

        public bool IsConsistent =>
            ChecksumA == Sequence * 31L + 7L &&
            ChecksumB == (Sequence ^ 0x5A5A5A5A5A5A5A5AL) &&
            Tag == $"seq-{Sequence}";
    }

    [Fact]
    public async Task ConcurrentWritersAndReadersNeverObserveTornRecordsOrThrow()
    {
        const int Capacity = 64;
        const int Writers = 4;
        const int WritesPerWriter = 4_000;
        const int Readers = 4;

        var feed = new RingFeed<IntegrityEntry>(Capacity);
        var errors = new ConcurrentQueue<Exception>();
        var seqCounter = 0L;
        var writersDone = 0;

        var writerTasks = Enumerable.Range(0, Writers).Select(w => Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < WritesPerWriter; i++)
                {
                    if ((i & 7) == 0)
                    {
                        feed.PushGap();
                    }
                    else
                    {
                        var seq = Interlocked.Increment(ref seqCounter);
                        feed.Push(IntegrityEntry.Create(seq));
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
            finally
            {
                Interlocked.Increment(ref writersDone);
            }
        })).ToArray();

        var readerTasks = Enumerable.Range(0, Readers).Select(_ => Task.Run(() =>
        {
            try
            {
                long cursor = 0;
                long prevEnd = 0;
                while (Volatile.Read(ref writersDone) < Writers)
                {
                    var start = feed.Start;
                    var end = feed.End;
                    if (end < prevEnd)
                        throw new InvalidOperationException($"End went backward: {end} < {prevEnd}");
                    prevEnd = end;
                    if (start > end)
                        throw new InvalidOperationException($"Start exceeded End: {start} > {end}");

                    var latest = feed.Latest;
                    if (latest.HasValue && !latest.Value.IsConsistent)
                        throw new InvalidOperationException($"Torn Latest record: {latest.Value}");

                    var batch = feed.ReadSince(cursor, limit: 32);
                    if (batch.Records.Count > 32)
                        throw new InvalidOperationException($"ReadSince exceeded limit: {batch.Records.Count}");
                    for (var i = 0; i < batch.Records.Count; i++)
                    {
                        if (!batch.Records[i].IsConsistent)
                            throw new InvalidOperationException($"Torn ReadSince record: {batch.Records[i]}");
                    }
                    cursor = batch.Cursor;
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        })).ToArray();

        await Task.WhenAll(writerTasks.Concat(readerTasks));

        Assert.Empty(errors);
        Assert.Equal(Writers * WritesPerWriter, feed.End);
        Assert.Equal(Writers * WritesPerWriter - Capacity, feed.Start);

        var tail = feed.ReadSince(0);
        Assert.Equal(feed.End, tail.Cursor);
        Assert.True(tail.Records.Count > 0 && tail.Records.Count <= Capacity);
        Assert.All(tail.Records, r => Assert.True(r.IsConsistent));
    }
}
