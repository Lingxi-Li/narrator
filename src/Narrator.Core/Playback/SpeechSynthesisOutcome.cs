namespace Narrator.Core.Playback;

public enum SpeechAlertKind
{
    None = 0,
    QuotaExceeded = 1,
    QuotaOrAccessDenied = 2,
    AuthenticationError = 3,
    RateOrQuotaLimited = 4,
}

public enum SpeechSynthesisOutcome
{
    Completed = 0,
    CanceledByUser = 1,
    Failed = 2,
    QuotaExceeded = 3,
    QuotaOrAccessDenied = 4,
    AuthenticationError = 5,
    RateOrQuotaLimited = 6,
}

public readonly record struct SpeechChunkResult(
    SpeechSynthesisOutcome Outcome,
    byte[]? AudioData = null);
