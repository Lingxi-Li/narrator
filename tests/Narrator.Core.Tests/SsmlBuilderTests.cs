using System.Xml.Linq;
using Narrator.Core.Config;
using Narrator.Core.TextProcessing;
using Xunit;

namespace Narrator.Core.Tests;

public sealed class SsmlBuilderTests
{
    private static AppConfig CreateConfig(
        string voiceName = AppConfig.DefaultVoiceName,
        string rate = "1.0",
        string pitch = "default",
        int cjkLatinBreakMs = 0)
    {
        string json = $$"""
            {
              "azureSpeech": {
                "region": "southeastasia",
                "voiceName": "{{voiceName}}",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
              "ssml": {
                "rate": "{{rate}}",
                "pitch": "{{pitch}}",
                "cjkLatinBreakMs": {{cjkLatinBreakMs}}
              }
            }
            """;

        ConfigLoadResult loaded = ConfigLoader.LoadFromJson(json);
        Assert.True(loaded.IsSuccess, string.Join("; ", loaded.Errors));
        return loaded.Config!;
    }

    [Theory]
    [InlineData("default")]
    [InlineData("1.0")]
    [InlineData("1")]
    [InlineData("0%")]
    [InlineData("+0%")]
    [InlineData("-0%")]
    public void Build_DefaultRateAndPitch_OmitsProsodyElement(string defaultRate)
    {
        AppConfig config = CreateConfig(rate: defaultRate, pitch: "default");

        string ssml = SsmlBuilder.Build("Hello <world> & \"friends\" 'ok'", config);
        XDocument doc = XDocument.Parse(ssml);

        XElement speak = doc.Root!;
        Assert.Equal(SsmlBuilder.SsmlNamespace + "speak", speak.Name);
        Assert.Equal("1.0", speak.Attribute("version")?.Value);
        Assert.Equal("zh-CN", speak.Attribute(XNamespace.Xml + "lang")?.Value);

        XElement voice = Assert.Single(speak.Elements(SsmlBuilder.SsmlNamespace + "voice"));
        Assert.Equal(AppConfig.DefaultVoiceName, voice.Attribute("name")?.Value);
        Assert.Empty(voice.Elements(SsmlBuilder.SsmlNamespace + "prosody"));
        Assert.Equal("Hello <world> & \"friends\" 'ok'", voice.Value);
    }

    [Fact]
    public void Build_HundredPercentRate_EmitsProsodyBecauseAzureTreats100PercentAsDoubleSpeed()
    {
        AppConfig config = CreateConfig(voiceName: "en-US-Ava:DragonHDLatestNeural", rate: "100%", pitch: "+5%");

        string ssml = SsmlBuilder.Build("Test", config);
        XDocument doc = XDocument.Parse(ssml);

        XElement voice = doc.Root!.Element(SsmlBuilder.SsmlNamespace + "voice")!;
        Assert.Equal("en-US-Ava:DragonHDLatestNeural", voice.Attribute("name")?.Value);

        XElement prosody = Assert.Single(voice.Elements(SsmlBuilder.SsmlNamespace + "prosody"));
        Assert.Equal("100%", prosody.Attribute("rate")?.Value);
        Assert.Equal("+5%", prosody.Attribute("pitch")?.Value);
    }

    [Fact]
    public void Build_CjkLatinBreaks_InsertsInBothDirectionsWithoutCorruptingXmlEntities()
    {
        AppConfig config = CreateConfig(cjkLatinBreakMs: 80);
        // CJK ("Hello" in CJK: U+4E2D U+6587) + English + space-separated CJK + XML entity separator
        string input = "\u4E2D\u6587English \u4E16\u754C & AI";

        SsmlBuildResult result = SsmlBuilder.BuildWithMetrics(input, config);
        XDocument doc = XDocument.Parse(result.Ssml);

        XElement voice = doc.Root!.Element(SsmlBuilder.SsmlNamespace + "voice")!;
        List<XElement> breaks = voice.Elements(SsmlBuilder.SsmlNamespace + "break").ToList();

        // Boundaries: U+6587 -> E, h -> U+4E16 (across space). '&' is Class.Other so no break around '&'.
        Assert.Equal(2, result.BreakCount);
        Assert.Equal(2, breaks.Count);
        Assert.All(breaks, b => Assert.Equal("80ms", b.Attribute("time")?.Value));
        Assert.Equal("\u4E2D\u6587English\u4E16\u754C & AI", voice.Value);
    }

    [Fact]
    public void Build_CjkLatinBreakZero_EmitsNoBreakElements()
    {
        AppConfig config = CreateConfig(cjkLatinBreakMs: 0);

        SsmlBuildResult result = SsmlBuilder.BuildWithMetrics("\u4E2D\u6587English", config);
        XDocument doc = XDocument.Parse(result.Ssml);

        XElement voice = doc.Root!.Element(SsmlBuilder.SsmlNamespace + "voice")!;
        Assert.Equal(0, result.BreakCount);
        Assert.Empty(voice.Elements(SsmlBuilder.SsmlNamespace + "break"));
    }
}
