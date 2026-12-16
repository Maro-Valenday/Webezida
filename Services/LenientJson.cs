using System.Text;

namespace Webezida.Services;

/// <summary>Fallback reader for model JSON that is ALMOST valid.
///
/// Strict <c>JsonDocument.Parse</c> stays the first choice everywhere; this only runs after it
/// failed. The single most common defect of a real LLM answer is an unescaped quote INSIDE a string
/// value — a quoted word in the middle of the body ("...оказались впечатляющими: "жидкостно" iPhone...").
/// Such a draft is otherwise perfect Russian article text, and throwing it away pushes the pipeline
/// into a repair request that free providers answer with 502, and finally into the English
/// extractive fallback. Reading it is strictly better than losing it.
///
/// Only the top level is read: string fields, arrays of strings, and nested objects are skipped.
/// Everything is bounded (a malformed answer cannot spin the scanner) and never throws.
/// </summary>
public static class LenientJson
{
    public sealed record Doc
    {
        public required IReadOnlyDictionary<string, string> Strings { get; init; }
        public required IReadOnlyDictionary<string, string[]> Arrays { get; init; }
    }

    private const int MaxDepth = 8;
    private const int MaxValues = 40;
    private const int MaxLen = 200_000;

    public static Doc? TryParse(string? json)
    {
        var s = (json ?? "");
        if (s.Length == 0 || s.Length > MaxLen) return null;
        var strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var arrays = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        int i = 0, values = 0;
        SkipWs(s, ref i);
        if (i >= s.Length || s[i] != '{') return null;
        i++; // consume '{'
        while (i < s.Length && values < MaxValues)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) break;
            if (s[i] == '}') break;
            if (s[i] == ',') { i++; continue; }
            if (s[i] != '"') { i++; continue; }
            if (!TryReadString(s, ref i, out var key, isKey: true)) break;
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != ':') continue;
            i++; // consume ':'
            SkipWs(s, ref i);
            if (i >= s.Length) break;
            if (s[i] == '"')
            {
                if (TryReadString(s, ref i, out var val)) { strings[key] = val; values++; }
            }
            else if (s[i] == '[')
            {
                if (TryReadStringArray(s, ref i, out var arr)) { arrays[key] = arr; values++; }
            }
            else
            {
                SkipValue(s, ref i);
            }
        }
        return strings.Count == 0 && arrays.Count == 0 ? null : new Doc { Strings = strings, Arrays = arrays };
    }

    public static string Get(Doc? doc, string name) =>
        doc != null && doc.Strings.TryGetValue(name, out var v) ? v : "";

    public static string[] Arr(Doc? doc, string name) =>
        doc != null && doc.Arrays.TryGetValue(name, out var v) ? v : [];

    private static void SkipWs(string s, ref int i)
    {
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
    }

    /// <summary>Reads a JSON string starting at the opening quote (i points AT the quote).
    /// A quote ends the value only when what follows it (spaces allowed) is a terminator for the
    /// context: <c>,</c> <c>}</c> <c>]</c> or a line break for a value, plus <c>:</c> for a key.
    /// Otherwise it is an unescaped quote inside the text and the scan continues. On return i points
    /// AT the terminator (not past it), so the caller sees the comma/colon that follows the string.</summary>
    private static bool TryReadString(string s, ref int i, out string value, bool isKey = false)
    {
        value = "";
        if (i >= s.Length || s[i] != '"') return false;
        i++;
        var sb = new StringBuilder();
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\')
            {
                i++;
                if (i >= s.Length) { sb.Append('\\'); break; }
                var e = s[i++];
                sb.Append(e switch
                {
                    'n' => "\n",
                    't' => "\t",
                    'r' => "\r",
                    'b' => "\b",
                    'f' => "\f",
                    '"' => "\"",
                    '\\' => "\\",
                    '/' => "/",
                    'u' when i + 3 < s.Length &&
                        ushort.TryParse(s.AsSpan(i, 4), System.Globalization.NumberStyles.HexNumber,
                            null, out var cp) => (char)cp,
                    _ => "\\" + e
                });
                if (e == 'u') i += 4;
                continue;
            }
            if (c == '"')
            {
                var j = i + 1;
                while (j < s.Length && (s[j] == ' ' || s[j] == '\t')) j++;
                if (j >= s.Length || s[j] == ',' || s[j] == '}' || s[j] == ']' || s[j] == '\r' || s[j] == '\n'
                    || (isKey && s[j] == ':'))
                {
                    i = j;
                    value = sb.ToString();
                    return true;
                }
                // unescaped quote inside the value: keep it as text and continue
                sb.Append(c);
                i++;
                continue;
            }
            sb.Append(c);
            i++;
        }
        value = sb.ToString();
        return value.Length > 0;
    }

    private static bool TryReadStringArray(string s, ref int i, out string[] values)
    {
        values = [];
        if (i >= s.Length || s[i] != '[') return false;
        i++;
        var list = new List<string>();
        while (i < s.Length && list.Count < 32)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) break;
            if (s[i] == ']') { i++; break; }
            if (s[i] == ',') { i++; continue; }
            if (s[i] == '"')
            {
                if (!TryReadString(s, ref i, out var v)) break;
                if (v.Trim() != "") list.Add(v.Trim());
                continue;
            }
            i++; // non-string element: skip
        }
        values = list.ToArray();
        return true;
    }

    /// <summary>Skips a number / bool / null / nested object or array, depth-limited.</summary>
    private static void SkipValue(string s, ref int i)
    {
        int depth = 0;
        while (i < s.Length && depth <= MaxDepth)
        {
            var c = s[i];
            if (c == '"') { if (!TryReadString(s, ref i, out _)) return; continue; }
            if (c is '{' or '[') { depth++; i++; continue; }
            if (c is '}' or ']')
            {
                depth--;
                i++;
                if (depth <= 0) return;
                continue;
            }
            if (depth == 0 && (c == ',' || c == '\n' || c == '\r')) return;
            i++;
        }
    }
}
