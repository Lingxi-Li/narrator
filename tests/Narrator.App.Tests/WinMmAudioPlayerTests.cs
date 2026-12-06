using System.Diagnostics;
using System.Text;
using Narrator.App.Audio;
using Xunit;

namespace Narrator.App.Tests;

public sealed class WinMmAudioPlayerTests
{
    private static byte[] CreateSilentPcmWav(int durationMs, int sampleRate = 16000, bool includeCbSize = false)
    {
        int pcmBytesCount = (sampleRate * 2 * durationMs) / 1000;
        if ((pcmBytesCount & 1) != 0)
        {
            pcmBytesCount++;
        }

        byte[] pcm = new byte[pcmBytesCount];
        int fmtSize = includeCbSize ? 18 : 16;

        using var ms = new MemoryStream(28 + fmtSize + pcm.Length);
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write("RIFF"u8);
            bw.Write(20 + fmtSize + pcm.Length);
            bw.Write("WAVE"u8);
            bw.Write("fmt "u8);
            bw.Write(fmtSize);
            bw.Write((ushort)1); // PCM
            bw.Write((ushort)1); // Mono
            bw.Write((uint)sampleRate);
            bw.Write((uint)(sampleRate * 2));
            bw.Write((ushort)2);
            bw.Write((ushort)16);
            if (includeCbSize)
            {
                bw.Write((ushort)0);
            }

            bw.Write("data"u8);
            bw.Write(pcm.Length);
            bw.Write(pcm);
        }

        return ms.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WavPcmParser_Valid44And46ByteHeaders_ParsesCleanly(bool includeCbSize)
    {
        byte[] wav = CreateSilentPcmWav(durationMs: 100, includeCbSize: includeCbSize);

        bool ok = WavPcmParser.TryParse(wav, out WavPcmInfo info);

        Assert.True(ok);
        Assert.Equal((ushort)1, info.Channels);
        Assert.Equal(16000u, info.SamplesPerSec);
        Assert.Equal((ushort)16, info.BitsPerSample);
        Assert.Equal(includeCbSize ? 46 : 44, info.DataOffset);
        Assert.Equal(3200, info.DataSize);
    }

    [Fact]
    public void WavPcmParser_InvalidPayloads_ReturnsFalse()
    {
        Assert.False(WavPcmParser.TryParse([], out _));
        Assert.False(WavPcmParser.TryParse(Encoding.ASCII.GetBytes("NOT_A_WAV_FILE_AT_ALL_01234567890123456789012345"), out _));

        // Corrupt format tag to non-PCM (IEEE float = 3).
        byte[] nonPcm = CreateSilentPcmWav(100);
        nonPcm[20] = 3;
        Assert.False(WavPcmParser.TryParse(nonPcm, out _));

        // Truncated data payload.
        byte[] truncated = CreateSilentPcmWav(100)[..^10];
        Assert.False(WavPcmParser.TryParse(truncated, out _));

        // Declared RIFF size exceeds actual buffer length.
        byte[] badRiffSize = CreateSilentPcmWav(100);
        BitConverter.GetBytes(badRiffSize.Length + 100).CopyTo(badRiffSize, 4);
        Assert.False(WavPcmParser.TryParse(badRiffSize, out _));

        // Missing odd-chunk pad byte before data chunk.
        byte[] missingPad = BuildCustomRiff(
            ("JUNK", [1, 2, 3], false),
            ("fmt ", CreateFmtPayload(16000), true),
            ("data", new byte[320], true));
        Assert.False(WavPcmParser.TryParse(missingPad, out _));

        // Valid odd-size JUNK chunk WITH pad byte parses cleanly.
        byte[] validOddChunk = BuildCustomRiff(
            ("JUNK", [1, 2, 3], true),
            ("fmt ", CreateFmtPayload(16000), true),
            ("data", new byte[320], true));
        Assert.True(WavPcmParser.TryParse(validOddChunk, out _));

        // Duplicate fmt or duplicate data chunks are rejected.
        byte[] duplicateFmt = BuildCustomRiff(
            ("fmt ", CreateFmtPayload(16000), true),
            ("fmt ", CreateFmtPayload(16000), true),
            ("data", new byte[320], true));
        Assert.False(WavPcmParser.TryParse(duplicateFmt, out _));

        byte[] duplicateData = BuildCustomRiff(
            ("fmt ", CreateFmtPayload(16000), true),
            ("data", new byte[160], true),
            ("data", new byte[160], true));
        Assert.False(WavPcmParser.TryParse(duplicateData, out _));
    }

    [Fact]
    public async Task PlayWavAsync_CanceledBetweenPrepareAndWrite_SkipsResetAndDrainWait()
    {
        using var cts = new CancellationTokenSource();
        var fakeWinMm = new FakeWinMmWaveOut();
        var player = new WinMmAudioPlayer(
            fakeWinMm,
            drainWait: TimeSpan.FromSeconds(5),
            beforeWriteHook: () => cts.Cancel());

        var sw = Stopwatch.StartNew();
        bool completed = await player.PlayWavAsync(CreateSilentPcmWav(100), cts.Token).WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        Assert.False(completed);
        Assert.Equal(0, fakeWinMm.WriteCalls);
        Assert.Equal(0, fakeWinMm.ResetCalls);
        Assert.Equal(1, fakeWinMm.UnprepareCalls);
        Assert.Equal(1, fakeWinMm.CloseCalls);
        Assert.Equal(0, player.RetainedNativeResourceCountForTests);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Pre-write cancellation should not wait for drain; took {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task PlayWavAsync_WhenUnprepareStaysStillPlaying_RetainsNativeResourcesAndSkipsClose()
    {
        var fakeWinMm = new FakeWinMmWaveOut
        {
            UnprepareResult = WinMmAudioPlayer.WavErrStillPlaying,
            MarkDoneOnWrite = true,
        };
        var player = new WinMmAudioPlayer(fakeWinMm, drainWait: TimeSpan.FromMilliseconds(25));

        bool completed = await player.PlayWavAsync(CreateSilentPcmWav(100), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(completed);
        Assert.Equal(2, fakeWinMm.UnprepareCalls);
        Assert.Equal(0, fakeWinMm.CloseCalls);
        Assert.Equal(1, player.RetainedNativeResourceCountForTests);
    }

    private static byte[] CreateFmtPayload(int sampleRate)
    {
        using var ms = new MemoryStream(16);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((ushort)1);
        bw.Write((ushort)1);
        bw.Write((uint)sampleRate);
        bw.Write((uint)(sampleRate * 2));
        bw.Write((ushort)2);
        bw.Write((ushort)16);
        return ms.ToArray();
    }

    private static byte[] BuildCustomRiff(params (string Id, byte[] Payload, bool IncludeOddPad)[] chunks)
    {
        using var body = new MemoryStream();
        using (var bw = new BinaryWriter(body, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write("WAVE"u8);
            foreach (var (id, payload, includeOddPad) in chunks)
            {
                bw.Write(Encoding.ASCII.GetBytes(id));
                bw.Write((uint)payload.Length);
                bw.Write(payload);
                if ((payload.Length & 1) == 1 && includeOddPad)
                {
                    bw.Write((byte)0);
                }
            }
        }

        byte[] bodyBytes = body.ToArray();
        using var riff = new MemoryStream(8 + bodyBytes.Length);
        using (var bw = new BinaryWriter(riff, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write("RIFF"u8);
            bw.Write((uint)bodyBytes.Length);
            bw.Write(bodyBytes);
        }

        return riff.ToArray();
    }

    private sealed unsafe class FakeWinMmWaveOut : IWinMmWaveOut
    {
        public uint UnprepareResult { get; init; } = WinMmAudioPlayer.MmSysErrNoError;
        public bool MarkDoneOnWrite { get; init; }

        public int WriteCalls { get; private set; }
        public int ResetCalls { get; private set; }
        public int UnprepareCalls { get; private set; }
        public int CloseCalls { get; private set; }

        public uint Open(out IntPtr phwo, uint deviceId, ref WaveFormatEx format, IntPtr callbackEventHandle, uint flags)
        {
            phwo = new IntPtr(1);
            return WinMmAudioPlayer.MmSysErrNoError;
        }

        public uint PrepareHeader(IntPtr hwo, WaveHdr* header, uint headerSize) => WinMmAudioPlayer.MmSysErrNoError;

        public uint Write(IntPtr hwo, WaveHdr* header, uint headerSize)
        {
            WriteCalls++;
            if (MarkDoneOnWrite)
            {
                header->Flags |= WinMmAudioPlayer.WhdrDone;
            }

            return WinMmAudioPlayer.MmSysErrNoError;
        }

        public uint Reset(IntPtr hwo)
        {
            ResetCalls++;
            return WinMmAudioPlayer.MmSysErrNoError;
        }

        public uint UnprepareHeader(IntPtr hwo, WaveHdr* header, uint headerSize)
        {
            UnprepareCalls++;
            return UnprepareResult;
        }

        public uint Close(IntPtr hwo)
        {
            CloseCalls++;
            return WinMmAudioPlayer.MmSysErrNoError;
        }
    }

    [Fact]
    public async Task PlayWavAsync_ShortSilentWavCompletes_AndLongWavCancelsImmediately()
    {
        var player = new WinMmAudioPlayer();
        byte[] shortWav = CreateSilentPcmWav(durationMs: 120, includeCbSize: true);
        Assert.True(player.CanPlayWav(shortWav));

        bool completed = await player.PlayWavAsync(shortWav, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(completed);

        byte[] longWav = CreateSilentPcmWav(durationMs: 2500, includeCbSize: true);
        using var cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        Task<bool> playTask = player.PlayWavAsync(longWav, cts.Token);

        await Task.Delay(150);
        long cancelAtMs = sw.ElapsedMilliseconds;
        cts.Cancel();

        bool completedLong = await playTask.WaitAsync(TimeSpan.FromSeconds(5));
        long stopLatencyMs = sw.ElapsedMilliseconds - cancelAtMs;

        Assert.False(completedLong);
        Assert.True(stopLatencyMs < 500, $"Expected instant WinMM waveOutReset stop, took {stopLatencyMs}ms.");
    }
}
