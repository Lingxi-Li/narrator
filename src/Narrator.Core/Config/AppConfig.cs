using System.Text.RegularExpressions;
using Narrator.Core.Hotkey;

namespace Narrator.Core.Config;

public sealed class AppConfig
{
    public const string DefaultVoiceName = "zh-CN-XiaoxiaoMultilingualNeural";
    public const string DefaultLanguage = "zh-CN";
    public const string DefaultHotkey = "Ctrl+Shift+;";
    public static readonly IReadOnlyList<string> DefaultHotkeyRehookWindowClasses = ["TscShellContainerClass"];
    public const string DefaultRate = "1.0";
    public const string DefaultPitch = "default";
    public const int DefaultCjkLatinBreakMs = 0;
    public const int DefaultMaxUtteranceDurationSeconds = 30;
    public const int DefaultMaxChunkLength = 2000;
    public const string PlaceholderKey = "YOUR_AZURE_SPEECH_KEY";

    public required AzureSpeechConfig AzureSpeech { get; init; }
    public required HotkeyChord Hotkey { get; init; }
    public IReadOnlyList<string> HotkeyRehookWindowClasses { get; init; } = DefaultHotkeyRehookWindowClasses;
    public required SsmlConfig Ssml { get; init; }
    public required IReadOnlyList<CompiledTextRule> TextRules { get; init; }
}

public sealed class AzureSpeechConfig
{
    public required IReadOnlyList<AzureSpeechResourceConfig> Resources { get; init; }
    public required string VoiceName { get; init; }
}

public sealed class AzureSpeechResourceConfig
{
    public required string Name { get; init; }
    public required string Key { get; init; }
    public required string Region { get; init; }
}

public sealed class SsmlConfig
{
    public required string Lang { get; init; }
    public required string Rate { get; init; }
    public required string Pitch { get; init; }
    public required double EffectiveRateMultiplier { get; init; }
    public required bool IsDefaultRate { get; init; }
    public required bool IsDefaultPitch { get; init; }
    public required int CjkLatinBreakMs { get; init; }
    public required int MaxUtteranceDurationSeconds { get; init; }
    public required int MaxChunkLength { get; init; }
}

public sealed class CompiledTextRule
{
    public string? GroupName { get; init; }
    public required string Name { get; init; }
    public required string Pattern { get; init; }
    public required string Replacement { get; init; }
    public required bool IsRegex { get; init; }
    public required bool IgnoreCase { get; init; }
    public Regex? CompiledRegex { get; init; }
}
