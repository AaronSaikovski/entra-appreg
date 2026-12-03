using System.Globalization;
using System.Text;

/// <summary>Small text helpers that match the Rust version's formatting.</summary>
static class TextUtil
{
    /// <summary>Lower-cases ASCII letters only, so "LİST" does not match "list".</summary>
    public static string AsciiLower(string value)
    {
        char[] chars = value.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (chars[i] is >= 'A' and <= 'Z')
            {
                chars[i] = (char)(chars[i] + 32);
            }
        }
        return new string(chars);
    }

    /// <summary>Quotes and escapes a string the way Rust's {:?} does.</summary>
    public static string DebugQuote(string value)
    {
        var output = new StringBuilder(value.Length + 2).Append('"');
        foreach (Rune rune in value.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\n': output.Append("\\n"); break;
                case '\r': output.Append("\\r"); break;
                case '\t': output.Append("\\t"); break;
                case 0: output.Append("\\0"); break;
                default:
                    if (Rune.IsControl(rune))
                    {
                        output.Append($"\\u{{{rune.Value:x}}}");
                    }
                    else
                    {
                        output.Append(rune.ToString());
                    }
                    break;
            }
        }
        return output.Append('"').ToString();
    }

    /// <summary>
    /// Orders strings as their UTF-8 bytes would sort with ASCII letters folded to upper case
    /// (non-ASCII is not folded). UTF-8 byte order equals code-point order, so this walks runes
    /// instead of allocating byte arrays on every comparison.
    /// </summary>
    public static int AsciiFoldCompare(string? left, string? right)
    {
        StringRuneEnumerator a = (left ?? "").EnumerateRunes();
        StringRuneEnumerator b = (right ?? "").EnumerateRunes();
        while (true)
        {
            bool hasA = a.MoveNext();
            bool hasB = b.MoveNext();
            if (!hasA || !hasB)
            {
                return hasA ? 1 : hasB ? -1 : 0;
            }
            int difference = Fold(a.Current.Value) - Fold(b.Current.Value);
            if (difference != 0)
            {
                return difference;
            }
        }

        static int Fold(int value) => value is >= 'a' and <= 'z' ? value - 32 : value;
    }

    /// <summary>Formats a time as RFC 3339 UTC with whole seconds.</summary>
    public static string FormatTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Uses CRLF line endings on Windows, LF elsewhere.</summary>
    public static string PlatformNewlines(string value) =>
        OperatingSystem.IsWindows() ? value.Replace("\n", "\r\n") : value;
}
