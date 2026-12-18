using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;

namespace Narrator.Core.TextProcessing;

public static class TextProcessingPipeline
{
    private const string PauseMarks = ".,;:!?\u2013\u2014\u2026\u3001\u3002\uFF01\uFF0C\uFF0E\uFF1A\uFF1B\uFF1F";
    private static readonly Regex HorizontalWhitespaceRegex = new("[ \\t]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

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

        string text = rawText.Replace("\u2029", "\n\n", StringComparison.Ordinal).ReplaceLineEndings("\n");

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
        string? trimmed = TrimClipboardEdges(UnicodeSanitizer.SanitizeForXml10(text));
        return trimmed is null ? null : NormalizePauses(trimmed, cancellationToken);
    }

    private static string NormalizePauses(string text, CancellationToken cancellationToken)
    {
        if (!text.AsSpan().ContainsAny('\r', '\n'))
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        ReadOnlySpan<char> previous = default;
        bool paragraphBreak = false;
        foreach (ReadOnlySpan<char> rawLine in text.AsSpan().EnumerateLines())
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<char> line = rawLine.Trim();
            if (IsDecorationOnly(line))
            {
                paragraphBreak = true;
                continue;
            }

            if (!previous.IsEmpty)
            {
                result.Append(GetLineSeparator(previous, line, paragraphBreak));
            }

            result.Append(line);
            previous = line;
            paragraphBreak = false;
        }

        return result.ToString();
    }

    private static string GetLineSeparator(ReadOnlySpan<char> left, ReadOnlySpan<char> right, bool paragraphBreak)
    {
        if (!right.ContainsAnyExcept(PauseMarks))
        {
            return "";
        }

        // Look through quotes and brackets for punctuation and script, without moving them.
        while (left.Length > 1 && IsClosingMark(left[^1]))
        {
            left = left[..^1].TrimEnd();
        }

        // Preserve the word boundary used by the chunker even when the next sentence is Chinese.
        if (IsAsciiSentenceEnd(left[^1]))
        {
            return " ";
        }

        while (right.Length > 1 && IsOpeningMark(right[0]))
        {
            right = right[1..].TrimStart();
        }

        Rune.DecodeLastFromUtf16(left, out Rune last, out _);
        Rune.DecodeFromUtf16(right, out Rune first, out _);
        bool compact = UsesCjkSpacing(last) || UsesCjkSpacing(first);
        if (paragraphBreak && !PauseMarks.Contains(left[^1]))
        {
            return compact ? "\u3002" : ". ";
        }

        return compact ? "" : " ";
    }

    private static bool UsesCjkSpacing(Rune rune) =>
        SsmlBuilder.IsCjkCodePoint(rune.Value)
        || rune.Value is >= 0x3000 and <= 0x30FF or >= 0xFF01 and <= 0xFF60;

    internal static bool IsAsciiSentenceEnd(char c) => c is '.' or '!' or '?';

    private static bool IsOpeningMark(char c) =>
        c is '"' or '\'' || char.GetUnicodeCategory(c) is UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation;

    internal static bool IsClosingMark(char c) =>
        c is '"' or '\'' || char.GetUnicodeCategory(c) is UnicodeCategory.ClosePunctuation or UnicodeCategory.FinalQuotePunctuation;

    private static bool IsDecorationOnly(ReadOnlySpan<char> line)
    {
        foreach (char c in line)
        {
            if (!IsDecoration(c))
            {
                return false;
            }
        }

        return true;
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
        PauseMarks.Contains(c) || IsOpeningMark(c) || IsClosingMark(c);
}
