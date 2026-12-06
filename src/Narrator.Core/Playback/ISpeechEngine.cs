namespace Narrator.Core.Playback;

public interface ISpeechEngine : IDisposable
{
    void Preconnect();
    Task<SpeechChunkResult> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken);
    Task StopAsync();
}
