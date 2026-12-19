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
                "region": "southeastasia",
                "resources": [
                  {
                    "name": "Primary",
                    "key": "test-secret-key",
                  },
                ],
              },
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.True(result.IsSuccess, string.Join("; ", result.Errors));
        AppConfig config = result.Config!;
        AzureSpeechResourceConfig resource = Assert.Single(config.AzureSpeech.Resources);
        Assert.Equal("Primary", resource.Name);
        Assert.Equal("test-secret-key", resource.Key);
        Assert.Equal("southeastasia", resource.Region);
        Assert.Equal(AppConfig.DefaultVoiceName, config.AzureSpeech.VoiceName);
        Assert.Equal("zh-CN", config.Ssml.Lang);
        Assert.Equal("1.0", config.Ssml.Rate);
        Assert.True(config.Ssml.IsDefaultRate);
        Assert.Equal(1.0, config.Ssml.EffectiveRateMultiplier, precision: 5);
        Assert.Equal("default", config.Ssml.Pitch);
        Assert.True(config.Ssml.IsDefaultPitch);
        Assert.Equal(0, config.Ssml.CjkLatinBreakMs);
        Assert.Equal(30, config.Ssml.MaxUtteranceDurationSeconds);
        Assert.Equal(2000, config.Ssml.MaxChunkLength);
        Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Shift, config.Hotkey.Modifiers);
        Assert.Equal(0xBAu, config.Hotkey.VirtualKey);
        Assert.Equal(["TscShellContainerClass"], config.HotkeyRehookWindowClasses);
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
        Assert.Equal("zh-CN-Xiaochen:DragonHDFlashLatestNeural", result.Config!.AzureSpeech.VoiceName);
        Assert.Equal(2, result.Config.AzureSpeech.Resources.Count);
        Assert.Equal("southeastasia", result.Config.AzureSpeech.Resources[0].Region);
        Assert.Equal("eastasia", result.Config.AzureSpeech.Resources[1].Region);
        Assert.Equal(HotkeyModifiers.None, result.Config.Hotkey.Modifiers);
        Assert.Equal(0x7Cu, result.Config.Hotkey.VirtualKey);
        Assert.Equal(["TscShellContainerClass"], result.Config.HotkeyRehookWindowClasses);
        Assert.Equal(0, result.Config.Ssml.CjkLatinBreakMs);
        Assert.Equal(30, result.Config.Ssml.MaxUtteranceDurationSeconds);
        Assert.Equal(5000, result.Config.Ssml.MaxChunkLength);
        Assert.Equal(16, result.Config.TextRules.Count);
    }

    [Fact]
    public void LoadFromJson_VoiceNameWithColon_IsAcceptedAndDerivesLanguage()
    {
        const string json = """
            {
              "azureSpeech": {
                "voiceName": "en-US-Ava:DragonHDLatestNeural",
                "resources": [
                  { "name": "US Primary", "key": "test-key", "region": "eastus" }
                ]
              }
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.True(result.IsSuccess, string.Join("; ", result.Errors));
        Assert.Equal("en-US-Ava:DragonHDLatestNeural", result.Config!.AzureSpeech.VoiceName);
        Assert.Equal("en-US", result.Config.Ssml.Lang);
        Assert.Equal("eastus", result.Config.AzureSpeech.Resources[0].Region);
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
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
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
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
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
                "region": "invalid region!",
                "voiceName": "{{tooLongVoice}}",
                "resources": [
                  { "name": "Primary", "key": "YOUR_AZURE_SPEECH_KEY" }
                ]
              },
              "hotkey": "A",
              "ssml": {
                "pitch": "+200%",
                "cjkLatinBreakMs": 5000,
                "maxUtteranceDurationSeconds": 0,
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
        Assert.Contains(result.Errors, e => e.Contains("azureSpeech.resources[0]", StringComparison.Ordinal) && e.Contains("key", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("azureSpeech.region", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("azureSpeech.voiceName", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("modifier", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("ssml.pitch", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("ssml.cjkLatinBreakMs", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("ssml.maxUtteranceDurationSeconds", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("ssml.maxChunkLength", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("BadRegex", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadFromJson_VoiceNameWithControlChar_FailsValidation()
    {
        const string json = """
            {
              "azureSpeech": {
                "region": "eastus",
                "voiceName": "en-US-Jenny\u0001Neural",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              }
            }
            """;

        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Errors, e => e.Contains("azureSpeech.voiceName", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadFromJson_ResourcesValidationAndLegacyFlatKeyRejection_BehaveCorrectly()
    {
        const string invalidResourcesJson = """
            {
              "azureSpeech": {
                "resources": [
                  null,
                  { "name": "   ", "key": "k1", "region": "eastus" },
                  { "name": "MissingRegion", "key": "k2" },
                  { "name": "BadRegion", "key": "k3", "region": "bad region" }
                ]
              }
            }
            """;

        ConfigLoadResult invalidRes = ConfigLoader.LoadFromJson(invalidResourcesJson);
        Assert.False(invalidRes.IsSuccess);
        Assert.Contains(invalidRes.Errors, e => e.Contains("azureSpeech.resources[0]", StringComparison.Ordinal));
        Assert.Contains(invalidRes.Errors, e => e.Contains("azureSpeech.resources[1]", StringComparison.Ordinal));
        Assert.Contains(invalidRes.Errors, e => e.Contains("MissingRegion", StringComparison.Ordinal));
        Assert.Contains(invalidRes.Errors, e => e.Contains("BadRegion", StringComparison.Ordinal));

        const string emptyResourcesJson = """
            {
              "azureSpeech": {
                "region": "southeastasia",
                "resources": []
              }
            }
            """;
        Assert.False(ConfigLoader.LoadFromJson(emptyResourcesJson).IsSuccess);

        const string legacyFlatKeyJson = """
            {
              "azureSpeech": {
                "key": "old-key",
                "region": "southeastasia"
              }
            }
            """;
        ConfigLoadResult legacyRes = ConfigLoader.LoadFromJson(legacyFlatKeyJson);
        Assert.False(legacyRes.IsSuccess);
        Assert.Contains(legacyRes.Errors, e => e.Contains("key", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LoadFromJson_RuleGroups_FlattensEnabledGroupsAndRulesInOrder()
    {
        const string json = """
            {
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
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
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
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
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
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
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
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

    [Fact]
    public void LoadFromJson_HotkeyRehookWindowClasses_SupportsEmptyCustomDeduplicationAndValidation()
    {
        const string emptyListJson = """
            {
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
              "hotkeyRehookWindowClasses": []
            }
            """;

        ConfigLoadResult emptyResult = ConfigLoader.LoadFromJson(emptyListJson);
        Assert.True(emptyResult.IsSuccess, string.Join("; ", emptyResult.Errors));
        Assert.Empty(emptyResult.Config!.HotkeyRehookWindowClasses);

        const string customListJson = """
            {
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
              "hotkeyRehookWindowClasses": [
                " TscShellContainerClass ",
                "tscshellcontainerclass",
                "VMPlayerFrame"
              ]
            }
            """;

        ConfigLoadResult customResult = ConfigLoader.LoadFromJson(customListJson);
        Assert.True(customResult.IsSuccess, string.Join("; ", customResult.Errors));
        Assert.Equal(["TscShellContainerClass", "VMPlayerFrame"], customResult.Config!.HotkeyRehookWindowClasses);

        string tooLongClass = new('A', ConfigLoader.MaxWindowClassNameLength + 1);
        string invalidListJson = $$"""
            {
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
              "hotkeyRehookWindowClasses": [
                "",
                null,
                "{{tooLongClass}}"
              ]
            }
            """;

        ConfigLoadResult invalidResult = ConfigLoader.LoadFromJson(invalidListJson);
        Assert.False(invalidResult.IsSuccess);
        Assert.Contains(invalidResult.Errors, e => e.Contains("hotkeyRehookWindowClasses[0]", StringComparison.Ordinal));
        Assert.Contains(invalidResult.Errors, e => e.Contains("hotkeyRehookWindowClasses[1]", StringComparison.Ordinal));
        Assert.Contains(invalidResult.Errors, e => e.Contains("hotkeyRehookWindowClasses[2]", StringComparison.Ordinal));

        const string explicitNullJson = """
            {
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
              "hotkeyRehookWindowClasses": null
            }
            """;

        ConfigLoadResult nullResult = ConfigLoader.LoadFromJson(explicitNullJson);
        Assert.False(nullResult.IsSuccess);
        Assert.Contains(nullResult.Errors, e => e.Contains("hotkeyRehookWindowClasses", StringComparison.Ordinal));

        const string nonArrayJson = """
            {
              "azureSpeech": {
                "region": "eastus",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
              "hotkeyRehookWindowClasses": "TscShellContainerClass"
            }
            """;

        ConfigLoadResult nonArrayResult = ConfigLoader.LoadFromJson(nonArrayJson);
        Assert.False(nonArrayResult.IsSuccess);
        Assert.Contains(nonArrayResult.Errors, e => e.Contains("hotkeyRehookWindowClasses", StringComparison.Ordinal));
    }
}
