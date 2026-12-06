using System.Text;

namespace Narrator.Core.TextProcessing;

public static class UnicodeSanitizer
{
    public static bool ContainsInvalidXmlCharacters(string input)
    {
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= input.Length || !char.IsLowSurrogate(input[i + 1]))
                {
                    return true;
                }

                i++;
                continue;
            }

            if (char.IsLowSurrogate(c) || !IsValidXml10BmpChar(c))
            {
                return true;
            }
        }

        return false;
    }

    public static string SanitizeForXml10(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(input[i + 1]);
                    i++;
                }

                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            if (IsValidXml10BmpChar(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    public static string StripInvisibleFormatCharacters(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        bool hasInvisible = false;
        for (int i = 0; i < input.Length; i++)
        {
            if (IsInvisibleFormatChar(input[i]))
            {
                hasInvisible = true;
                break;
            }
        }

        if (!hasInvisible)
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (!IsInvisibleFormatChar(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool IsInvisibleFormatChar(char c)
    {
        return c == '\u00AD' // Soft hyphen
            || c == '\u200B' // Zero-width space
            || c == '\u2060' // Word joiner
            || c == '\uFEFF'; // Zero-width no-break space / BOM
    }

    private static bool IsValidXml10BmpChar(char c)
    {
        return c == '\t'
            || c == '\n'
            || c == '\r'
            || (c >= 0x20 && c <= 0xD7FF)
            || (c >= 0xE000 && c <= 0xFFFD);
    }
}
