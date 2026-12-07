namespace Narrator.Core.Playback;

public interface ISpeechEngine : IDisposable
{
    int TotalResourceCount { get; }
    int AvailableResourceCount { get; }
    void Preconnect();
    void BeginUtterance();
    Task<SpeechChunkResult> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken);
    Task StopAsync();
}
