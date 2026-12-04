using System.Text.RegularExpressions;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Narrator.Core.TextProcessing;
using Xunit;

namespace Narrator.Core.Tests;

public sealed class TextProcessingPipelineTests
{
    private static IReadOnlyList<CompiledTextRule> LoadExampleRules()
    {
        string examplePath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Narrator.App", "config.example.json"));
        string json = File.ReadAllText(examplePath).Replace(AppConfig.PlaceholderKey, "unit-test-key");
        ConfigLoadResult result = ConfigLoader.LoadFromJson(json);
        Assert.True(result.IsSuccess, string.Join("; ", result.Errors));
        return result.Config!.TextRules;
    }

    [Fact]
    public void Process_DefaultMarkdownRules_CleanLinksEmphasisAndPronunciation()
    {
        IReadOnlyList<CompiledTextRule> rules = LoadExampleRules();

        const string input = """
            ## Heading Title

            Read [the docs](https://example.com/a_(b)) and [empty link]() and ![diagram alt](https://example.com/pic.png).
            Keep `inline_code`, snake_case_name, \*literal\*, ***bold italic***, **bold**, __also bold__, ~~struck~~, *italic*, and _em_.
            Use SAPI with care.

            ```csharp
            var hidden = 42;
            ```
            """;

        string? processed = TextProcessingPipeline.Process(input, rules);

        Assert.NotNull(processed);
        Assert.Contains("Heading Title", processed);
        Assert.DoesNotContain("##", processed);
        Assert.Contains("Read the docs and empty link and diagram alt.", processed);
        Assert.DoesNotContain("https://example.com", processed);
        Assert.Contains("Keep inline_code, snake_case_name, \\*literal\\*, bold italic, bold, also bold, struck, italic, and em.", processed);
        Assert.Contains("Use S A P I with care.", processed);
        Assert.DoesNotContain("var hidden", processed);
    }

    [Fact]
    public void Process_EmptyWhitespaceControlOnlyOrEmptiedAfterRules_ReturnsNull()
    {
        IReadOnlyList<CompiledTextRule> rules = LoadExampleRules();

        Assert.Null(TextProcessingPipeline.Process(null, rules));
        Assert.Null(TextProcessingPipeline.Process("", rules));
        Assert.Null(TextProcessingPipeline.Process("   \t\r\n  ", rules));
        Assert.Null(TextProcessingPipeline.Process("\u0001\u0002\uFFFE", rules));
        Assert.Null(TextProcessingPipeline.Process("```python\nprint(1)\n```", rules));
    }

    [Fact]
    public void Process_LiteralAndOrderedRules_RespectCaseAndOrder()
    {
        const string json = """
            {
              "azureSpeech": { "key": "test-key", "region": "eastus" },
              "textProcessing": {
                "rules": [
                  { "name": "Disabled", "pattern": "foo", "replacement": "NO", "enabled": false },
                  { "name": "First", "pattern": "foo", "replacement": "bar", "isRegex": false, "ignoreCase": true },
                  { "name": "Second", "pattern": "bar", "replacement": "baz", "isRegex": false, "ignoreCase": false }
                ]
              }
            }
            """;

        ConfigLoadResult loaded = ConfigLoader.LoadFromJson(json);
        Assert.True(loaded.IsSuccess);

        string? processed = TextProcessingPipeline.Process("FOO BAR", loaded.Config!.TextRules);
        Assert.Equal("baz BAR", processed);
    }

    [Fact]
    public void Process_RegexTimeout_LogsWarningAndSkipsRuleWithoutThrowing()
    {
        var logger = new RecordingLogger();
        var catastrophicRule = new CompiledTextRule
        {
            Name = "Catastrophic",
            Pattern = "(a+)+$",
            Replacement = "X",
            IsRegex = true,
            IgnoreCase = false,
            CompiledRegex = new Regex("(a+)+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(5)),
        };

        string adversarial = new string('a', 40) + "!";
        string? processed = TextProcessingPipeline.Process(adversarial, [catastrophicRule], logger);

        Assert.Equal(adversarial, processed);
        Assert.Contains(logger.Warnings, w => w.Contains("Catastrophic", StringComparison.Ordinal));
    }

    private sealed class RecordingLogger : IAppLogger
    {
        public List<string> Warnings { get; } = [];
        public void Info(string message) { }
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message, Exception? exception = null) { }
    }
}
