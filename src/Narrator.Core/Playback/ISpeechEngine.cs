namespace Narrator.Core.Playback;

public interface ISpeechEngine : IDisposable
{
    Task<SpeechSynthesisOutcome> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken);
    Task StopAsync();
}
