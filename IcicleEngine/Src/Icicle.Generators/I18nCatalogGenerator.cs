using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Icicle.Generators;

/// <summary>
/// Incremental source generator reading <c>en-US.json</c> from <c>AdditionalFiles</c>, checking sibling
/// <c>zh-CN.json</c> for missing keys or placeholder mismatches, and emitting strongly-typed
/// <c>Icicle.Editor.I18n.I18nKeys</c> constants and placeholder arity lookup.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class I18nCatalogGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor MissingTranslation = new(
        id: "ICICLE003",
        title: "Missing i18n translation key",
        messageFormat: "Translation catalog '{0}' is missing key '{1}' declared in en-US.json",
        category: "Icicle.Generators",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor PlaceholderMismatch = new(
        id: "ICICLE004",
        title: "Mismatched i18n placeholders",
        messageFormat: "Translation catalog '{0}' key '{1}' has placeholders [{2}], expected [{3}] from en-US.json",
        category: "Icicle.Generators",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidCatalogJson = new(
        id: "ICICLE005",
        title: "Invalid i18n catalog JSON",
        messageFormat: "Could not parse i18n catalog '{0}': {1}",
        category: "Icicle.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var catalogFiles = context.AdditionalTextsProvider
            .Where(static file =>
                EndsWithFileName(file.Path, "en-US.json") ||
                EndsWithFileName(file.Path, "zh-CN.json"))
            .Select(static (file, ct) => (file.Path, Text: file.GetText(ct)?.ToString() ?? string.Empty))
            .Collect();

        context.RegisterSourceOutput(catalogFiles, static (spc, files) => Execute(spc, files));
    }

    private static void Execute(SourceProductionContext spc, ImmutableArray<(string Path, string Text)> files)
    {
        (string Path, string Text)? enFile = null;
        var zhFiles = new List<(string Path, string Text)>();
        foreach (var file in files)
        {
            if (EndsWithFileName(file.Path, "en-US.json"))
                enFile ??= file;
            else if (EndsWithFileName(file.Path, "zh-CN.json"))
                zhFiles.Add(file);
        }

        if (enFile is null)
            return;

        if (!TryParseCatalog(enFile.Value.Text, out var enEntries, out var enError))
        {
            spc.ReportDiagnostic(Diagnostic.Create(InvalidCatalogJson, Location.None, FileNameOf(enFile.Value.Path), enError));
            return;
        }

        var enPlaceholders = new Dictionary<string, string[]>(enEntries.Count, StringComparer.Ordinal);
        foreach (var entry in enEntries)
            enPlaceholders[entry.Key] = ExtractPlaceholders(entry.Value);

        var enDir = DirectoryOf(enFile.Value.Path);
        foreach (var zh in zhFiles)
        {
            if (!string.Equals(DirectoryOf(zh.Path), enDir, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!TryParseCatalog(zh.Text, out var zhEntries, out var zhError))
            {
                spc.ReportDiagnostic(Diagnostic.Create(InvalidCatalogJson, Location.None, FileNameOf(zh.Path), zhError));
                continue;
            }

            var zhMap = new Dictionary<string, string>(zhEntries.Count, StringComparer.Ordinal);
            foreach (var entry in zhEntries)
                zhMap[entry.Key] = entry.Value;

            var zhName = FileNameOf(zh.Path);
            foreach (var entry in enEntries)
            {
                if (!zhMap.TryGetValue(entry.Key, out var zhVal))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(MissingTranslation, Location.None, zhName, entry.Key));
                    continue;
                }
                var expected = enPlaceholders[entry.Key];
                var actual = ExtractPlaceholders(zhVal);
                if (!SequenceEqual(expected, actual))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        PlaceholderMismatch,
                        Location.None,
                        zhName,
                        entry.Key,
                        string.Join(", ", actual),
                        string.Join(", ", expected)));
                }
            }
        }

        var source = EmitKeysClass(enEntries, enPlaceholders);
        spc.AddSource("I18nKeys.g.cs", SourceText.From(source, Encoding.UTF8));
    }

    private static string EmitKeysClass(
        List<(string Key, string Value)> entries,
        Dictionary<string, string[]> placeholders)
    {
        var sb = new StringBuilder(entries.Count * 64 + 512);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Icicle.Editor.I18n;");
        sb.AppendLine();
        sb.AppendLine("internal static partial class I18nKeys");
        sb.AppendLine("{");
        sb.Append("    public const int TotalCount = ").Append(entries.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(";");

        var usedNames = new HashSet<string>(StringComparer.Ordinal) { "TotalCount", "PlaceholderCount" };
        var idents = new List<(string Ident, string Key, int Arity)>(entries.Count);
        foreach (var (key, _) in entries)
        {
            var baseName = ToPascalIdentifier(key);
            var ident = baseName;
            for (var suffix = 2; !usedNames.Add(ident); suffix++)
                ident = baseName + "_" + suffix.ToString(CultureInfo.InvariantCulture);

            sb.Append("    public const string ").Append(ident).Append(" = \"").Append(EscapeCSharp(key)).AppendLine("\";");
            idents.Add((ident, key, placeholders[key].Length));
        }

        sb.AppendLine();
        sb.AppendLine("    public static int PlaceholderCount(string key) => key switch");
        sb.AppendLine("    {");
        foreach (var (ident, _, arity) in idents)
        {
            if (arity == 0) continue;
            sb.Append("        ").Append(ident).Append(" => ").Append(arity.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
        }
        sb.AppendLine("        _ => 0,");
        sb.AppendLine("    };");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string ToPascalIdentifier(string key)
    {
        var sb = new StringBuilder(key.Length);
        var upperNext = true;
        foreach (var ch in key)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
            {
                if (upperNext && ch >= 'a' && ch <= 'z')
                    sb.Append((char)(ch - 'a' + 'A'));
                else
                    sb.Append(ch);
                upperNext = false;
            }
            else
            {
                upperNext = true;
            }
        }
        if (sb.Length == 0 || (sb[0] >= '0' && sb[0] <= '9'))
            sb.Insert(0, '_');
        return sb.ToString();
    }

    private static string EscapeCSharp(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    private static string[] ExtractPlaceholders(string template)
    {
        HashSet<string>? set = null;
        for (var i = 0; i < template.Length; i++)
        {
            var ch = template[i];
            if (ch == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    i++;
                    continue;
                }
                var end = template.IndexOf('}', i + 1);
                if (end < 0) break;
                var nameEnd = i + 1;
                while (nameEnd < end && template[nameEnd] != ',' && template[nameEnd] != ':')
                    nameEnd++;
                if (nameEnd > i + 1)
                {
                    var name = template.Substring(i + 1, nameEnd - (i + 1));
                    (set ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
                }
                i = end;
            }
            else if (ch == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                i++;
            }
        }

        if (set is null || set.Count == 0)
            return Array.Empty<string>();

        var arr = new string[set.Count];
        set.CopyTo(arr);
        Array.Sort(arr, StringComparer.Ordinal);
        return arr;
    }

    private static bool SequenceEqual(string[] a, string[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool EndsWithFileName(string path, string fileName) =>
        string.Equals(FileNameOf(path), fileName, StringComparison.OrdinalIgnoreCase);

    private static string FileNameOf(string path)
    {
        var idx = path.LastIndexOfAny(new[] { '/', '\\' });
        return idx >= 0 ? path.Substring(idx + 1) : path;
    }

    private static string DirectoryOf(string path)
    {
        var idx = path.LastIndexOfAny(new[] { '/', '\\' });
        return idx >= 0 ? path.Substring(0, idx) : string.Empty;
    }

    private static bool TryParseCatalog(string json, out List<(string Key, string Value)> entries, out string error)
    {
        entries = new List<(string Key, string Value)>();
        var pos = 0;
        if (json.Length > 0 && json[0] == '\uFEFF')
            pos = 1;
        SkipWhitespace(json, ref pos);
        if (!ParseObject(json, ref pos, string.Empty, entries, out error))
            return false;
        SkipWhitespace(json, ref pos);
        if (pos != json.Length)
        {
            error = $"unexpected trailing character at index {pos}";
            return false;
        }
        return true;
    }

    private static bool ParseObject(
        string json,
        ref int pos,
        string prefix,
        List<(string Key, string Value)> entries,
        out string error)
    {
        if (pos >= json.Length || json[pos] != '{')
        {
            error = $"expected '{{' at index {pos}";
            return false;
        }
        pos++;
        SkipWhitespace(json, ref pos);
        if (pos < json.Length && json[pos] == '}')
        {
            pos++;
            error = string.Empty;
            return true;
        }

        while (true)
        {
            SkipWhitespace(json, ref pos);
            if (!ParseString(json, ref pos, out var key, out error))
                return false;
            SkipWhitespace(json, ref pos);
            if (pos >= json.Length || json[pos] != ':')
            {
                error = $"expected ':' after '{key}' at index {pos}";
                return false;
            }
            pos++;
            SkipWhitespace(json, ref pos);
            var fullKey = prefix.Length == 0 ? key : prefix + "." + key;
            if (pos < json.Length && json[pos] == '{')
            {
                if (!ParseObject(json, ref pos, fullKey, entries, out error))
                    return false;
            }
            else if (pos < json.Length && json[pos] == '"')
            {
                if (!ParseString(json, ref pos, out var value, out error))
                    return false;
                entries.Add((fullKey, value));
            }
            else
            {
                error = $"expected string or object value for '{fullKey}' at index {pos}";
                return false;
            }

            SkipWhitespace(json, ref pos);
            if (pos >= json.Length)
            {
                error = "unterminated JSON object";
                return false;
            }
            if (json[pos] == ',')
            {
                pos++;
                continue;
            }
            if (json[pos] == '}')
            {
                pos++;
                error = string.Empty;
                return true;
            }
            error = $"expected ',' or '}}' at index {pos}";
            return false;
        }
    }

    private static bool ParseString(string json, ref int pos, out string value, out string error)
    {
        value = string.Empty;
        if (pos >= json.Length || json[pos] != '"')
        {
            error = $"expected '\"' at index {pos}";
            return false;
        }
        pos++;
        var start = pos;
        StringBuilder? sb = null;
        while (pos < json.Length)
        {
            var ch = json[pos++];
            if (ch == '"')
            {
                value = sb is null ? json.Substring(start, pos - 1 - start) : sb.ToString();
                error = string.Empty;
                return true;
            }
            if (ch == '\\')
            {
                sb ??= new StringBuilder(json.Substring(start, pos - 1 - start));
                if (pos >= json.Length)
                {
                    error = "unterminated string escape";
                    return false;
                }
                var esc = json[pos++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (pos + 4 > json.Length ||
                            !ushort.TryParse(json.Substring(pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                        {
                            error = $"invalid unicode escape at index {pos}";
                            return false;
                        }
                        sb.Append((char)code);
                        pos += 4;
                        break;
                    default:
                        error = $"invalid escape '\\{esc}' at index {pos - 1}";
                        return false;
                }
            }
            else if (sb is not null)
            {
                sb.Append(ch);
            }
        }
        error = "unterminated JSON string";
        return false;
    }

    private static void SkipWhitespace(string json, ref int pos)
    {
        while (pos < json.Length && json[pos] is ' ' or '\t' or '\r' or '\n')
            pos++;
    }
}
