using System.Collections.Immutable;
using Icicle.UI;

namespace Icicle.Editor.Commands;

/// <summary>A command formatted for Command Palette ranking.</summary>
public sealed record PaletteEntry(string Id, string Label, string English);

/// <summary>A ranked command entry with matched character indices in <see cref="PaletteEntry.Label"/>.</summary>
public sealed record RankedCommand(string Id, ImmutableArray<int> Positions);

/// <summary>Command Palette ranking output: recently used header group (for empty query) and remaining commands.</summary>
public sealed record PaletteRankResult(
    ImmutableArray<RankedCommand> Recent,
    ImmutableArray<RankedCommand> Rest);

/// <summary>Ranks Editor commands for the Command Palette using <see cref="FuzzyMatch"/> and recency bonuses.</summary>
public static class CommandPaletteRanker
{
    public const int RecentShown = 8;
    public const int RecentBonus = 6;
    private static readonly double[] FieldPenalty = [0.0, 1.0, 3.0];

    public static PaletteRankResult Rank(
        string query,
        IReadOnlyList<PaletteEntry> entries,
        IReadOnlyList<string> recent)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(recent);

        if (string.IsNullOrWhiteSpace(query))
        {
            var known = new HashSet<string>(entries.Count, StringComparer.Ordinal);
            foreach (var entry in entries) known.Add(entry.Id);

            var first = new List<string>(RecentShown);
            var firstSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in recent)
            {
                if (first.Count >= RecentShown) break;
                if (known.Contains(id) && firstSet.Add(id))
                    first.Add(id);
            }

            var remaining = entries
                .Where(e => !firstSet.Contains(e.Id))
                .OrderBy(static e => e.Label, StringComparer.CurrentCulture)
                .Select(static e => new RankedCommand(e.Id, []))
                .ToImmutableArray();

            var recentRanked = first
                .Select(static id => new RankedCommand(id, []))
                .ToImmutableArray();

            return new PaletteRankResult(recentRanked, remaining);
        }

        var scored = new List<(PaletteEntry Entry, double Score, ImmutableArray<int> Positions)>();
        for (var eIdx = 0; eIdx < entries.Count; eIdx++)
        {
            var entry = entries[eIdx];
            var own = FuzzyMatch.Match(query, entry.Label);
            var en = FuzzyMatch.Match(query, entry.English);
            var idMatch = FuzzyMatch.Match(query, entry.Id);

            var best = double.NegativeInfinity;
            if (own is not null) best = Math.Max(best, own.Score - FieldPenalty[0]);
            if (en is not null) best = Math.Max(best, en.Score - FieldPenalty[1]);
            if (idMatch is not null) best = Math.Max(best, idMatch.Score - FieldPenalty[2]);
            if (double.IsNegativeInfinity(best)) continue;

            var recentIndex = IndexOf(recent, entry.Id);
            var bonus = recentIndex >= 0 && recentIndex < RecentBonus ? RecentBonus - recentIndex : 0.0;
            scored.Add((entry, best + bonus, own?.Positions ?? []));
        }

        scored.Sort(static (a, b) =>
        {
            var scoreCmp = b.Score.CompareTo(a.Score);
            if (scoreCmp != 0) return scoreCmp;
            var lenCmp = a.Entry.Label.Length.CompareTo(b.Entry.Label.Length);
            if (lenCmp != 0) return lenCmp;
            return string.Compare(a.Entry.Label, b.Entry.Label, StringComparison.CurrentCulture);
        });

        var rest = ImmutableArray.CreateBuilder<RankedCommand>(scored.Count);
        foreach (var item in scored)
            rest.Add(new RankedCommand(item.Entry.Id, item.Positions));
        return new PaletteRankResult([], rest.MoveToImmutable());
    }

    private static int IndexOf(IReadOnlyList<string> list, string target)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], target, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }
}
