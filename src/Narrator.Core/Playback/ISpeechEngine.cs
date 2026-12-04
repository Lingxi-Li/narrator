namespace Narrator.Core.Playback;

public interface ISpeechEngine : IDisposable
{
    void Preconnect();
    Task<SpeechSynthesisOutcome> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken);
    Task StopAsync();
}
