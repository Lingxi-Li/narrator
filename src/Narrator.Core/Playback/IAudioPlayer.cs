namespace Narrator.Core.Playback;

public interface IAudioPlayer
{
    bool CanPlayWav(byte[] wavData);
    Task<bool> PlayWavAsync(byte[] wavData, CancellationToken cancellationToken);
}
