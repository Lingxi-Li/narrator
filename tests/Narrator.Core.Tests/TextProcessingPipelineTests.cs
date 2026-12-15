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
    public void Process_DefaultMarkdownRules_CleanStructureAndInlineMarkup()
    {
        IReadOnlyList<CompiledTextRule> rules = LoadExampleRules();

        const string input = """
            ## Heading Title

            > Quoted **highlight**
            > - [x] Completed task item
            - **Bullet point**: keep -flag and a > b and >50% intact.

            | Column A | Column B |
            | :--- | ---: |
            | Value 1 | Value 2 |

            ---

            Read [the docs](https://example.com/a_(b)) and [empty link]() and ![diagram alt](https://example.com/pic.png).
            Keep `inline_code`, snake_case_name, \*literal\*, ***bold italic***, **bold**, __also bold__, ~~struck~~, *italic*, and _em_.
            Speak `<prosody>`, <region>, and Task<string> without angle brackets, while keeping a < b && c > d and \<tag\> literal.
            """;

        string? processed = TextProcessingPipeline.Process(input, rules);

        Assert.NotNull(processed);
        Assert.Contains("Heading Title", processed);
        Assert.DoesNotContain("##", processed);
        Assert.Contains("Quoted highlight", processed);
        Assert.DoesNotContain("> Quoted", processed);
        Assert.Contains("Completed task item", processed);
        Assert.DoesNotContain("[x]", processed);
        Assert.Contains("Bullet point: keep -flag and a > b and >50% intact.", processed);
        Assert.DoesNotContain("- **Bullet", processed);
        Assert.Contains("Column A | Column B", processed);
        Assert.Contains("Value 1 | Value 2", processed);
        Assert.DoesNotContain("| :---", processed);
        Assert.DoesNotContain("---", processed);
        Assert.Contains("Read the docs and empty link and diagram alt.", processed);
        Assert.DoesNotContain("https://example.com", processed);
        Assert.Contains("Keep inline_code, snake_case_name, \\*literal\\*, bold italic, bold, also bold, struck, italic, and em.", processed);
        Assert.Contains("Speak prosody, region, and Task string without angle brackets, while keeping a < b && c > d and \\<tag\\> literal.", processed);
    }

    [Fact]
    public void Process_InvisibleFormatChars_StrippedBeforeRulesAndReturnsNullIfOnlyInvisible()
    {
        IReadOnlyList<CompiledTextRule> rules = LoadExampleRules();

        Assert.Null(TextProcessingPipeline.Process("\uFEFF\u200B\u00AD\u2060", rules));

        string? processed = TextProcessingPipeline.Process("\uFEFF## Heading\n\u200B- **Item\u00AD**", rules);
        Assert.Equal("Heading\nItem", processed);

        // Block-level Markdown structure runs before inline rules, so inline '#' markers inside code/links/images stay literal.
        string? inlineHashes = TextProcessingPipeline.Process("`## code`\n[## label](https://example.com)\n![## alt](https://example.com/a.png)", rules);
        Assert.Equal("## code\n## label\n## alt", inlineHashes);
    }

    [Fact]
    public void Process_DefaultMarkdownRules_PreserveLiteralPipesAndHandleWhitespaceHeavyInputWithoutTimeout()
    {
        IReadOnlyList<CompiledTextRule> rules = LoadExampleRules();
        var logger = new RecordingLogger();

        const string pipeEdgeCases = "\\| literal \\|\n|x| > |y|\n| a \\|";
        string? processedPipes = TextProcessingPipeline.Process(pipeEdgeCases, rules, logger);
        Assert.Equal(pipeEdgeCases, processedPipes);
        Assert.Empty(logger.Warnings);

        string whitespaceHeavy = "| " + new string(' ', 50_000) + "x\n" + new string(' ', 50_000) + "y";
        string? processedWhitespace = TextProcessingPipeline.Process(whitespaceHeavy, rules, logger);
        Assert.Equal("| x\ny", processedWhitespace);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public void Process_EmptyWhitespaceControlOnlyOrEmptiedAfterRules_ReturnsNull()
    {
        IReadOnlyList<CompiledTextRule> rules = LoadExampleRules();

        Assert.Null(TextProcessingPipeline.Process(null, rules));
        Assert.Null(TextProcessingPipeline.Process("", rules));
        Assert.Null(TextProcessingPipeline.Process("   \t\r\n  ", rules));
        Assert.Null(TextProcessingPipeline.Process("\u0001\u0002\uFFFE", rules));
        Assert.Null(TextProcessingPipeline.Process("---\n> \n| --- | --- |", rules));
    }

    [Fact]
    public void Process_RemovesWrappingQuotesAfterMarkdownAndXmlCleanup()
    {
        const string input = "\u0001**\u201C\u4F60\u597D\u3002\u201D**\u0002";

        Assert.Equal("\u4F60\u597D\u3002", TextProcessingPipeline.Process(input, LoadExampleRules()));
    }

    [Theory]
    [InlineData("\u2500\u2500\u2500 \u4F60\u597D \u2500\u2500\u2500", "\u4F60\u597D")]
    [InlineData("\u2022 \u300C \u201C-50%\u201D \u300D\n\u2501", "-50%")]
    [InlineData("\"\u4F60\u786E\u5B9A\uFF1F\"", "\u4F60\u786E\u5B9A\uFF1F")]
    [InlineData("\u2500C++", "C++")]
    [InlineData(".NET and C# \u2500", ".NET and C#")]
    [InlineData("\u2500 % \u2500", "%")]
    [InlineData("\u2500\U00020000!\U0001F469\u200D\U0001F4BB\u2500", "\U00020000!\U0001F469\u200D\U0001F4BB")]
    [InlineData("\u2500 \"one\" and \"two\" \u2500", "\"one\" and \"two\"")]
    [InlineData("\u2500 \u201CWait\u201D!", "\u201CWait\u201D!")]
    [InlineData("\u2500 5'10\"", "5'10\"")]
    public void Process_TrimsOnlyOuterDecorationsAndPreservesMeaningfulEdges(string input, string expected)
    {
        Assert.Equal(expected, TextProcessingPipeline.Process(input, []));
    }

    [Fact]
    public void Process_LiteralAndOrderedRules_RespectCaseAndOrder()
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
                    "name": "Disabled Group",
                    "description": "Should be skipped completely.",
                    "enabled": false,
                    "rules": [
                      { "name": "DisabledGroupRule", "pattern": "FOO", "replacement": "WRONG" }
                    ]
                  },
                  {
                    "name": "Group 1",
                    "description": "Case-insensitive foo to bar, then bar to qux within the same group.",
                    "rules": [
                      { "name": "Disabled", "pattern": "foo", "replacement": "NO", "enabled": false },
                      { "name": "First", "pattern": "foo", "replacement": "bar", "isRegex": false, "ignoreCase": true },
                      { "name": "SecondInGroup1", "pattern": "bar", "replacement": "qux", "isRegex": false, "ignoreCase": false }
                    ]
                  },
                  {
                    "name": "Group 2",
                    "description": "Cross-group handoff from qux to baz.",
                    "rules": [
                      { "name": "ThirdInGroup2", "pattern": "qux", "replacement": "baz", "isRegex": false, "ignoreCase": false }
                    ]
                  }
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
            GroupName = "PerfGroup",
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
        Assert.Contains(logger.Warnings, w => w.Contains("PerfGroup", StringComparison.Ordinal) && w.Contains("Catastrophic", StringComparison.Ordinal));
    }

    private sealed class RecordingLogger : IAppLogger
    {
        public List<string> Warnings { get; } = [];
        public void Info(string message) { }
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message, Exception? exception = null) { }
    }
}
