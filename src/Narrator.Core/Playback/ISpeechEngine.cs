namespace Narrator.Core.Playback;

public interface ISpeechEngine : IDisposable
{
    string? ActiveFallbackResourceName { get; }
    void Preconnect();
    Task<SpeechChunkResult> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken);
    Task StopAsync();
}
