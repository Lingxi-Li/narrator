using System.Text;
using Narrator.Core.Config;
using Narrator.Core.Hotkey;
using Narrator.Core.TextProcessing;
using Xunit;

namespace Narrator.Core.Tests;

public sealed class TextChunkerTests
{
    private static AppConfig CreateConfig(
        int maxChunkLength = 200,
        int cjkLatinBreakMs = 0,
        string rate = "1.0",
        string voiceName = AppConfig.DefaultVoiceName)
    {
        string json = $$"""
            {
              "azureSpeech": {
                "region": "eastus",
                "voiceName": "{{voiceName}}",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
              "ssml": {
                "rate": "{{rate}}",
                "cjkLatinBreakMs": {{cjkLatinBreakMs}},
                "maxChunkLength": {{maxChunkLength}}
              }
            }
            """;

        ConfigLoadResult loaded = ConfigLoader.LoadFromJson(json);
        Assert.True(loaded.IsSuccess, string.Join("; ", loaded.Errors));
        return loaded.Config!;
    }

    [Fact]
    public void ExceedsUtteranceLimit_ExactLimitAtFractionalRateIsAllowed()
    {
        SsmlConfig ssml = CreateConfig(rate: "0.7").Ssml;
        string text = new('\u4E2D', 70);

        Assert.False(TextChunker.ExceedsUtteranceLimit(text, ssml, CancellationToken.None));
        Assert.True(TextChunker.ExceedsUtteranceLimit(text + "a", ssml, CancellationToken.None));
    }

    [Fact]
    public void ChunkToSsml_PrefersParagraphAndSentenceBoundaries()
    {
        AppConfig config = CreateConfig(maxChunkLength: 200);
        string p1 = new string('a', 140) + ".";
        string p2 = new string('b', 140) + "\u3002";
        string text = p1 + "\n\n" + p2;

        IReadOnlyList<SsmlChunk> chunks = TextChunker.ChunkToSsml(text, config);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(p1, chunks[0].Text);
        Assert.Equal(p2, chunks[1].Text);
    }

    [Fact]
    public void ChunkToSsml_KeepsClosingMarksWithNormalizedSentences()
    {
        AppConfig config = CreateConfig(maxChunkLength: 200);
        string first = new string('a', 160) + "\u201C\u597D\uFF01\u201D";
        string second = new string('b', 140) + "(\"Ready?\")";
        string third = new string('\u4F60', 100) + "\u3002";
        string? text = TextProcessingPipeline.Process(first + "\n\n" + second + "\n\n" + third, []);

        Assert.NotNull(text);
        IReadOnlyList<SsmlChunk> chunks = TextChunker.ChunkToSsml(text, config);

        Assert.Equal([first, second, third], chunks.Select(c => c.Text));
    }

    [Fact]
    public void ChunkToSsml_PrefersEarlierSentenceWhenClosingQuoteWouldOverflow()
    {
        string first = new string('a', 150) + "\u3002";
        string second = new string('b', 46) + "\u201C\u597D\uFF01\u201D" + new string('c', 50);

        IReadOnlyList<SsmlChunk> chunks = TextChunker.ChunkToSsml(first + second, CreateConfig(maxChunkLength: 200));

        Assert.Equal([first, second], chunks.Select(c => c.Text));
    }

    [Fact]
    public void ChunkToSsml_PreservesSurrogatePairsAcrossHardSplits()
    {
        AppConfig config = CreateConfig(maxChunkLength: 201);
        // 150 emoji (300 UTF-16 code units, all surrogate pairs)
        string text = string.Concat(Enumerable.Repeat("\uD83D\uDE00", 150));

        IReadOnlyList<SsmlChunk> chunks = TextChunker.ChunkToSsml(text, config);

        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, c => Assert.False(UnicodeSanitizer.ContainsInvalidXmlCharacters(c.Text)));
        Assert.Equal(text, string.Concat(chunks.Select(c => c.Text)));
    }

    [Fact]
    public void ChunkToSsml_DenseCjkLatinWithBreaks_RespectsSsmlUtf8ByteBudget()
    {
        // Alternating CJK + Latin generates a <break time="80ms" /> on every char transition (~24 bytes per char).
        AppConfig config = CreateConfig(maxChunkLength: 10000, cjkLatinBreakMs: 80);
        string text = string.Concat(Enumerable.Repeat("\u4E2Da", 3000)); // 6000 chars -> ~150 KB SSML if unsplit

        IReadOnlyList<SsmlChunk> chunks = TextChunker.ChunkToSsml(text, config);

        Assert.True(chunks.Count > 1, "Expected dense alternating CJK/Latin text to split under the 48 KB SSML byte budget.");
        Assert.All(chunks, c => Assert.True(Encoding.UTF8.GetByteCount(c.Ssml) <= TextChunker.MaxSsmlUtf8Bytes));
        Assert.Equal(text, string.Concat(chunks.Select(c => c.Text)));
    }

    [Fact]
    public void ChunkToSsml_SlowRateWithHighBreakMs_RespectsEstimatedDurationBudget()
    {
        AppConfig config = CreateConfig(maxChunkLength: 2000, cjkLatinBreakMs: 2000, rate: "0.5");
        // 400 transitions * 2000 ms = 800,000 ms > 360,000 ms budget even though length is only 400 chars.
        string text = string.Concat(Enumerable.Repeat("\u4E2Da", 200));

        IReadOnlyList<SsmlChunk> chunks = TextChunker.ChunkToSsml(text, config);

        Assert.True(chunks.Count >= 2);
        Assert.All(chunks, c =>
        {
            SsmlBuildResult metrics = SsmlBuilder.BuildWithMetrics(c.Text, config);
            double durationMs = TextChunker.EstimateDurationMs(c.Text, metrics.BreakCount, config.Ssml);
            Assert.True(durationMs <= TextChunker.MaxEstimatedDurationMs);
        });
    }

    [Fact]
    public void ChunkToSsml_OversizedEnvelopeExceedingByteBudget_ThrowsInsteadOfLooping()
    {
        // Construct an AppConfig bypassing ConfigLoader to simulate an oversized envelope.
        var badConfig = new AppConfig
        {
            AzureSpeech = new AzureSpeechConfig
            {
                Resources = [new AzureSpeechResourceConfig { Name = "Primary", Key = "k", Region = "eastus" }],
                VoiceName = new string('v', TextChunker.MaxSsmlUtf8Bytes),
            },
            Hotkey = new HotkeyChord(HotkeyModifiers.Control, (uint)'A', "Ctrl+A"),
            Ssml = new SsmlConfig
            {
                Lang = "en-US",
                Rate = "1.0",
                Pitch = "default",
                EffectiveRateMultiplier = 1.0,
                IsDefaultRate = true,
                IsDefaultPitch = true,
                CjkLatinBreakMs = 0,
                MaxUtteranceDurationSeconds = AppConfig.DefaultMaxUtteranceDurationSeconds,
                MaxChunkLength = 200,
            },
            TextRules = Array.Empty<CompiledTextRule>(),
        };

        Assert.Throws<InvalidOperationException>(() => TextChunker.ChunkToSsml("Hello", badConfig));
    }
}
