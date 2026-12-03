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

    /// <summary>Compares UTF-8 bytes with ASCII letters folded to upper case (non-ASCII is not folded).</summary>
    public static int AsciiFoldCompare(string? left, string? right)
    {
        byte[] a = Encoding.UTF8.GetBytes(left ?? "");
        byte[] b = Encoding.UTF8.GetBytes(right ?? "");
        static int Fold(byte value) => value is >= (byte)'a' and <= (byte)'z' ? value - 32 : value;
        int length = Math.Min(a.Length, b.Length);
        for (int i = 0; i < length; i++)
        {
            int difference = Fold(a[i]) - Fold(b[i]);
            if (difference != 0)
            {
                return difference;
            }
        }
        return a.Length.CompareTo(b.Length);
    }

    /// <summary>Formats a time as RFC 3339 UTC with whole seconds.</summary>
    public static string FormatTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Uses CRLF line endings on Windows, LF elsewhere.</summary>
    public static string PlatformNewlines(string value) =>
        OperatingSystem.IsWindows() ? value.Replace("\n", "\r\n") : value;
}
