using Narrator.Core.Config;
using Narrator.Core.Hotkey;
using Xunit;

namespace Narrator.Core.Tests;

public sealed class ConfigLoaderTests
{
    [Fact]
    public void LoadFromJson_MinimalConfig_AppliesDefaults()
    {
        const string json = """
            {
              // Comments and trailing commas are supported
              "azureSpeech": {
                "key": "test-secret-key",
                "region": "southeastasia",
              },
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.True(result.IsSuccess, string.Join("; ", result.Errors));
        AppConfig config = result.Config!;
        Assert.Equal("test-secret-key", config.AzureSpeech.Key);
        Assert.Equal("southeastasia", config.AzureSpeech.Region);
        Assert.Equal(AppConfig.DefaultVoiceName, config.AzureSpeech.VoiceName);
        Assert.Equal("zh-CN", config.Ssml.Lang);
        Assert.Equal("1.0", config.Ssml.Rate);
        Assert.True(config.Ssml.IsDefaultRate);
        Assert.Equal(1.0, config.Ssml.EffectiveRateMultiplier, precision: 5);
        Assert.Equal("default", config.Ssml.Pitch);
        Assert.True(config.Ssml.IsDefaultPitch);
        Assert.Equal(0, config.Ssml.CjkLatinBreakMs);
        Assert.Equal(2000, config.Ssml.MaxChunkLength);
        Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Shift, config.Hotkey.Modifiers);
        Assert.Equal(0xBAu, config.Hotkey.VirtualKey);
        Assert.Empty(config.TextRules);
    }

    [Fact]
    public void LoadFromJson_ExampleConfigWithSubstitutedKey_LoadsCleanly()
    {
        string examplePath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Narrator.App", "config.example.json"));
        Assert.True(File.Exists(examplePath), $"Expected config.example.json at {examplePath}");

        string json = File.ReadAllText(examplePath).Replace(AppConfig.PlaceholderKey, "unit-test-key");
        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.True(result.IsSuccess, string.Join("; ", result.Errors));
        Assert.Equal("zh-CN-Xiaoxiao2:DragonHDFlashLatestNeural", result.Config!.AzureSpeech.VoiceName);
        Assert.Equal(80, result.Config.Ssml.CjkLatinBreakMs);
        Assert.NotEmpty(result.Config.TextRules);
    }

    [Fact]
    public void LoadFromJson_VoiceNameWithColon_IsAcceptedAndDerivesLanguage()
    {
        const string json = """
            {
              "azureSpeech": {
                "key": "test-key",
                "region": "eastus",
                "voiceName": "en-US-Ava:DragonHDLatestNeural"
              }
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.True(result.IsSuccess, string.Join("; ", result.Errors));
        Assert.Equal("en-US-Ava:DragonHDLatestNeural", result.Config!.AzureSpeech.VoiceName);
        Assert.Equal("en-US", result.Config.Ssml.Lang);
    }

    [Theory]
    [InlineData("-50%", 0.5, false)]
    [InlineData("0%", 1.0, true)]
    [InlineData("+0%", 1.0, true)]
    [InlineData("-0%", 1.0, true)]
    [InlineData("50%", 1.5, false)]
    [InlineData("+50%", 1.5, false)]
    [InlineData("100%", 2.0, false)]
    [InlineData("+100%", 2.0, false)]
    [InlineData("0.5", 0.5, false)]
    [InlineData("1.0", 1.0, true)]
    [InlineData("2.0", 2.0, false)]
    [InlineData("default", 1.0, true)]
    [InlineData("x-slow", 0.5, false)]
    [InlineData("fast", 1.25, false)]
    public void LoadFromJson_ValidAzureRates_ParseWithAzureSemantics(
        string rate,
        double expectedMultiplier,
        bool expectedIsDefault)
    {
        string json = $$"""
            {
              "azureSpeech": { "key": "test-key", "region": "eastus" },
              "ssml": { "rate": "{{rate}}" }
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.True(result.IsSuccess, string.Join("; ", result.Errors));
        Assert.Equal(expectedMultiplier, result.Config!.Ssml.EffectiveRateMultiplier, precision: 5);
        Assert.Equal(expectedIsDefault, result.Config.Ssml.IsDefaultRate);
    }

    [Theory]
    [InlineData("-51%")]
    [InlineData("101%")]
    [InlineData("+150%")]
    [InlineData("0.49")]
    [InlineData("2.01")]
    [InlineData("super-fast")]
    public void LoadFromJson_InvalidRates_FailValidation(string invalidRate)
    {
        string json = $$"""
            {
              "azureSpeech": { "key": "test-key", "region": "eastus" },
              "ssml": { "rate": "{{invalidRate}}" }
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Errors, e => e.Contains("ssml.rate", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LoadFromJson_PlaceholderKeyOrInvalidFields_FailValidation()
    {
        string tooLongVoice = new('a', ConfigLoader.MaxVoiceNameLength + 1);
        string json = $$"""
            {
              "azureSpeech": {
                "key": "YOUR_AZURE_SPEECH_KEY",
                "region": "invalid region!",
                "voiceName": "{{tooLongVoice}}"
              },
              "hotkey": "A",
              "ssml": {
                "pitch": "+200%",
                "cjkLatinBreakMs": 5000,
                "maxChunkLength": 50
              },
              "textProcessing": {
                "groups": [
                  {
                    "name": "Broken",
                    "description": "Group containing an invalid regex rule.",
                    "rules": [
                      { "name": "BadRegex", "pattern": "[unclosed", "isRegex": true }
                    ]
                  }
                ]
              }
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Errors, e => e.Contains("azureSpeech.key", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("azureSpeech.region", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("azureSpeech.voiceName", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("modifier", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("ssml.pitch", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("ssml.cjkLatinBreakMs", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("ssml.maxChunkLength", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("BadRegex", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadFromJson_VoiceNameWithControlChar_FailsValidation()
    {
        const string json = """
            {
              "azureSpeech": {
                "key": "test-key",
                "region": "eastus",
                "voiceName": "en-US-Jenny\u0001Neural"
              }
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Errors, e => e.Contains("azureSpeech.voiceName", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadFromJson_RuleGroups_FlattensEnabledGroupsAndRulesInOrder()
    {
        const string json = """
            {
              "azureSpeech": { "key": "test-key", "region": "eastus" },
              "textProcessing": {
                "groups": [
                  {
                    "name": "Disabled group",
                    "description": "Entire group disabled even though child rule is enabled.",
                    "enabled": false,
                    "rules": [
                      { "name": "ShouldNotCompile", "pattern": "[unclosed", "isRegex": true, "enabled": true }
                    ]
                  },
                  {
                    "name": "First active",
                    "description": "First active group.",
                    "rules": [
                      { "name": "Skipped rule", "pattern": "x", "replacement": "y", "enabled": false },
                      { "name": "Rule A", "pattern": "a", "replacement": "b" }
                    ]
                  },
                  {
                    "name": "Second active",
                    "rules": [
                      { "name": "Rule B", "pattern": "b", "replacement": "c" }
                    ]
                  }
                ]
              }
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.True(result.IsSuccess, string.Join("; ", result.Errors));
        Assert.Equal(2, result.Config!.TextRules.Count);
        Assert.Equal("First active", result.Config.TextRules[0].GroupName);
        Assert.Equal("Rule A", result.Config.TextRules[0].Name);
        Assert.Equal("Second active", result.Config.TextRules[1].GroupName);
        Assert.Equal("Rule B", result.Config.TextRules[1].Name);
    }

    [Fact]
    public void LoadFromJson_MissingGroupNameNullGroupOrLegacyFlatRules_FailsValidation()
    {
        const string invalidGroupsJson = """
            {
              "azureSpeech": { "key": "test-key", "region": "eastus" },
              "textProcessing": {
                "groups": [
                  null,
                  { "name": "   ", "description": "Missing name", "rules": [] },
                  { "name": "HasNullRule", "rules": [ null ] },
                  { "name": "MissingRules" },
                  { "name": "NullRules", "rules": null }
                ]
              }
            }
            """;

        ConfigLoadResult groupResult = ConfigLoader.LoadFromJson(invalidGroupsJson);
        Assert.False(groupResult.IsSuccess);
        Assert.Contains(groupResult.Errors, e => e.Contains("textProcessing.groups[0]", StringComparison.Ordinal));
        Assert.Contains(groupResult.Errors, e => e.Contains("textProcessing.groups[1]", StringComparison.Ordinal));
        Assert.Contains(groupResult.Errors, e => e.Contains("HasNullRule", StringComparison.Ordinal));
        Assert.Contains(groupResult.Errors, e => e.Contains("MissingRules", StringComparison.Ordinal));
        Assert.Contains(groupResult.Errors, e => e.Contains("NullRules", StringComparison.Ordinal));

        const string emptyRulesArrayJson = """
            {
              "azureSpeech": { "key": "test-key", "region": "eastus" },
              "textProcessing": {
                "groups": [
                  { "name": "EmptyGroup", "description": "Valid empty rules array", "rules": [] }
                ]
              }
            }
            """;

        ConfigLoadResult emptyArrayResult = ConfigLoader.LoadFromJson(emptyRulesArrayJson);
        Assert.True(emptyArrayResult.IsSuccess, string.Join("; ", emptyArrayResult.Errors));
        Assert.Empty(emptyArrayResult.Config!.TextRules);

        const string legacyFlatRulesJson = """
            {
              "azureSpeech": { "key": "test-key", "region": "eastus" },
              "textProcessing": {
                "rules": [
                  { "name": "Legacy", "pattern": "a", "replacement": "b" }
                ]
              }
            }
            """;

        ConfigLoadResult legacyResult = ConfigLoader.LoadFromJson(legacyFlatRulesJson);
        Assert.False(legacyResult.IsSuccess);
        Assert.Contains(legacyResult.Errors, e => e.Contains("rules", StringComparison.OrdinalIgnoreCase));
    }
}
