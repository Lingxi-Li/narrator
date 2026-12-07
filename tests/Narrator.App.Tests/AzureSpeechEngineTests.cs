using Microsoft.CognitiveServices.Speech;
using Narrator.App.Speech;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Narrator.Core.Playback;
using Xunit;

namespace Narrator.App.Tests;

public sealed class AzureSpeechEngineTests
{
    [Fact]
    public async Task SpeakSsmlAsync_CanceledBeforeStart_NeverInvokesSynthesizer()
    {
        int speakCalls = 0;
        using var engine = new AzureSpeechEngine(
            () => new FakeSynthesizerAdapter(
                onSpeak: _ =>
                {
                    Interlocked.Increment(ref speakCalls);
                    return Task.FromResult(new SynthesizerCallResult(true, false, null));
                }),
            NullAppLogger.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak/>", cts.Token);

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
        Assert.Null(result.AudioData);
        Assert.Equal(0, speakCalls);
    }

    [Fact]
    public async Task SpeakSsmlAsync_CanceledBetweenAdmissionAndSdkStart_NeverInvokesSynthesizerOrStop()
    {
        int speakCalls = 0;
        int stopCalls = 0;
        using var cts = new CancellationTokenSource();

        using var engine = new AzureSpeechEngine(
            () => new FakeSynthesizerAdapter(
                onSpeak: _ =>
                {
                    Interlocked.Increment(ref speakCalls);
                    return Task.FromResult(new SynthesizerCallResult(true, false, null));
                },
                onStop: () =>
                {
                    Interlocked.Increment(ref stopCalls);
                    return Task.CompletedTask;
                }),
            NullAppLogger.Instance,
            beforeStartHook: () => cts.Cancel());

        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak/>", cts.Token);

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
        Assert.Null(result.AudioData);
        Assert.Equal(0, speakCalls);
        Assert.Equal(0, stopCalls);
    }

    [Fact]
    public async Task SpeakSsmlAsync_ConcurrentStop_CoalescesStopsAndDrainsBeforeReturning()
    {
        var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSpeak = new TaskCompletionSource<SynthesizerCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int stopCalls = 0;

        using var engine = new AzureSpeechEngine(
            () => new FakeSynthesizerAdapter(
                onSpeak: _ =>
                {
                    speakStarted.TrySetResult();
                    return finishSpeak.Task;
                },
                onStop: () =>
                {
                    Interlocked.Increment(ref stopCalls);
                    return finishStop.Task;
                }),
            NullAppLogger.Instance);

        using var cts = new CancellationTokenSource();
        Task<SpeechChunkResult> speakTask = engine.SpeakSsmlAsync("<speak/>", cts.Token);
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Trigger both cancellation token and explicit StopAsync concurrently; must coalesce to one SDK stop.
        cts.Cancel();
        Task explicitStop = engine.StopAsync();

        Assert.Equal(1, Volatile.Read(ref stopCalls));

        // Complete SpeakSsmlAsync while StopSpeakingAsync is still running -> SpeakSsmlAsync must wait for stop drain.
        finishSpeak.TrySetResult(new SynthesizerCallResult(Completed: false, Canceled: true, CancellationSummary: "Canceled"));
        await Task.Delay(50);
        Assert.False(speakTask.IsCompleted);

        finishStop.TrySetResult();
        SpeechChunkResult result = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        await explicitStop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
        Assert.Equal(1, Volatile.Read(ref stopCalls));
    }

    [Fact]
    public async Task SpeakSsmlAsync_NonUserFailure_DisposesFaultedSynthesizerAndRecreatesOnNextCall()
    {
        var createdAdapters = new List<FakeSynthesizerAdapter>();
        int callCount = 0;
        byte[] expectedWav = [1, 2, 3, 4];

        using var engine = new AzureSpeechEngine(
            () =>
            {
                var adapter = new FakeSynthesizerAdapter(
                    onSpeak: _ =>
                    {
                        int n = Interlocked.Increment(ref callCount);
                        return Task.FromResult(
                            n == 1
                                ? new SynthesizerCallResult(Completed: false, Canceled: true, CancellationSummary: "AuthFailure")
                                : new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null, AudioData: expectedWav));
                    });
                createdAdapters.Add(adapter);
                return adapter;
            },
            NullAppLogger.Instance);

        SpeechChunkResult first = await engine.SpeakSsmlAsync("<speak>1</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Failed, first.Outcome);
        Assert.Null(first.AudioData);
        Assert.Single(createdAdapters);
        Assert.True(createdAdapters[0].Disposed, "Faulted synthesizer should be disposed immediately after drain.");

        SpeechChunkResult second = await engine.SpeakSsmlAsync("<speak>2</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Completed, second.Outcome);
        Assert.Same(expectedWav, second.AudioData);
        Assert.Equal(2, createdAdapters.Count);
        Assert.False(createdAdapters[1].Disposed);
    }

    [Fact]
    public async Task Preconnect_OpensConnectionInBackground_AndIsIdempotentWhileConnected()
    {
        var openCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeSynthesizerAdapter? adapter = null;
        int openCalls = 0;

        using var engine = new AzureSpeechEngine(
            () =>
            {
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        Interlocked.Increment(ref openCalls);
                        openCalled.TrySetResult();
                    });
                return adapter;
            },
            NullAppLogger.Instance);

        engine.Preconnect();
        await openCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref openCalls));

        adapter!.RaiseConnected();
        engine.Preconnect();
        await Task.Delay(50);

        Assert.Equal(1, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task SpeakSsmlAsync_WhilePreconnectInFlight_WaitsForConnectedBeforeInvokingSdk()
    {
        var openCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var speakCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeSynthesizerAdapter? adapter = null;

        using var engine = new AzureSpeechEngine(
            () =>
            {
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () => openCalled.TrySetResult(),
                    onSpeak: _ =>
                    {
                        speakCalled.TrySetResult();
                        return Task.FromResult(new SynthesizerCallResult(true, false, null));
                    });
                return adapter;
            },
            NullAppLogger.Instance,
            preconnectJoinTimeout: TimeSpan.FromSeconds(5));

        engine.Preconnect();
        await openCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task<SpeechChunkResult> speakTask = engine.SpeakSsmlAsync("<speak/>", CancellationToken.None);

        // Speak must wait while the background handshake is still in progress rather than restarting it.
        await Task.Delay(60);
        Assert.False(speakCalled.Task.IsCompleted);

        adapter!.RaiseConnected();
        SpeechChunkResult result = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SpeechSynthesisOutcome.Completed, result.Outcome);
        Assert.True(speakCalled.Task.IsCompleted);
    }

    [Fact]
    public async Task SpeakSsmlAsync_WhenPreconnectTimesOut_ProceedsToSynthesisWithoutHanging()
    {
        var openCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int speakCalls = 0;

        using var engine = new AzureSpeechEngine(
            () => new FakeSynthesizerAdapter(
                onOpenConnection: () => openCalled.TrySetResult(),
                onSpeak: _ =>
                {
                    Interlocked.Increment(ref speakCalls);
                    return Task.FromResult(new SynthesizerCallResult(true, false, null));
                }),
            NullAppLogger.Instance,
            preconnectJoinTimeout: TimeSpan.FromMilliseconds(60));

        engine.Preconnect();
        await openCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Never raise Connected (simulates auth failure or network drop during pre-connect).
        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak/>", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SpeechSynthesisOutcome.Completed, result.Outcome);
        Assert.Equal(1, Volatile.Read(ref speakCalls));
    }

    [Fact]
    public async Task SpeakSsmlAsync_CanceledWhileJoiningPreconnect_AbortsImmediatelyWithoutInvokingSdk()
    {
        var openCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int speakCalls = 0;

        using var engine = new AzureSpeechEngine(
            () => new FakeSynthesizerAdapter(
                onOpenConnection: () => openCalled.TrySetResult(),
                onSpeak: _ =>
                {
                    Interlocked.Increment(ref speakCalls);
                    return Task.FromResult(new SynthesizerCallResult(true, false, null));
                }),
            NullAppLogger.Instance,
            preconnectJoinTimeout: TimeSpan.FromSeconds(5));

        engine.Preconnect();
        await openCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var cts = new CancellationTokenSource();
        Task<SpeechChunkResult> speakTask = engine.SpeakSsmlAsync("<speak/>", cts.Token);
        await Task.Delay(40);
        cts.Cancel();

        SpeechChunkResult result = await speakTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
        Assert.Equal(0, Volatile.Read(ref speakCalls));
    }

    [Fact]
    public async Task SpeakSsmlAsync_AfterUserStop_RewarmsConnectionInBackground()
    {
        var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSpeak = new TaskCompletionSource<SynthesizerCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var postStopPreconnectCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeSynthesizerAdapter? adapter = null;
        int openCalls = 0;

        using var engine = new AzureSpeechEngine(
            () =>
            {
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        if (Interlocked.Increment(ref openCalls) >= 1)
                        {
                            postStopPreconnectCalled.TrySetResult();
                        }
                    },
                    onSpeak: _ =>
                    {
                        adapter!.RaiseConnected();
                        speakStarted.TrySetResult();
                        return finishSpeak.Task;
                    },
                    onStop: () =>
                    {
                        // Mimic Azure Speech SDK closing the WebSocket during StopSpeakingAsync.
                        adapter!.RaiseDisconnected();
                        finishSpeak.TrySetResult(new SynthesizerCallResult(Completed: false, Canceled: true, CancellationSummary: "Canceled"));
                        return Task.CompletedTask;
                    });
                return adapter;
            },
            NullAppLogger.Instance);

        using var cts = new CancellationTokenSource();
        Task<SpeechChunkResult> speakTask = engine.SpeakSsmlAsync("<speak/>", cts.Token);
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cts.Cancel();
        SpeechChunkResult result = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);

        // Background re-warm should run automatically after stop drains.
        await postStopPreconnectCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task IdleDisconnect_ReconnectsAutomatically_AndSuppressesAfterRapidDisconnectStorm()
    {
        FakeSynthesizerAdapter? adapter = null;
        var openSignals = new System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource>();
        int openCalls = 0;

        TaskCompletionSource ExpectNextOpen()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            openSignals.Enqueue(tcs);
            return tcs;
        }

        using var engine = new AzureSpeechEngine(
            () =>
            {
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        Interlocked.Increment(ref openCalls);
                        if (openSignals.TryDequeue(out TaskCompletionSource? signal))
                        {
                            signal.TrySetResult();
                        }
                    });
                return adapter;
            },
            NullAppLogger.Instance,
            preconnectJoinTimeout: TimeSpan.FromSeconds(2),
            idleReconnectBaseDelay: TimeSpan.FromMilliseconds(15),
            stableConnectionThreshold: TimeSpan.FromSeconds(10),
            maxConsecutiveRapidDisconnects: 2,
            maxIdleReconnectsWithoutSpeech: 10);

        TaskCompletionSource open1 = ExpectNextOpen();
        engine.Preconnect();
        await open1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        adapter!.RaiseConnected();

        // Rapid disconnect #1 -> reconnect #1 allowed
        TaskCompletionSource open2 = ExpectNextOpen();
        adapter.RaiseDisconnected();
        await open2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        adapter.RaiseConnected();

        // Rapid disconnect #2 -> reconnect #2 allowed
        TaskCompletionSource open3 = ExpectNextOpen();
        adapter.RaiseDisconnected();
        await open3.Task.WaitAsync(TimeSpan.FromSeconds(5));
        adapter.RaiseConnected();

        // Rapid disconnect #3 exceeds maxConsecutiveRapidDisconnects (2) -> suppressed
        adapter.RaiseDisconnected();
        await Task.Delay(120);
        Assert.Equal(3, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task SpeakSsmlAsync_WhenStopRacesCompletedAndDisconnects_StillRewarmsInBackground()
    {
        var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSpeak = new TaskCompletionSource<SynthesizerCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rewarmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeSynthesizerAdapter? adapter = null;
        int openCalls = 0;

        using var engine = new AzureSpeechEngine(
            () =>
            {
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        Interlocked.Increment(ref openCalls);
                        rewarmed.TrySetResult();
                    },
                    onSpeak: _ =>
                    {
                        adapter!.RaiseConnected();
                        speakStarted.TrySetResult();
                        return finishSpeak.Task;
                    },
                    onStop: () =>
                    {
                        adapter!.RaiseDisconnected();
                        stopEntered.TrySetResult();
                        return releaseStop.Task;
                    });
                return adapter;
            },
            NullAppLogger.Instance);

        Task<SpeechChunkResult> speakTask = engine.SpeakSsmlAsync("<speak/>", CancellationToken.None);
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Stop races a Completed result and disconnects the socket while _inSpeakCall is true.
        Task stopTask = engine.StopAsync();
        await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        finishSpeak.TrySetResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null));
        releaseStop.TrySetResult();

        SpeechChunkResult result = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SpeechSynthesisOutcome.Completed, result.Outcome);
        await rewarmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task RunPreconnect_DelayedUntilForegroundSynthesisStarts_DoesNotInvokeStaleOpenConnection()
    {
        var preconnectReachedHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreconnect = new ManualResetEventSlim(false);
        var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeak = new TaskCompletionSource<SynthesizerCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int openCalls = 0;

        using var engine = new AzureSpeechEngine(
            () => new FakeSynthesizerAdapter(
                onOpenConnection: () => Interlocked.Increment(ref openCalls),
                onSpeak: _ =>
                {
                    speakStarted.TrySetResult();
                    return releaseSpeak.Task;
                }),
            NullAppLogger.Instance,
            beforeOpenConnectionHook: () =>
            {
                preconnectReachedHook.TrySetResult();
                releasePreconnect.Wait(TimeSpan.FromSeconds(5));
            },
            preconnectJoinTimeout: TimeSpan.FromMilliseconds(50));

        engine.Preconnect();
        await preconnectReachedHook.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Foreground synthesis starts while background pre-connect is paused right before SDK open.
        Task<SpeechChunkResult> speakTask = engine.SpeakSsmlAsync("<speak/>", CancellationToken.None);
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Release the delayed background pre-connect; it must observe active foreground synthesis and skip OpenConnection.
        releasePreconnect.Set();
        await Task.Delay(60);
        Assert.Equal(0, Volatile.Read(ref openCalls));

        releaseSpeak.TrySetResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null));
        Assert.Equal(SpeechSynthesisOutcome.Completed, (await speakTask.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal(0, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task Preconnect_SilentTimeoutAndThrowingOpen_RetriesWithBoundedCapThenStops()
    {
        int openCalls = 0;
        var thirdAttemptReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var engine = new AzureSpeechEngine(
            () => new FakeSynthesizerAdapter(
                onOpenConnection: () =>
                {
                    int n = Interlocked.Increment(ref openCalls);
                    if (n == 2)
                    {
                        throw new InvalidOperationException("Transient open failure");
                    }

                    if (n >= 3)
                    {
                        thirdAttemptReached.TrySetResult();
                    }
                    // Attempts 1 and 3 silently produce neither Connected nor Disconnected.
                }),
            NullAppLogger.Instance,
            preconnectJoinTimeout: TimeSpan.FromMilliseconds(40),
            idleReconnectBaseDelay: TimeSpan.FromMilliseconds(15),
            maxConsecutiveRapidDisconnects: 2,
            maxIdleReconnectsWithoutSpeech: 10);

        engine.Preconnect();

        // Expect 1 initial + 2 retries = 3 total attempts, then suppression.
        await thirdAttemptReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(180);
        Assert.Equal(3, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task Dispose_DuringFactoryCreation_DisposesLateAdapterAndNeverOpensConnection()
    {
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new ManualResetEventSlim(false);
        var adapterDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeSynthesizerAdapter? lateAdapter = null;
        int openCalls = 0;

        var engine = new AzureSpeechEngine(
            () =>
            {
                factoryEntered.TrySetResult();
                releaseFactory.Wait(TimeSpan.FromSeconds(5));
                lateAdapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () => Interlocked.Increment(ref openCalls),
                    onDispose: () => adapterDisposed.TrySetResult());
                return lateAdapter;
            },
            NullAppLogger.Instance);

        engine.Preconnect();
        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        engine.Dispose();
        releaseFactory.Set();

        await adapterDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(lateAdapter);
        Assert.True(lateAdapter!.Disposed);
        Assert.Equal(0, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task Dispose_DuringPendingReconnectDelay_CancelsReconnectWithoutCallingOpen()
    {
        FakeSynthesizerAdapter? adapter = null;
        var initialOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int openCalls = 0;

        var engine = new AzureSpeechEngine(
            () =>
            {
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        Interlocked.Increment(ref openCalls);
                        initialOpen.TrySetResult();
                    });
                return adapter;
            },
            NullAppLogger.Instance,
            idleReconnectBaseDelay: TimeSpan.FromSeconds(10));

        engine.Preconnect();
        await initialOpen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        adapter!.RaiseConnected();

        // Trigger an idle disconnect that schedules a 10s delayed reconnect, then dispose immediately.
        adapter.RaiseDisconnected();
        engine.Dispose();

        await Task.Delay(80);
        Assert.True(adapter.Disposed);
        Assert.Equal(1, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task Dispose_DuringInFlightOpenConnection_WaitsForOpenToFinishBeforeDisposingAdapter()
    {
        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOpen = new ManualResetEventSlim(false);
        var disposedDuringOpen = false;
        FakeSynthesizerAdapter? adapter = null;

        var engine = new AzureSpeechEngine(
            () =>
            {
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        openEntered.TrySetResult();
                        releaseOpen.Wait(TimeSpan.FromSeconds(5));
                        if (adapter!.Disposed)
                        {
                            disposedDuringOpen = true;
                        }
                    });
                return adapter;
            },
            NullAppLogger.Instance);

        engine.Preconnect();
        await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task disposeTask = Task.Run(() => engine.Dispose());
        await Task.Delay(50);

        // Adapter must remain undisposed until OpenConnection returns.
        Assert.False(adapter!.Disposed);
        Assert.False(disposeTask.IsCompleted);

        releaseOpen.Set();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(adapter.Disposed);
        Assert.False(disposedDuringOpen);
    }

    [Theory]
    [InlineData(CancellationReason.Error, CancellationErrorCode.Forbidden, "Any details", SpeechSynthesisOutcome.QuotaExceeded)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.BadRequest, "Connection was closed by the remote host. Error code: 1007. Error details: Quota exceeded", SpeechSynthesisOutcome.QuotaExceeded)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.ConnectionFailure, "Connection was closed by the remote host. Error code: 1008. Error details: Out of call volume quota for F0", SpeechSynthesisOutcome.QuotaExceeded)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.AuthenticationFailure, "WebSocket upgrade failed: Authentication error (403). Please check subscription information and region name.", SpeechSynthesisOutcome.QuotaOrAccessDenied)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.AuthenticationFailure, "WebSocket upgrade failed: Authentication error (401). Please check subscription information and region name.", SpeechSynthesisOutcome.AuthenticationError)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.TooManyRequests, "WebSocket upgrade failed: Too many requests (429).", SpeechSynthesisOutcome.RateOrQuotaLimited)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.TooManyRequests, "The request is throttled because you have exceeded the concurrent request quota websocket error code: 4429", SpeechSynthesisOutcome.RateOrQuotaLimited)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.BadRequest, "Connection was closed by the remote host. Error code: 1007. Error details: Payload too large", SpeechSynthesisOutcome.Failed)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.ServiceTimeout, "Timeout while synthesizing.", SpeechSynthesisOutcome.Failed)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.ServiceUnavailable, "Service unavailable (503).", SpeechSynthesisOutcome.Failed)]
    [InlineData(CancellationReason.Error, CancellationErrorCode.ConnectionFailure, "Connection failed (no connection to the remote host).", SpeechSynthesisOutcome.Failed)]
    [InlineData(CancellationReason.CancelledByUser, CancellationErrorCode.Forbidden, "Quota exceeded", SpeechSynthesisOutcome.Failed)]
    public void ClassifyFailure_MapsStructuredSdkDetailsDeterministically(
        CancellationReason reason,
        CancellationErrorCode errorCode,
        string errorDetails,
        SpeechSynthesisOutcome expected)
    {
        var callResult = new SynthesizerCallResult(
            Completed: false,
            Canceled: true,
            CancellationSummary: errorDetails,
            CancellationReason: reason,
            ErrorCode: errorCode,
            ErrorDetails: errorDetails);

        SpeechSynthesisOutcome actual = AzureSpeechEngine.ClassifyFailure(callResult);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task CandidatePoolExhausted_DisposesSlotSuppressesPreconnect_AndReturnsAlertWithoutSdkCalls()
    {
        var createdAdapters = new List<FakeSynthesizerAdapter>();
        int openCalls = 0;
        int speakCalls = 0;

        using var engine = new AzureSpeechEngine(
            () =>
            {
                var adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () => Interlocked.Increment(ref openCalls),
                    onSpeak: _ =>
                    {
                        Interlocked.Increment(ref speakCalls);
                        return Task.FromResult(new SynthesizerCallResult(
                            Completed: false,
                            Canceled: true,
                            CancellationSummary: "HTTP 403",
                            CancellationReason: CancellationReason.Error,
                            ErrorCode: CancellationErrorCode.AuthenticationFailure,
                            ErrorDetails: "WebSocket upgrade failed: Authentication error (403)."));
                    });
                createdAdapters.Add(adapter);
                return adapter;
            },
            NullAppLogger.Instance,
            idleReconnectBaseDelay: TimeSpan.FromMilliseconds(15));

        Assert.Equal(1, engine.TotalResourceCount);
        Assert.Equal(1, engine.AvailableResourceCount);

        // 1. Only resource fails with HTTP 403 -> removed from candidate pool (0/1), adapter disposed, returns alert.
        SpeechChunkResult first = await engine.SpeakSsmlAsync("<speak>1</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.QuotaOrAccessDenied, first.Outcome);
        Assert.Equal(0, engine.AvailableResourceCount);
        Assert.Equal(0, engine.ActiveSlotCount);
        Assert.Single(createdAdapters);
        Assert.True(createdAdapters[0].Disposed);

        // 2. Explicit Preconnect and BeginUtterance while pool is empty must not open any connection or create adapters.
        engine.Preconnect();
        engine.BeginUtterance();
        await Task.Delay(60);
        Assert.Equal(0, Volatile.Read(ref openCalls));
        Assert.Single(createdAdapters);

        // 3. Direct SpeakSsmlAsync while pool is empty returns the last exhaustion outcome with zero SDK calls.
        SpeechChunkResult second = await engine.SpeakSsmlAsync("<speak>2</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.QuotaOrAccessDenied, second.Outcome);
        Assert.Equal(1, Volatile.Read(ref speakCalls));
        Assert.Single(createdAdapters);
    }

    [Fact]
    public async Task CandidatePoolExhausted_CancelsPendingIdleReconnectOnLastResource()
    {
        int speakCalls = 0;
        int openCalls = 0;
        var createdAdapters = new List<FakeSynthesizerAdapter>();

        using var engine = new AzureSpeechEngine(
            () =>
            {
                var adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () => Interlocked.Increment(ref openCalls),
                    onSpeak: _ =>
                    {
                        int n = Interlocked.Increment(ref speakCalls);
                        return n == 1
                            ? Task.FromResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null))
                            : Task.FromResult(new SynthesizerCallResult(
                                Completed: false,
                                Canceled: true,
                                CancellationSummary: "Quota exceeded",
                                CancellationReason: CancellationReason.Error,
                                ErrorCode: CancellationErrorCode.Forbidden,
                                ErrorDetails: "Out of call volume quota"));
                    });
                createdAdapters.Add(adapter);
                return adapter;
            },
            NullAppLogger.Instance,
            idleReconnectBaseDelay: TimeSpan.FromMilliseconds(80));

        // 1. Healthy call followed by idle disconnect that schedules an 80ms delayed reconnect.
        Assert.Equal(SpeechSynthesisOutcome.Completed, (await engine.SpeakSsmlAsync("<speak>1</speak>", CancellationToken.None)).Outcome);
        createdAdapters[0].RaiseConnected();
        createdAdapters[0].RaiseDisconnected();

        // 2. Before delayed reconnect fires, call 2 hits Forbidden -> removes resource, cancels pending reconnect, empties pool.
        Assert.Equal(SpeechSynthesisOutcome.QuotaExceeded, (await engine.SpeakSsmlAsync("<speak>2</speak>", CancellationToken.None)).Outcome);
        Assert.Equal(0, engine.AvailableResourceCount);
        await Task.Delay(140);
        Assert.Equal(0, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task RandomRouting_MaintainsAtMostTwoConnections_ReusesWarmSlotsAndEvictsThird()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "R0", Key = "k0", Region = "southeastasia" },
            new() { Name = "R1", Key = "k1", Region = "eastasia" },
            new() { Name = "R2", Key = "k2", Region = "japaneast" },
        ];

        // Sequence of random picks over [0, 1, 2]:
        //   ctor next=0 -> Utt1 (cur=0, next=1) -> Utt2 (cur=1, next=0: both warm, zero switch!)
        //   -> Utt3 (cur=0, next=2: evicts R1, warms R2) -> Utt4 (cur=2, next=2: evicts R0, keeps R2 warm)
        var randomPicks = new Queue<int>([0, 1, 0, 2, 2]);
        var openOrder = new List<int>();
        var speakOrder = new List<int>();
        var adaptersByResource = new Dictionary<int, List<FakeSynthesizerAdapter>>();
        var openSignals = new Dictionary<int, TaskCompletionSource>
        {
            [0] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            [1] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            [2] = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };

        using var engine = new AzureSpeechEngine(
            resources,
            resourceIndex =>
            {
                FakeSynthesizerAdapter? adapter = null;
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        lock (openOrder)
                        {
                            openOrder.Add(resourceIndex);
                        }

                        adapter!.RaiseConnected();
                        openSignals[resourceIndex].TrySetResult();
                    },
                    onSpeak: _ =>
                    {
                        lock (speakOrder)
                        {
                            speakOrder.Add(resourceIndex);
                        }

                        return Task.FromResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null));
                    });

                lock (adaptersByResource)
                {
                    if (!adaptersByResource.TryGetValue(resourceIndex, out List<FakeSynthesizerAdapter>? list))
                    {
                        list = [];
                        adaptersByResource[resourceIndex] = list;
                    }

                    list.Add(adapter);
                }

                return adapter;
            },
            NullAppLogger.Instance,
            nextRandomIndex: _ => randomPicks.Dequeue());

        Assert.Equal(3, engine.TotalResourceCount);
        Assert.Equal(3, engine.AvailableResourceCount);

        // Startup Preconnect warms only the initial next resource (R0).
        engine.Preconnect();
        await openSignals[0].Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([0], openOrder);
        Assert.Equal(1, engine.ActiveSlotCount);

        // Utterance 1: promotes R0 -> current (already warm), picks next=R1 -> warms R1 in background (2 slots).
        engine.BeginUtterance();
        await openSignals[1].Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, engine.ActiveSlotCount);
        Assert.Equal(SpeechSynthesisOutcome.Completed, (await engine.SpeakSsmlAsync("<speak>1a</speak>", CancellationToken.None)).Outcome);
        // Chunk 2 of Utterance 1 stays on current (R0) without rotating.
        Assert.Equal(SpeechSynthesisOutcome.Completed, (await engine.SpeakSsmlAsync("<speak>1b</speak>", CancellationToken.None)).Outcome);
        Assert.Equal([0, 0], speakOrder);
        Assert.Equal([0, 1], openOrder);

        // Utterance 2: promotes R1 -> current, picks next=R0 -> both R1 and R0 are ALREADY in the 2 slots: ZERO switch!
        engine.BeginUtterance();
        Assert.Equal(2, engine.ActiveSlotCount);
        Assert.False(adaptersByResource[0][0].Disposed);
        Assert.False(adaptersByResource[1][0].Disposed);
        Assert.Equal(SpeechSynthesisOutcome.Completed, (await engine.SpeakSsmlAsync("<speak>2</speak>", CancellationToken.None)).Outcome);
        Assert.Equal([0, 0, 1], speakOrder);
        Assert.Equal([0, 1], openOrder); // No new OpenConnection calls!

        // Utterance 3: promotes R0 -> current, picks next=R2 -> evicts R1, keeps R0 warm, warms R2 (still <= 2 slots).
        engine.BeginUtterance();
        await openSignals[2].Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, engine.ActiveSlotCount);
        Assert.True(adaptersByResource[1][0].Disposed);
        Assert.False(adaptersByResource[0][0].Disposed);
        Assert.Equal(SpeechSynthesisOutcome.Completed, (await engine.SpeakSsmlAsync("<speak>3</speak>", CancellationToken.None)).Outcome);
        Assert.Equal([0, 0, 1, 0], speakOrder);
        Assert.Equal([0, 1, 2], openOrder);

        // Utterance 4: promotes R2 -> current, picks next=R2 (same as current) -> evicts R0, keeps R2 warm (1 slot, zero switch on R2).
        engine.BeginUtterance();
        Assert.Equal(1, engine.ActiveSlotCount);
        Assert.True(adaptersByResource[0][0].Disposed);
        Assert.False(adaptersByResource[2][0].Disposed);
        Assert.Equal(SpeechSynthesisOutcome.Completed, (await engine.SpeakSsmlAsync("<speak>4</speak>", CancellationToken.None)).Outcome);
        Assert.Equal([0, 0, 1, 0, 2], speakOrder);
        Assert.Equal([0, 1, 2], openOrder);
    }

    [Fact]
    public async Task RandomRoutingFailover_RemovesBrokenResourcesAndPromotesWarmNext_UntilPoolEmpty()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "R0", Key = "k0", Region = "southeastasia" },
            new() { Name = "R1", Key = "k1", Region = "eastasia" },
            new() { Name = "R2", Key = "k2", Region = "eastus" },
        ];

        // Picks: ctor next=0; Utt1 cur=0, next=1; on R0 fail -> removes 0 (pool=[1,2]), promotes warm next=1, picks next=2 (index 1 in [1,2]);
        // on R1 fail (Utt2) -> removes 1 (pool=[2]), promotes warm next=2, next=2 (only candidate).
        var randomPicks = new Queue<int>([0, 1, 1]);
        var speakOrder = new List<int>();
        var openOrder = new List<int>();
        var adaptersByResource = new Dictionary<int, FakeSynthesizerAdapter>();
        var r0Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r1Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int r1Calls = 0;

        using var engine = new AzureSpeechEngine(
            resources,
            resourceIndex =>
            {
                FakeSynthesizerAdapter? adapter = null;
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        lock (openOrder)
                        {
                            openOrder.Add(resourceIndex);
                        }

                        adapter!.RaiseConnected();
                        if (resourceIndex == 0) r0Open.TrySetResult();
                        else if (resourceIndex == 1) r1Open.TrySetResult();
                        else if (resourceIndex == 2) r2Open.TrySetResult();
                    },
                    onSpeak: _ =>
                    {
                        lock (speakOrder)
                        {
                            speakOrder.Add(resourceIndex);
                        }

                        return resourceIndex switch
                        {
                            // R0 fails with QuotaExceeded -> removed, promotes pre-warmed R1.
                            0 => Task.FromResult(new SynthesizerCallResult(
                                Completed: false,
                                Canceled: true,
                                CancellationSummary: "Quota exceeded",
                                CancellationReason: CancellationReason.Error,
                                ErrorCode: CancellationErrorCode.Forbidden,
                                ErrorDetails: "Out of call volume quota")),
                            // R1 succeeds on first call, fails with 403 on second call -> removed, promotes pre-warmed R2.
                            1 => Interlocked.Increment(ref r1Calls) == 1
                                ? Task.FromResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null))
                                : Task.FromResult(new SynthesizerCallResult(
                                    Completed: false,
                                    Canceled: true,
                                    CancellationSummary: "HTTP 403",
                                    CancellationReason: CancellationReason.Error,
                                    ErrorCode: CancellationErrorCode.AuthenticationFailure,
                                    ErrorDetails: "WebSocket upgrade failed: Authentication error (403).")),
                            // R2 succeeds on first call, fails with 429 on second call -> removed, pool empty (0/3).
                            _ => speakOrder.Count(i => i == 2) == 1
                                ? Task.FromResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null))
                                : Task.FromResult(new SynthesizerCallResult(
                                    Completed: false,
                                    Canceled: true,
                                    CancellationSummary: "HTTP 429",
                                    CancellationReason: CancellationReason.Error,
                                    ErrorCode: CancellationErrorCode.TooManyRequests,
                                    ErrorDetails: "WebSocket upgrade failed: Too many requests (429).")),
                        };
                    });
                adaptersByResource[resourceIndex] = adapter;
                return adapter;
            },
            NullAppLogger.Instance,
            nextRandomIndex: _ => randomPicks.Count > 0 ? randomPicks.Dequeue() : 0,
            idleReconnectBaseDelay: TimeSpan.FromMilliseconds(15));

        engine.Preconnect();
        await r0Open.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, engine.AvailableResourceCount);

        // 1. Utterance #1: BeginUtterance promotes R0 and warms R1; R0 hits Forbidden -> removed (2/3), retries on warm R1 -> succeeds!
        engine.BeginUtterance();
        await r1Open.Task.WaitAsync(TimeSpan.FromSeconds(5));
        SpeechChunkResult r1 = await engine.SpeakSsmlAsync("<speak>1</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Completed, r1.Outcome);
        Assert.Equal([0, 1], speakOrder);
        Assert.True(adaptersByResource[0].Disposed);
        Assert.Equal(2, engine.AvailableResourceCount);
        // Failover also started warming R2 in background.
        await r2Open.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 2. Chunk 2 / Utterance #2 on R1 (without BeginUtterance rotating away): R1 hits 403 -> removed (1/3), retries on warm R2 -> succeeds!
        SpeechChunkResult r2 = await engine.SpeakSsmlAsync("<speak>2</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Completed, r2.Outcome);
        Assert.Equal([0, 1, 1, 2], speakOrder);
        Assert.True(adaptersByResource[1].Disposed);
        Assert.Equal(1, engine.AvailableResourceCount);

        // 3. Utterance #3: last candidate R2 hits 429 -> removed (0/3), returns RateOrQuotaLimited, disposes R2, suppresses all preconnect.
        engine.BeginUtterance();
        SpeechChunkResult r3 = await engine.SpeakSsmlAsync("<speak>3</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.RateOrQuotaLimited, r3.Outcome);
        Assert.Equal(0, engine.AvailableResourceCount);
        Assert.Equal(0, engine.ActiveSlotCount);
        Assert.True(adaptersByResource[2].Disposed);

        int openCountBeforePreconnect = openOrder.Count;
        engine.Preconnect();
        await Task.Delay(60);
        Assert.Equal(openCountBeforePreconnect, openOrder.Count);
    }

    [Fact]
    public async Task RandomRoutingFailover_TransientFailure_DoesNotRemoveResourceOrFailOver()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "R0", Key = "k0", Region = "southeastasia" },
            new() { Name = "R1", Key = "k1", Region = "eastasia" },
        ];

        var calledIndices = new List<int>();
        var randomPicks = new Queue<int>([0, 1]);

        using var engine = new AzureSpeechEngine(
            resources,
            resourceIndex => new FakeSynthesizerAdapter(
                onSpeak: _ =>
                {
                    calledIndices.Add(resourceIndex);
                    return Task.FromResult(new SynthesizerCallResult(
                        Completed: false,
                        Canceled: true,
                        CancellationSummary: "Timeout",
                        CancellationReason: CancellationReason.Error,
                        ErrorCode: CancellationErrorCode.ServiceTimeout,
                        ErrorDetails: "Timeout while synthesizing."));
                }),
            NullAppLogger.Instance,
            nextRandomIndex: _ => randomPicks.Count > 0 ? randomPicks.Dequeue() : 0);

        engine.BeginUtterance();
        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak>hi</speak>", CancellationToken.None);

        Assert.Equal(SpeechSynthesisOutcome.Failed, result.Outcome);
        Assert.Equal([0], calledIndices);
        Assert.Equal(2, engine.AvailableResourceCount);
    }

    [Fact]
    public async Task RandomRoutingFailover_StopRequestedDuringFailedAdapterDisposal_AbortsFailoverWithoutStartingNext()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "R0", Key = "k0", Region = "southeastasia" },
            new() { Name = "R1", Key = "k1", Region = "eastasia" },
        ];

        var calledIndices = new List<int>();
        var r1Preconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var randomPicks = new Queue<int>([0, 1]);
        AzureSpeechEngine? engine = null;

        engine = new AzureSpeechEngine(
            resources,
            resourceIndex => new FakeSynthesizerAdapter(
                onOpenConnection: () =>
                {
                    if (resourceIndex == 1)
                    {
                        r1Preconnected.TrySetResult();
                    }
                },
                onSpeak: _ =>
                {
                    calledIndices.Add(resourceIndex);
                    return Task.FromResult(new SynthesizerCallResult(
                        Completed: false,
                        Canceled: true,
                        CancellationSummary: "Quota exceeded",
                        CancellationReason: CancellationReason.Error,
                        ErrorCode: CancellationErrorCode.Forbidden,
                        ErrorDetails: "Out of call volume quota"));
                },
                onDispose: () =>
                {
                    // Simulate StopAsync() arriving while failed R0 adapter is being disposed before R1 starts.
                    if (resourceIndex == 0)
                    {
                        engine!.StopAsync().GetAwaiter().GetResult();
                    }
                }),
            NullAppLogger.Instance,
            nextRandomIndex: _ => randomPicks.Count > 0 ? randomPicks.Dequeue() : 0);

        using (engine)
        {
            engine.BeginUtterance();
            SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak>hi</speak>", CancellationToken.None);

            Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
            Assert.Equal([0], calledIndices);
            Assert.Equal(1, engine.AvailableResourceCount);

            // R1 remains healthy in candidate pool and can still preconnect.
            engine.Preconnect();
            await r1Preconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RandomRoutingFailover_TokenCanceledDuringNonTransientFailure_ReturnsCanceledWithoutRemovingResource()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "R0", Key = "k0", Region = "southeastasia" },
            new() { Name = "R1", Key = "k1", Region = "eastasia" },
        ];

        using var cts = new CancellationTokenSource();
        var openCount = 0;
        var openSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var randomPicks = new Queue<int>([0, 0]);

        using var engine = new AzureSpeechEngine(
            resources,
            _ => new FakeSynthesizerAdapter(
                onOpenConnection: () =>
                {
                    Interlocked.Increment(ref openCount);
                    openSignal.TrySetResult();
                },
                onSpeak: _ =>
                {
                    // Cancel token concurrently as R0 reports a non-canceled error payload.
                    cts.Cancel();
                    return Task.FromResult(new SynthesizerCallResult(
                        Completed: false,
                        Canceled: false,
                        CancellationSummary: "Quota exceeded",
                        CancellationReason: CancellationReason.Error,
                        ErrorCode: CancellationErrorCode.Forbidden,
                        ErrorDetails: "Out of call volume quota"));
                }),
            NullAppLogger.Instance,
            nextRandomIndex: _ => randomPicks.Count > 0 ? randomPicks.Dequeue() : 0);

        engine.BeginUtterance();
        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak>hi</speak>", cts.Token);

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
        Assert.Equal(2, engine.AvailableResourceCount);

        engine.Preconnect();
        await openSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref openCount) >= 1);
    }

    [Fact]
    public async Task EvictionDuringBlockedOpen_GatesReplacementPreconnectSoLiveAdaptersNeverExceedTwo_AndDrainsPendingDisposals()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "R0", Key = "k0", Region = "southeastasia" },
            new() { Name = "R1", Key = "k1", Region = "eastasia" },
            new() { Name = "R2", Key = "k2", Region = "japaneast" },
        ];

        // ctor next=0 -> Utt1 (cur=0, next=1) -> Utt2 (cur=1, next=2: evicts R0 while R0 is blocked in OpenConnection)
        var randomPicks = new Queue<int>([0, 1, 2]);
        int liveAdapters = 0;
        int maxLiveAdapters = 0;
        int r0OpenCount = 0;
        var r0InitialOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r0BlockedOpenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseR0BlockedOpen = new ManualResetEventSlim(false);
        var r1Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeSynthesizerAdapter? r0Adapter = null;

        void RecordCreated()
        {
            int current = Interlocked.Increment(ref liveAdapters);
            while (true)
            {
                int observed = Volatile.Read(ref maxLiveAdapters);
                if (current <= observed || Interlocked.CompareExchange(ref maxLiveAdapters, current, observed) == observed)
                {
                    break;
                }
            }
        }

        using var engine = new AzureSpeechEngine(
            resources,
            resourceIndex =>
            {
                RecordCreated();
                FakeSynthesizerAdapter? adapter = null;
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        if (resourceIndex == 0)
                        {
                            int n = Interlocked.Increment(ref r0OpenCount);
                            if (n == 1)
                            {
                                adapter!.RaiseConnected();
                                r0InitialOpen.TrySetResult();
                            }
                            else
                            {
                                r0BlockedOpenEntered.TrySetResult();
                                releaseR0BlockedOpen.Wait(TimeSpan.FromSeconds(5));
                            }
                        }
                        else if (resourceIndex == 1)
                        {
                            adapter!.RaiseConnected();
                            r1Open.TrySetResult();
                        }
                        else if (resourceIndex == 2)
                        {
                            adapter!.RaiseConnected();
                            r2Open.TrySetResult();
                        }
                    },
                    onDispose: () => Interlocked.Decrement(ref liveAdapters));

                if (resourceIndex == 0)
                {
                    r0Adapter = adapter;
                }

                return adapter;
            },
            NullAppLogger.Instance,
            nextRandomIndex: _ => randomPicks.Count > 0 ? randomPicks.Dequeue() : 0,
            idleReconnectBaseDelay: TimeSpan.FromMilliseconds(10));

        // 1. Warm R0, then Utt1 keeps R0 and warms R1 (2 live adapters).
        engine.Preconnect();
        await r0InitialOpen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        engine.BeginUtterance();
        await r1Open.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref liveAdapters));

        // 2. Trigger an idle disconnect on R0 so R0 enters a blocked OpenConnection().
        r0Adapter!.RaiseDisconnected();
        await r0BlockedOpenEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 3. Utt2 promotes R1, picks next=R2, and evicts R0.
        //    BeginUtterance must NOT block on R0, R0 disposal must be tracked, and R2 must NOT create/open yet.
        engine.BeginUtterance();
        Assert.Equal(1, engine.PendingSlotDisposalCount);
        await Task.Delay(60);
        Assert.False(r2Open.Task.IsCompleted);
        Assert.Equal(2, Volatile.Read(ref liveAdapters));

        // 4. Release R0's blocked OpenConnection -> R0 disposes -> PendingSlotDisposalCount drains to 0 -> R2 opens.
        releaseR0BlockedOpen.Set();
        await r2Open.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, engine.PendingSlotDisposalCount);
        Assert.True(r0Adapter.Disposed);
        Assert.Equal(2, Volatile.Read(ref maxLiveAdapters));
        Assert.Equal(2, Volatile.Read(ref liveAdapters));
    }

    [Fact]
    public async Task Failover_DisposesFailedAdapterBeforeOpeningReplacementNext_SoLiveAdaptersNeverExceedTwo()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "R0", Key = "k0", Region = "southeastasia" },
            new() { Name = "R1", Key = "k1", Region = "eastasia" },
            new() { Name = "R2", Key = "k2", Region = "japaneast" },
        ];

        // ctor next=0 -> Utt1 (cur=0, next=1) -> R0 fails (pool=[1,2], promotes cur=1, picks next=2)
        var randomPicks = new Queue<int>([0, 1, 1]);
        int liveAdapters = 0;
        int maxLiveAdapters = 0;
        var r0Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r1Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void RecordCreated()
        {
            int current = Interlocked.Increment(ref liveAdapters);
            while (true)
            {
                int observed = Volatile.Read(ref maxLiveAdapters);
                if (current <= observed || Interlocked.CompareExchange(ref maxLiveAdapters, current, observed) == observed)
                {
                    break;
                }
            }
        }

        using var engine = new AzureSpeechEngine(
            resources,
            resourceIndex =>
            {
                RecordCreated();
                FakeSynthesizerAdapter? adapter = null;
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        adapter!.RaiseConnected();
                        if (resourceIndex == 0) r0Open.TrySetResult();
                        else if (resourceIndex == 1) r1Open.TrySetResult();
                        else if (resourceIndex == 2) r2Open.TrySetResult();
                    },
                    onSpeak: _ => resourceIndex == 0
                        ? Task.FromResult(new SynthesizerCallResult(
                            Completed: false,
                            Canceled: true,
                            CancellationSummary: "Quota exceeded",
                            CancellationReason: CancellationReason.Error,
                            ErrorCode: CancellationErrorCode.Forbidden,
                            ErrorDetails: "Out of call volume quota"))
                        : Task.FromResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null)),
                    onDispose: () =>
                    {
                        if (resourceIndex == 0)
                        {
                            // Slow down disposal of failed R0 to catch any premature opening of R2.
                            Thread.Sleep(50);
                        }

                        Interlocked.Decrement(ref liveAdapters);
                    });
                return adapter;
            },
            NullAppLogger.Instance,
            nextRandomIndex: _ => randomPicks.Count > 0 ? randomPicks.Dequeue() : 0);

        engine.Preconnect();
        await r0Open.Task.WaitAsync(TimeSpan.FromSeconds(5));
        engine.BeginUtterance();
        await r1Open.Task.WaitAsync(TimeSpan.FromSeconds(5));

        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak>failover</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Completed, result.Outcome);

        await r2Open.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, engine.PendingSlotDisposalCount);
        Assert.Equal(2, Volatile.Read(ref maxLiveAdapters));
        Assert.Equal(2, Volatile.Read(ref liveAdapters));
    }

    [Fact]
    public async Task EvictionDuringFastOpenCompletion_Repeatedly_NeverLeaksPendingSlotDisposals()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "R0", Key = "k0", Region = "southeastasia" },
            new() { Name = "R1", Key = "k1", Region = "eastasia" },
            new() { Name = "R2", Key = "k2", Region = "japaneast" },
        ];

        for (int iteration = 0; iteration < 25; iteration++)
        {
            var randomPicks = new Queue<int>([0, 1, 2]);
            var r0ReopenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseR0Reopen = new ManualResetEventSlim(false);
            var r0InitialOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var r1Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var r2Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int r0Opens = 0;
            FakeSynthesizerAdapter? r0Adapter = null;

            using var engine = new AzureSpeechEngine(
                resources,
                resourceIndex =>
                {
                    FakeSynthesizerAdapter? adapter = null;
                    adapter = new FakeSynthesizerAdapter(
                        onOpenConnection: () =>
                        {
                            if (resourceIndex == 0)
                            {
                                if (Interlocked.Increment(ref r0Opens) == 1)
                                {
                                    adapter!.RaiseConnected();
                                    r0InitialOpen.TrySetResult();
                                }
                                else
                                {
                                    r0ReopenEntered.TrySetResult();
                                    releaseR0Reopen.Wait(TimeSpan.FromSeconds(5));
                                }
                            }
                            else if (resourceIndex == 1)
                            {
                                adapter!.RaiseConnected();
                                r1Open.TrySetResult();
                            }
                            else
                            {
                                adapter!.RaiseConnected();
                                r2Open.TrySetResult();
                            }
                        });
                    if (resourceIndex == 0)
                    {
                        r0Adapter = adapter;
                    }

                    return adapter;
                },
                NullAppLogger.Instance,
                nextRandomIndex: _ => randomPicks.Count > 0 ? randomPicks.Dequeue() : 0,
                idleReconnectBaseDelay: TimeSpan.FromMilliseconds(5));

            engine.Preconnect();
            await r0InitialOpen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            engine.BeginUtterance();
            await r1Open.Task.WaitAsync(TimeSpan.FromSeconds(5));

            r0Adapter!.RaiseDisconnected();
            await r0ReopenEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Release concurrently as BeginUtterance evicts R0 to stress the async registration vs completion race.
            Task releaseTask = Task.Run(() => releaseR0Reopen.Set());
            engine.BeginUtterance();
            await releaseTask;
            await r2Open.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, engine.PendingSlotDisposalCount);
        }
    }

    [Fact]
    public async Task RealAzureSpeechEngine_PreCanceledTokenAndDispose_SucceedsWithoutNetworkCall()
    {
        var config = new AzureSpeechConfig
        {
            Resources =
            [
                new AzureSpeechResourceConfig { Name = "SoutheastAsia", Key = "dummy-local-key", Region = "southeastasia" },
                new AzureSpeechResourceConfig { Name = "EastAsia", Key = "dummy-backup-key", Region = "eastasia" },
            ],
            VoiceName = AppConfig.DefaultVoiceName,
        };

        using var engine = new AzureSpeechEngine(config, NullAppLogger.Instance);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak/>", cts.Token);
        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
        Assert.Equal(2, engine.TotalResourceCount);
        Assert.Equal(2, engine.AvailableResourceCount);
    }

    private sealed class FakeSynthesizerAdapter : ISpeechSynthesizerAdapter
    {
        private readonly Func<string, Task<SynthesizerCallResult>> _onSpeak;
        private readonly Func<Task> _onStop;
        private readonly Action? _onOpenConnection;
        private readonly Action? _onDispose;
        private volatile bool _disposed;

        public FakeSynthesizerAdapter(
            Func<string, Task<SynthesizerCallResult>>? onSpeak = null,
            Func<Task>? onStop = null,
            Action? onOpenConnection = null,
            Action? onDispose = null)
        {
            _onSpeak = onSpeak ?? (_ => Task.FromResult(new SynthesizerCallResult(true, false, null)));
            _onStop = onStop ?? (() => Task.CompletedTask);
            _onOpenConnection = onOpenConnection;
            _onDispose = onDispose;
        }

        public event Action? Connected;
        public event Action? Disconnected;

        public bool Disposed => _disposed;

        public void OpenConnection()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _onOpenConnection?.Invoke();
        }

        public Task<SynthesizerCallResult> SpeakSsmlAsync(string ssml)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _onSpeak(ssml);
        }

        public Task StopSpeakingAsync()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _onStop();
        }

        public void RaiseConnected() => Connected?.Invoke();

        public void RaiseDisconnected() => Disconnected?.Invoke();

        public void Dispose()
        {
            _disposed = true;
            _onDispose?.Invoke();
        }
    }
}
