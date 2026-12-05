using System.Collections.Immutable;

namespace Icicle.UI;

/// <summary>Result of a fuzzy subsequence match: total score and ascending UTF-16 character indices.</summary>
public sealed record FuzzyMatch(double Score, ImmutableArray<int> Positions)
{
    private const double None = double.NegativeInfinity;

    /// <summary>
    /// Scores <paramref name="text"/> against <paramref name="query"/>. Every whitespace-separated
    /// query word must match as a case-insensitive subsequence in any order; word scores sum.
    /// Returns <see langword="null"/> when any word does not match.
    /// </summary>
    public static FuzzyMatch? Match(string query, string text)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(text);

        var score = 0.0;
        var positions = new HashSet<int>();
        foreach (var word in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var match = MatchWord(word, text);
            if (match is null)
            {
                return null;
            }
            score += match.Score;
            foreach (var p in match.Positions)
            {
                positions.Add(p);
            }
        }

        if (positions.Count == 0)
        {
            return new FuzzyMatch(score, []);
        }

        var sorted = positions.ToArray();
        Array.Sort(sorted);
        return new FuzzyMatch(score, ImmutableCollectionsMarshalHelper(sorted));
    }

    private static ImmutableArray<int> ImmutableCollectionsMarshalHelper(int[] array) =>
        System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(array);

    private static bool IsSeparator(char c) => c is ' ' or '.' or '-' or '_' or '/' or ':';

    private static bool IsLower(char c) => char.ToUpperInvariant(c) != c && char.ToLowerInvariant(c) == c;

    private static bool IsUpper(char c) => char.ToLowerInvariant(c) != c && char.ToUpperInvariant(c) == c;

    private static FuzzyMatch? MatchWord(string word, string text)
    {
        var n = word.Length;
        var m = text.Length;
        if (n > m)
        {
            return null;
        }

        double CharScore(int i, int j)
        {
            var c = text[j];
            var wordStart = j == 0 || IsSeparator(text[j - 1]) || (IsLower(text[j - 1]) && IsUpper(c));
            return 1.0 + (wordStart ? 8.0 : 0.0) + (j == 0 ? 4.0 : 0.0) + (word[i] == c ? 1.0 : 0.0);
        }

        var scores = new double[n][];
        var from = new int[n][];
        for (var i = 0; i < n; i++)
        {
            var row = new double[m];
            Array.Fill(row, None);
            var back = new int[m];
            Array.Fill(back, -1);
            var prev = i > 0 ? scores[i - 1] : null;
            var lowerWordChar = char.ToLowerInvariant(word[i]);

            // Best score among prev[0..j-4], each a gap of at least three (flat -3 penalty).
            var far = None;
            var farAt = -1;
            for (var j = i; j < m; j++)
            {
                if (prev is not null && j - 4 >= 0 && prev[j - 4] > far)
                {
                    far = prev[j - 4];
                    farAt = j - 4;
                }
                if (char.ToLowerInvariant(text[j]) != lowerWordChar)
                {
                    continue;
                }
                if (prev is null)
                {
                    row[j] = CharScore(i, j) - Math.Min(j, 5);
                    continue;
                }

                var best = far - 3.0;
                var at = farAt;
                if (j - 1 >= 0 && prev[j - 1] + 5.0 > best)
                {
                    best = prev[j - 1] + 5.0;
                    at = j - 1;
                }
                if (j - 2 >= 0 && prev[j - 2] - 1.0 > best)
                {
                    best = prev[j - 2] - 1.0;
                    at = j - 2;
                }
                if (j - 3 >= 0 && prev[j - 3] - 2.0 > best)
                {
                    best = prev[j - 3] - 2.0;
                    at = j - 3;
                }
                if (double.IsNegativeInfinity(best))
                {
                    continue;
                }
                row[j] = best + CharScore(i, j);
                back[j] = at;
            }
            scores[i] = row;
            from[i] = back;
        }

        var last = scores[n - 1];
        var end = -1;
        for (var j = 0; j < m; j++)
        {
            if (!double.IsNegativeInfinity(last[j]) && (end < 0 || last[j] > last[end]))
            {
                end = j;
            }
        }
        if (end < 0)
        {
            return null;
        }

        var pos = new int[n];
        for (int i = n - 1, j = end; i >= 0; j = from[i][j], i--)
        {
            pos[i] = j;
        }
        return new FuzzyMatch(last[end], ImmutableCollectionsMarshalHelper(pos));
    }
}
