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

        // Stage 2: sanitize XML-illegal characters and unpaired UTF-16 surrogates before final no-op check.
        text = UnicodeSanitizer.SanitizeForXml10(text).Trim();

        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
