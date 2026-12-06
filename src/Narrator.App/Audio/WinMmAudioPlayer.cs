using System.Diagnostics;
using System.Runtime.InteropServices;
using Narrator.Core.Diagnostics;
using Narrator.Core.Playback;

namespace Narrator.App.Audio;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormatEx
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SamplesPerSec;
    public uint AvgBytesPerSec;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort CbSize;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WaveHdr
{
    public IntPtr Data;
    public uint BufferLength;
    public uint BytesRecorded;
    public IntPtr User;
    public uint Flags;
    public uint Loops;
    public IntPtr Next;
    public IntPtr Reserved;
}

internal unsafe interface IWinMmWaveOut
{
    uint Open(out IntPtr phwo, uint deviceId, ref WaveFormatEx format, IntPtr callbackEventHandle, uint flags);
    uint PrepareHeader(IntPtr hwo, WaveHdr* header, uint headerSize);
    uint Write(IntPtr hwo, WaveHdr* header, uint headerSize);
    uint Reset(IntPtr hwo);
    uint UnprepareHeader(IntPtr hwo, WaveHdr* header, uint headerSize);
    uint Close(IntPtr hwo);
}

internal sealed unsafe partial class NativeWinMmWaveOut : IWinMmWaveOut
{
    public static NativeWinMmWaveOut Instance { get; } = new();

    private NativeWinMmWaveOut()
    {
    }

    public uint Open(out IntPtr phwo, uint deviceId, ref WaveFormatEx format, IntPtr callbackEventHandle, uint flags)
        => WaveOutOpen(out phwo, deviceId, ref format, callbackEventHandle, IntPtr.Zero, flags);

    public uint PrepareHeader(IntPtr hwo, WaveHdr* header, uint headerSize)
        => WaveOutPrepareHeader(hwo, header, headerSize);

    public uint Write(IntPtr hwo, WaveHdr* header, uint headerSize)
        => WaveOutWrite(hwo, header, headerSize);

    public uint Reset(IntPtr hwo)
        => WaveOutReset(hwo);

    public uint UnprepareHeader(IntPtr hwo, WaveHdr* header, uint headerSize)
        => WaveOutUnprepareHeader(hwo, header, headerSize);

    public uint Close(IntPtr hwo)
        => WaveOutClose(hwo);

    [LibraryImport("winmm.dll", EntryPoint = "waveOutOpen")]
    private static partial uint WaveOutOpen(
        out IntPtr phwo,
        uint uDeviceID,
        ref WaveFormatEx pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [LibraryImport("winmm.dll", EntryPoint = "waveOutPrepareHeader")]
    private static partial uint WaveOutPrepareHeader(IntPtr hwo, WaveHdr* pwh, uint cbwh);

    [LibraryImport("winmm.dll", EntryPoint = "waveOutWrite")]
    private static partial uint WaveOutWrite(IntPtr hwo, WaveHdr* pwh, uint cbwh);

    [LibraryImport("winmm.dll", EntryPoint = "waveOutReset")]
    private static partial uint WaveOutReset(IntPtr hwo);

    [LibraryImport("winmm.dll", EntryPoint = "waveOutUnprepareHeader")]
    private static partial uint WaveOutUnprepareHeader(IntPtr hwo, WaveHdr* pwh, uint cbwh);

    [LibraryImport("winmm.dll", EntryPoint = "waveOutClose")]
    private static partial uint WaveOutClose(IntPtr hwo);
}

public sealed class WinMmAudioPlayer : IAudioPlayer
{
    internal const uint WhdrDone = 0x00000001;
    internal const uint MmSysErrNoError = 0;
    internal const uint WavErrStillPlaying = 33;

    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint CallbackEvent = 0x00050000;
    private static readonly TimeSpan DefaultDrainWait = TimeSpan.FromSeconds(1);

    private readonly IWinMmWaveOut _waveOut;
    private readonly IAppLogger _logger;
    private readonly TimeSpan _drainWait;
    private readonly Action? _beforeWriteHook;

    public WinMmAudioPlayer(IAppLogger? logger = null)
        : this(NativeWinMmWaveOut.Instance, logger ?? NullAppLogger.Instance, DefaultDrainWait, beforeWriteHook: null)
    {
    }

    internal WinMmAudioPlayer(
        IWinMmWaveOut waveOut,
        IAppLogger? logger = null,
        TimeSpan? drainWait = null,
        Action? beforeWriteHook = null)
    {
        _waveOut = waveOut ?? throw new ArgumentNullException(nameof(waveOut));
        _logger = logger ?? NullAppLogger.Instance;
        _drainWait = drainWait ?? DefaultDrainWait;
        _beforeWriteHook = beforeWriteHook;
    }

    internal int RetainedNativeResourceCountForTests => Volatile.Read(ref _retainedNativeResourceCount);
    private int _retainedNativeResourceCount;

    public bool CanPlayWav(byte[] wavData)
    {
        return wavData is not null && WavPcmParser.TryParse(wavData, out _);
    }

    public Task<bool> PlayWavAsync(byte[] wavData, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wavData);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        if (!WavPcmParser.TryParse(wavData, out WavPcmInfo info))
        {
            throw new InvalidOperationException("Cached audio payload is not a valid PCM WAV buffer.");
        }

        return Task.Factory.StartNew(
            () => PlayBlocking(wavData, info, cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private unsafe bool PlayBlocking(byte[] wavData, WavPcmInfo info, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var format = new WaveFormatEx
        {
            FormatTag = 1,
            Channels = info.Channels,
            SamplesPerSec = info.SamplesPerSec,
            AvgBytesPerSec = info.AvgBytesPerSec,
            BlockAlign = info.BlockAlign,
            BitsPerSample = info.BitsPerSample,
            CbSize = 0,
        };

        var doneEvent = new AutoResetEvent(false);
        bool eventRefAdded = false;
        IntPtr hWaveOut = IntPtr.Zero;
        GCHandle dataPin = default;
        WaveHdr* headerPtr = null;
        bool prepared = false;
        bool submitted = false;
        bool canceled = false;
        bool retainNativeResources = false;

        try
        {
            doneEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);
            uint openResult = _waveOut.Open(
                out hWaveOut,
                WaveMapper,
                ref format,
                doneEvent.SafeWaitHandle.DangerousGetHandle(),
                CallbackEvent);

            if (openResult != MmSysErrNoError)
            {
                throw new InvalidOperationException($"WinMM waveOutOpen failed with error code {openResult}.");
            }

            dataPin = GCHandle.Alloc(wavData, GCHandleType.Pinned);
            headerPtr = (WaveHdr*)NativeMemory.AllocZeroed((nuint)sizeof(WaveHdr));
            headerPtr->Data = dataPin.AddrOfPinnedObject() + info.DataOffset;
            headerPtr->BufferLength = (uint)info.DataSize;

            uint prepareResult = _waveOut.PrepareHeader(hWaveOut, headerPtr, (uint)sizeof(WaveHdr));
            if (prepareResult != MmSysErrNoError)
            {
                throw new InvalidOperationException($"WinMM waveOutPrepareHeader failed with error code {prepareResult}.");
            }

            prepared = true;

            _beforeWriteHook?.Invoke();

            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            uint writeResult = _waveOut.Write(hWaveOut, headerPtr, (uint)sizeof(WaveHdr));
            if (writeResult != MmSysErrNoError)
            {
                throw new InvalidOperationException($"WinMM waveOutWrite failed with error code {writeResult}.");
            }

            submitted = true;

            WaitHandle[] waitHandles = [doneEvent, cancellationToken.WaitHandle];
            while ((Volatile.Read(ref headerPtr->Flags) & WhdrDone) == 0)
            {
                int signaled = WaitHandle.WaitAny(waitHandles);
                if (signaled == 1)
                {
                    canceled = true;
                    _ = _waveOut.Reset(hWaveOut);
                    WaitForHeaderDone(headerPtr, doneEvent);
                    break;
                }
            }

            return !canceled && !cancellationToken.IsCancellationRequested;
        }
        finally
        {
            if (hWaveOut != IntPtr.Zero)
            {
                bool headerStillInUse = false;

                if (prepared && headerPtr is not null)
                {
                    // Only reset/wait for WHDR_DONE if the header was actually submitted to WinMM.
                    if (submitted && (Volatile.Read(ref headerPtr->Flags) & WhdrDone) == 0)
                    {
                        _ = _waveOut.Reset(hWaveOut);
                        WaitForHeaderDone(headerPtr, doneEvent);
                    }

                    uint unprepareResult = _waveOut.UnprepareHeader(hWaveOut, headerPtr, (uint)sizeof(WaveHdr));
                    if (unprepareResult == WavErrStillPlaying)
                    {
                        _ = _waveOut.Reset(hWaveOut);
                        WaitForHeaderDone(headerPtr, doneEvent);
                        unprepareResult = _waveOut.UnprepareHeader(hWaveOut, headerPtr, (uint)sizeof(WaveHdr));
                    }

                    if (unprepareResult != MmSysErrNoError)
                    {
                        headerStillInUse = true;
                        retainNativeResources = true;
                        _logger.Error($"WinMM waveOutUnprepareHeader failed with error code {unprepareResult}; retaining native audio buffers to avoid use-after-free.");
                    }
                }

                if (!headerStillInUse)
                {
                    uint closeResult = _waveOut.Close(hWaveOut);
                    if (closeResult == WavErrStillPlaying)
                    {
                        _ = _waveOut.Reset(hWaveOut);
                        closeResult = _waveOut.Close(hWaveOut);
                    }

                    if (closeResult != MmSysErrNoError)
                    {
                        retainNativeResources = true;
                        _logger.Error($"WinMM waveOutClose failed with error code {closeResult}; retaining callback event handle.");
                    }
                }
            }

            if (retainNativeResources)
            {
                Interlocked.Increment(ref _retainedNativeResourceCount);
            }
            else
            {
                if (headerPtr is not null)
                {
                    NativeMemory.Free(headerPtr);
                }

                if (dataPin.IsAllocated)
                {
                    dataPin.Free();
                }

                if (eventRefAdded)
                {
                    doneEvent.SafeWaitHandle.DangerousRelease();
                }

                doneEvent.Dispose();
            }
        }
    }

    private unsafe void WaitForHeaderDone(WaveHdr* headerPtr, AutoResetEvent doneEvent)
    {
        var sw = Stopwatch.StartNew();
        while ((Volatile.Read(ref headerPtr->Flags) & WhdrDone) == 0 && sw.Elapsed < _drainWait)
        {
            int remainingMs = (int)Math.Ceiling((_drainWait - sw.Elapsed).TotalMilliseconds);
            if (remainingMs <= 0)
            {
                break;
            }

            doneEvent.WaitOne(Math.Min(20, remainingMs));
        }
    }
}
