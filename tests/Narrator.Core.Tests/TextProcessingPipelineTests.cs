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
    public void Process_PreservesHeadingAndListBoundariesWhenStrippingMarkdown()
    {
        IReadOnlyList<CompiledTextRule> rules = LoadExampleRules();

        Assert.Equal("\u4F60\u786E\u5B9A\uFF1F\u5F53\u7136\uFF01",
            TextProcessingPipeline.Process("\u4F60\u786E\u5B9A\uFF1F\n\n---\n\n**\u5F53\u7136\uFF01**", rules));
        Assert.Equal("\u7ED3\u8BBA\u3002\u5EFA\u8BAE\u4E0A\u7EBF\u3002",
            TextProcessingPipeline.Process("## \u7ED3\u8BBA\n\n\u5EFA\u8BAE\u4E0A\u7EBF\u3002", rules));
        Assert.Equal("\u82F9\u679C\u3002\u9999\u8549\u3002\u6A58\u5B50",
            TextProcessingPipeline.Process("- \u82F9\u679C\n- \u9999\u8549\n- \u6A58\u5B50", rules));
        Assert.Equal("Intro. Next steps. Check this first. Then ship!",
            TextProcessingPipeline.Process("Intro\n## **Next steps**\nCheck this\nfirst\n- Then ship!", rules));
        Assert.Equal("Tasks: write tests. Run them?",
            TextProcessingPipeline.Process("> Tasks:\n> - [x] write tests\n> - [ ] Run them?", rules));
        Assert.Equal("Read(). Write()",
            TextProcessingPipeline.Process("- Read()\n- Write()", rules));
        Assert.Equal("1. Read the docs. 2. Edit",
            TextProcessingPipeline.Process("1. Read the\n   docs\n2. Edit", rules));
        Assert.Equal("A | B. C | D",
            TextProcessingPipeline.Process("| A | B |\n| C | D |", rules));
    }

    [Theory]
    [InlineData("\u4F60\u597D\u3002\n\n\u518D\u89C1\u3002", "\u4F60\u597D\u3002\u518D\u89C1\u3002")]
    [InlineData("\u8FD9\u662F\u4E00\u4E2A\n\u5B8C\u6574\u7684\u53E5\u5B50\u3002", "\u8FD9\u662F\u4E00\u4E2A\u5B8C\u6574\u7684\u53E5\u5B50\u3002")]
    [InlineData("Hello.\n\nWorld.", "Hello. World.")]
    [InlineData("Hello.\n\n\u4F60\u597D\u3002", "Hello. \u4F60\u597D\u3002")]
    [InlineData("First \r\n \t\r\n\r\n Second\rline", "First. Second line")]
    [InlineData("First\u2029Second\u2028line", "First. Second line")]
    [InlineData("Before\n\u2500\u2500\u2500\nAfter", "Before. After")]
    [InlineData("\u597D\u7684\n\n\uFF01\n\u4E0B\u4E00\u4E2A", "\u597D\u7684\uFF01\u4E0B\u4E00\u4E2A")]
    [InlineData("He asked, \"Ready?\"\n\nYes!", "He asked, \"Ready?\" Yes!")]
    [InlineData("\u201C\u597D\uFF01\u201D\n\n\u8D70\u3002", "\u201C\u597D\uFF01\u201D\u8D70\u3002")]
    [InlineData("\U00020000\n\U00020001\n\n\U00020002", "\U00020000\U00020001\u3002\U00020002")]
    [InlineData("\u7528 Azure\nSpeech \u6717\u8BFB", "\u7528 Azure Speech \u6717\u8BFB")]
    public void Process_NormalizesParagraphsWithoutTurningSoftWrapsIntoSentences(string input, string expected)
    {
        Assert.Equal(expected, TextProcessingPipeline.Process(input, []));
    }

    [Fact]
    public void Process_NormalizesBreaksAfterMultilineReplacements()
    {
        var rule = new CompiledTextRule
        {
            GroupName = "Custom",
            Name = "Read section",
            Pattern = "## A\nB",
            Replacement = "First\n\nSecond",
            IsRegex = false,
            IgnoreCase = false,
        };

        Assert.Equal("First. Second", TextProcessingPipeline.Process("## A\r\nB", [rule]));
    }

    [Fact]
    public void Process_InvisibleFormatChars_StrippedBeforeRulesAndReturnsNullIfOnlyInvisible()
    {
        IReadOnlyList<CompiledTextRule> rules = LoadExampleRules();

        Assert.Null(TextProcessingPipeline.Process("\uFEFF\u200B\u00AD\u2060", rules));

        string? processed = TextProcessingPipeline.Process("\uFEFF## Heading\n\u200B- **Item\u00AD**", rules);
        Assert.Equal("Heading. Item", processed);

        // Block-level Markdown structure runs before inline rules, so inline '#' markers inside code/links/images stay literal.
        string? inlineHashes = TextProcessingPipeline.Process("`## code`\n[## label](https://example.com)\n![## alt](https://example.com/a.png)", rules);
        Assert.Equal("## code ## label ## alt", inlineHashes);
    }

    [Fact]
    public void Process_DefaultMarkdownRules_PreserveLiteralPipesAndHandleWhitespaceHeavyInputWithoutTimeout()
    {
        IReadOnlyList<CompiledTextRule> rules = LoadExampleRules();
        var logger = new RecordingLogger();

        const string pipeEdgeCases = "\\| literal \\|\n|x| > |y|\n| a \\|";
        string? processedPipes = TextProcessingPipeline.Process(pipeEdgeCases, rules, logger);
        Assert.Equal("\\| literal \\| |x| > |y| | a \\|", processedPipes);
        Assert.Empty(logger.Warnings);

        string whitespaceHeavy = "| " + new string(' ', 50_000) + "x\n" + new string(' ', 50_000) + "y";
        string? processedWhitespace = TextProcessingPipeline.Process(whitespaceHeavy, rules, logger);
        Assert.Equal("| x y", processedWhitespace);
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
