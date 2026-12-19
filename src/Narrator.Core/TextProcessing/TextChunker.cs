using Narrator.Core.Config;

namespace Narrator.Core.TextProcessing;

public readonly record struct SsmlChunk(string Text, string Ssml);

public static class TextChunker
{
    public const int MaxSsmlUtf8Bytes = 48_000;
    public const int MaxEstimatedDurationMs = 360_000;

    internal static bool ExceedsUtteranceLimit(string text, SsmlConfig ssmlConfig, CancellationToken cancellationToken)
    {
        double estimatedMs = EstimateDurationMs(text, breakCount: null, ssmlConfig, cancellationToken);
        return TimeSpan.FromMilliseconds(estimatedMs) > TimeSpan.FromSeconds(ssmlConfig.MaxUtteranceDurationSeconds);
    }

    public static IReadOnlyList<SsmlChunk> ChunkToSsml(
        string sanitizedText,
        AppConfig config,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sanitizedText))
        {
            return Array.Empty<SsmlChunk>();
        }

        int maxChunkLength = config.Ssml.MaxChunkLength;
        var results = new List<SsmlChunk>();
        int offset = 0;

        while (offset < sanitizedText.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();

            while (offset < sanitizedText.Length && char.IsWhiteSpace(sanitizedText[offset]))
            {
                offset++;
            }

            if (offset >= sanitizedText.Length)
            {
                break;
            }

            int remaining = sanitizedText.Length - offset;
            int maxWindow = Math.Min(maxChunkLength, remaining);
            int candidateLength = ChoosePreferredSplitLength(sanitizedText, offset, maxWindow);

            if (TryBuildWithinBudget(sanitizedText, offset, candidateLength, config, out SsmlChunk chunk))
            {
                results.Add(chunk);
                offset += candidateLength;
                continue;
            }

            // Binary-search the largest scalar-aligned length that fits both SSML byte and duration budgets.
            int minScalarLength = GetFirstScalarLength(sanitizedText, offset);
            if (!TryBuildWithinBudget(sanitizedText, offset, minScalarLength, config, out SsmlChunk minChunk))
            {
                throw new InvalidOperationException(
                    $"Even a single Unicode scalar value exceeds the SSML payload budget ({MaxSsmlUtf8Bytes} UTF-8 bytes). Check voiceName and SSML attributes.");
            }

            int low = minScalarLength;
            int high = candidateLength - 1;
            int bestLength = minScalarLength;
            SsmlChunk bestChunk = minChunk;

            while (low <= high)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int mid = low + ((high - low) / 2);
                int alignedMid = AlignLengthToScalarBoundary(sanitizedText, offset, mid);
                if (alignedMid < minScalarLength)
                {
                    alignedMid = minScalarLength;
                }

                if (TryBuildWithinBudget(sanitizedText, offset, alignedMid, config, out SsmlChunk midChunk))
                {
                    bestLength = alignedMid;
                    bestChunk = midChunk;
                    low = Math.Max(mid + 1, alignedMid + 1);
                }
                else
                {
                    high = alignedMid - 1;
                }
            }

            // Prefer a natural boundary within the safe budget window if one exists in its upper half.
            int refinedLength = ChoosePreferredSplitLength(sanitizedText, offset, bestLength);
            if (refinedLength != bestLength
                && refinedLength >= minScalarLength
                && TryBuildWithinBudget(sanitizedText, offset, refinedLength, config, out SsmlChunk refinedChunk))
            {
                bestLength = refinedLength;
                bestChunk = refinedChunk;
            }

            results.Add(bestChunk);
            offset += bestLength;
        }

        return results;
    }

    internal static double EstimateDurationMs(
        string text,
        int? breakCount,
        SsmlConfig ssmlConfig,
        CancellationToken cancellationToken = default)
    {
        double baseSpeechMs = 0.0;
        double pauseMs = (double)(breakCount ?? 0) * ssmlConfig.CjkLatinBreakMs;
        // Before chunking there is no SSML yet, so count the same breaks without building it.
        bool estimateBreaks = breakCount is null && ssmlConfig.CjkLatinBreakMs > 0;
        int lastSignificant = 0;
        int index = 0;

        while (index < text.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int codePoint = char.ConvertToUtf32(text, index);
            int charLen = codePoint > 0xFFFF ? 2 : 1;

            if (!char.IsWhiteSpace(text[index]))
            {
                baseSpeechMs += SsmlBuilder.IsCjkCodePoint(codePoint) ? 300.0 : 100.0;
            }

            if (estimateBreaks && codePoint is not (' ' or '\t'))
            {
                if (SsmlBuilder.IsCjkLatinBoundary(lastSignificant, codePoint))
                {
                    pauseMs += ssmlConfig.CjkLatinBreakMs;
                }

                lastSignificant = codePoint;
            }

            index += charLen;
        }

        double rateMultiplier = Math.Max(0.5, ssmlConfig.EffectiveRateMultiplier);
        return (baseSpeechMs / rateMultiplier) + pauseMs;
    }

    private static bool TryBuildWithinBudget(
        string fullText,
        int offset,
        int length,
        AppConfig config,
        out SsmlChunk chunk)
    {
        string slice = fullText.Substring(offset, length).Trim();
        if (slice.Length == 0)
        {
            chunk = default;
            return false;
        }

        SsmlBuildResult built = SsmlBuilder.BuildWithMetrics(slice, config);
        if (built.Utf8ByteCount > MaxSsmlUtf8Bytes)
        {
            chunk = default;
            return false;
        }

        double estimatedDurationMs = EstimateDurationMs(slice, built.BreakCount, config.Ssml);
        if (estimatedDurationMs > MaxEstimatedDurationMs)
        {
            chunk = default;
            return false;
        }

        chunk = new SsmlChunk(slice, built.Ssml);
        return true;
    }

    private static int ChoosePreferredSplitLength(string text, int offset, int maxWindow)
    {
        if (offset + maxWindow >= text.Length)
        {
            return maxWindow;
        }

        int safeMax = AlignLengthToScalarBoundary(text, offset, maxWindow);
        int minPreferred = Math.Max(1, safeMax / 2);

        // 1. Paragraph break ("\n\n")
        for (int len = safeMax; len >= minPreferred; len--)
        {
            if (len >= 2 && text[offset + len - 2] == '\n' && text[offset + len - 1] == '\n')
            {
                return len;
            }
        }

        // 2. Single newline ("\n")
        for (int len = safeMax; len >= minPreferred; len--)
        {
            if (text[offset + len - 1] == '\n')
            {
                return len;
            }
        }

        // 3. Keep closing quotes and brackets with the sentence when they fit.
        for (int len = safeMax; len >= minPreferred; len--)
        {
            char c = text[offset + len - 1];
            bool fullWidth = c is '\u3002' or '\uFF01' or '\uFF1F';
            if (!fullWidth && !TextProcessingPipeline.IsAsciiSentenceEnd(c))
            {
                continue;
            }

            int end = len;
            while (end < safeMax && TextProcessingPipeline.IsClosingMark(text[offset + end]))
            {
                end++;
            }

            char next = text[offset + end];
            if (fullWidth ? !TextProcessingPipeline.IsClosingMark(next) : char.IsWhiteSpace(next))
            {
                return end;
            }
        }

        // 4. Whitespace boundary
        for (int len = safeMax; len >= minPreferred; len--)
        {
            if (char.IsWhiteSpace(text[offset + len - 1]))
            {
                return len;
            }
        }

        // 5. Hard scalar-aligned boundary
        return safeMax;
    }

    private static int GetFirstScalarLength(string text, int offset)
    {
        if (offset + 1 < text.Length && char.IsHighSurrogate(text[offset]) && char.IsLowSurrogate(text[offset + 1]))
        {
            return 2;
        }

        return 1;
    }

    private static int AlignLengthToScalarBoundary(string text, int offset, int length)
    {
        if (length <= 0)
        {
            return 0;
        }

        int end = offset + length;
        if (end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
        {
            return length - 1;
        }

        return length;
    }
}
