using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Icicle.Editor.I18n;

// Compiled into the catalog generator and the Editor.
internal static class MessagePlaceholders
{
    public const string Pattern = @"\{([A-Za-z0-9_]+)\}";

    public static string[] Names(MatchCollection matches)
    {
        if (matches.Count == 0) return Array.Empty<string>();
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match match in matches) names.Add(match.Groups[1].Value);
        var result = new string[names.Count];
        names.CopyTo(result);
        return result;
    }
}
