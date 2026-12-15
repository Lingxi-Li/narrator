using System.Globalization;
using System.Text.RegularExpressions;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;

namespace Narrator.Core.TextProcessing;

public static class TextProcessingPipeline
{
    private static readonly Regex HorizontalWhitespaceRegex = new("[ \\t]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TrailingSpacesPerLineRegex = new("[ \\t]+\\n", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LeadingSpacesPerLineRegex = new("\\n[ \\t]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ExcessiveNewlinesRegex = new("\\n{3,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string? Process(
        string? rawText,
        IReadOnlyList<CompiledTextRule> rules,
        IAppLogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        string text = rawText.Replace("\r\n", "\n", StringComparison.Ordinal)
                             .Replace("\r", "\n", StringComparison.Ordinal);

        // Strip non-semantic invisible format characters (BOM, ZWSP, soft hyphen, word joiner)
        // before applying rules so line-start Markdown rules match cleanly and Azure is not billed for them.
        text = UnicodeSanitizer.StripInvisibleFormatCharacters(text);

        for (int i = 0; i < rules.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CompiledTextRule rule = rules[i];
            if (rule.IsRegex && rule.CompiledRegex is not null)
            {
                try
                {
                    text = rule.CompiledRegex.Replace(text, rule.Replacement);
                }
                catch (RegexMatchTimeoutException)
                {
                    string label = string.IsNullOrWhiteSpace(rule.GroupName)
                        ? $"rule #{i} ('{rule.Name}')"
                        : $"group '{rule.GroupName}', rule #{i} ('{rule.Name}')";
                    logger?.Warn($"Text processing regex {label} timed out and was skipped.");
                }
            }
            else
            {
                StringComparison comparison = rule.IgnoreCase
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                text = text.Replace(rule.Pattern, rule.Replacement, comparison);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        text = HorizontalWhitespaceRegex.Replace(text, " ");
        text = TrailingSpacesPerLineRegex.Replace(text, "\n");
        text = LeadingSpacesPerLineRegex.Replace(text, "\n");
        text = ExcessiveNewlinesRegex.Replace(text, "\n\n");
        text = text.Trim();

        return TrimClipboardEdges(UnicodeSanitizer.SanitizeForXml10(text));
    }

    private static string? TrimClipboardEdges(string text)
    {
        int start = 0;
        int end = text.Length;
        while (start < end)
        {
            while (start < end && IsDecoration(text[start]))
            {
                start++;
            }

            while (start < end && IsDecoration(text[end - 1]))
            {
                end--;
            }

            if (!HasWrappingQuotes(text.AsSpan(start, end - start)))
            {
                break;
            }

            start++;
            end--;
        }

        // Intonation and grouping marks only matter when there is something to pronounce.
        foreach (char c in text.AsSpan(start, end - start))
        {
            if (!IsDecoration(c) && !IsContextOnlyPunctuation(c))
            {
                return text[start..end];
            }
        }

        return null;
    }

    private static bool IsDecoration(char c) =>
        char.IsWhiteSpace(c)
        || c is >= '\u2500' and <= '\u257F' // Box drawing
            or '\u2022' or '\u2023' or '\u2043' or '\u25E6'; // Bullets

    private static bool HasWrappingQuotes(ReadOnlySpan<char> text)
    {
        return text.Length >= 2
            && (text[0], text[^1]) is ('"', '"') or ('\'', '\'') or ('\u00AB', '\u00BB')
                or ('\u2018', '\u2019') or ('\u201C', '\u201D')
                or ('\u300C', '\u300D') or ('\u300E', '\u300F')
            // Don't take one quote from each of two separate quotations.
            && !text[1..^1].ContainsAny(text[0], text[^1]);
    }

    private static bool IsContextOnlyPunctuation(char c) =>
        c is '.' or ',' or ';' or ':' or '!' or '?' or '"' or '\''
            or '\u2013' or '\u2014' or '\u2026' or '\u3001' or '\u3002'
            or '\uFF01' or '\uFF0C' or '\uFF0E' or '\uFF1A' or '\uFF1B' or '\uFF1F'
        || char.GetUnicodeCategory(c) is UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation;
}
