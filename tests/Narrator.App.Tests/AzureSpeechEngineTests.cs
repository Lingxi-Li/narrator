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
    public async Task BackgroundReconnect_SuppressedAfterQuotaOrAuthAlert_AndResumesAfterCompleted()
    {
        var outcomes = new Queue<SynthesizerCallResult>();
        outcomes.Enqueue(new SynthesizerCallResult(
            Completed: false,
            Canceled: true,
            CancellationSummary: "HTTP 403",
            CancellationReason: CancellationReason.Error,
            ErrorCode: CancellationErrorCode.AuthenticationFailure,
            ErrorDetails: "WebSocket upgrade failed: Authentication error (403)."));
        outcomes.Enqueue(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null));

        var createdAdapters = new List<FakeSynthesizerAdapter>();
        var reconnectAfterSuccess = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int openCalls = 0;

        using var engine = new AzureSpeechEngine(
            () =>
            {
                var adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        Interlocked.Increment(ref openCalls);
                        reconnectAfterSuccess.TrySetResult();
                    },
                    onSpeak: _ => Task.FromResult(outcomes.Dequeue()));
                createdAdapters.Add(adapter);
                return adapter;
            },
            NullAppLogger.Instance,
            idleReconnectBaseDelay: TimeSpan.FromMilliseconds(15));

        // 1. First synthesis fails with HTTP 403 -> classified as QuotaOrAccessDenied and suppresses background reconnect.
        SpeechChunkResult first = await engine.SpeakSsmlAsync("<speak>1</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.QuotaOrAccessDenied, first.Outcome);
        Assert.Single(createdAdapters);
        Assert.True(createdAdapters[0].Disposed);

        // Explicit Preconnect while suppressed must not open any connection or recreate adapter.
        engine.Preconnect();
        await Task.Delay(60);
        Assert.Equal(0, Volatile.Read(ref openCalls));
        Assert.Single(createdAdapters);

        // 2. Manual retry canceled before SDK start must keep suppression intact.
        using (var canceledCts = new CancellationTokenSource())
        {
            canceledCts.Cancel();
            SpeechChunkResult canceled = await engine.SpeakSsmlAsync("<speak>cancel</speak>", canceledCts.Token);
            Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, canceled.Outcome);
        }

        engine.Preconnect();
        await Task.Delay(60);
        Assert.Equal(0, Volatile.Read(ref openCalls));

        // 3. Subsequent manual retry succeeds -> clears suppression and re-enables background preconnect/reconnect.
        SpeechChunkResult second = await engine.SpeakSsmlAsync("<speak>2</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Completed, second.Outcome);
        Assert.Equal(2, createdAdapters.Count);

        // Idle disconnect on the recovered adapter now triggers automatic background reconnect again.
        createdAdapters[1].RaiseConnected();
        createdAdapters[1].RaiseDisconnected();
        await reconnectAfterSuccess.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref openCalls));
    }

    [Fact]
    public async Task BackgroundReconnectSuppression_PersistsAcrossAdmittedMidFlightCancelGenericFailureAndPendingReconnect()
    {
        int speakCalls = 0;
        int openCalls = 0;
        var midFlightSpeakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishMidFlightSpeak = new TaskCompletionSource<SynthesizerCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var createdAdapters = new List<FakeSynthesizerAdapter>();

        using var engine = new AzureSpeechEngine(
            () =>
            {
                FakeSynthesizerAdapter? adapter = null;
                adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () => Interlocked.Increment(ref openCalls),
                    onSpeak: _ =>
                    {
                        int n = Interlocked.Increment(ref speakCalls);
                        return n switch
                        {
                            // Call 1: initial healthy synthesis so adapter has connected once.
                            1 => Task.FromResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null)),
                            // Call 2: quota exhausted while a delayed idle reconnect was pending -> latches suppression.
                            2 => Task.FromResult(new SynthesizerCallResult(
                                Completed: false,
                                Canceled: true,
                                CancellationSummary: "Quota exceeded",
                                CancellationReason: CancellationReason.Error,
                                ErrorCode: CancellationErrorCode.Forbidden,
                                ErrorDetails: "Out of call volume quota")),
                            // Call 3: admitted manual retry canceled mid-flight (dispatches Stop + Disconnected + DrainStop).
                            3 => StartMidFlight(adapter!, midFlightSpeakStarted, finishMidFlightSpeak),
                            // Call 4: subsequent generic transient failure -> must keep suppression latched.
                            _ => Task.FromResult(new SynthesizerCallResult(
                                Completed: false,
                                Canceled: true,
                                CancellationSummary: "Timeout",
                                CancellationReason: CancellationReason.Error,
                                ErrorCode: CancellationErrorCode.ServiceTimeout,
                                ErrorDetails: "Timeout while synthesizing.")),
                        };
                    },
                    onStop: () =>
                    {
                        adapter!.RaiseDisconnected();
                        finishMidFlightSpeak.TrySetResult(new SynthesizerCallResult(
                            Completed: false,
                            Canceled: true,
                            CancellationSummary: "Canceled",
                            CancellationReason: CancellationReason.CancelledByUser));
                        return Task.CompletedTask;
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

        // 2. Before the delayed reconnect fires, call 2 fails with Forbidden -> cancels pending reconnect and latches suppression.
        Assert.Equal(SpeechSynthesisOutcome.QuotaExceeded, (await engine.SpeakSsmlAsync("<speak>2</speak>", CancellationToken.None)).Outcome);
        await Task.Delay(140);
        Assert.Equal(0, Volatile.Read(ref openCalls));

        // 3. Admitted manual retry creates replacement adapter, enters synthesis, and is canceled mid-flight.
        //    DrainStopAndCleanupAsync and OnAdapterDisconnected must NOT re-warm while suppressed.
        using (var cts = new CancellationTokenSource())
        {
            Task<SpeechChunkResult> midFlightTask = engine.SpeakSsmlAsync("<speak>3</speak>", cts.Token);
            await midFlightSpeakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, (await midFlightTask.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        }

        await Task.Delay(120);
        Assert.Equal(2, createdAdapters.Count);
        Assert.Equal(0, Volatile.Read(ref openCalls));

        // 4. Subsequent generic timeout failure keeps suppression intact (no background reconnect).
        Assert.Equal(SpeechSynthesisOutcome.Failed, (await engine.SpeakSsmlAsync("<speak>4</speak>", CancellationToken.None)).Outcome);
        engine.Preconnect();
        await Task.Delay(120);
        Assert.Equal(0, Volatile.Read(ref openCalls));

        static Task<SynthesizerCallResult> StartMidFlight(
            FakeSynthesizerAdapter adapter,
            TaskCompletionSource started,
            TaskCompletionSource<SynthesizerCallResult> finish)
        {
            adapter.RaiseConnected();
            started.TrySetResult();
            return finish.Task;
        }
    }

    [Fact]
    public async Task MultiResourceFailover_SwitchesOneWayOnNonTransientError_AndOnlyTurnsAlertWhenAllExhausted()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "Primary", Key = "k1", Region = "southeastasia" },
            new() { Name = "Backup-1", Key = "k2", Region = "eastasia" },
            new() { Name = "Backup-2", Key = "k3", Region = "eastus" },
        ];

        var speakOrder = new List<int>();
        var openOrder = new List<int>();
        var adaptersByResource = new Dictionary<int, FakeSynthesizerAdapter>();
        var primaryOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backup2IdleReconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int backup1Calls = 0;

        using var engine = new AzureSpeechEngine(
            resources,
            resourceIndex =>
            {
                var adapter = new FakeSynthesizerAdapter(
                    onOpenConnection: () =>
                    {
                        lock (openOrder)
                        {
                            openOrder.Add(resourceIndex);
                        }

                        if (resourceIndex == 0)
                        {
                            primaryOpen.TrySetResult();
                        }
                        else if (resourceIndex == 2)
                        {
                            backup2IdleReconnect.TrySetResult();
                        }
                    },
                    onSpeak: _ =>
                    {
                        lock (speakOrder)
                        {
                            speakOrder.Add(resourceIndex);
                        }

                        return resourceIndex switch
                        {
                            // Primary fails with QuotaExceeded -> fails over immediately to Backup-1.
                            0 => Task.FromResult(new SynthesizerCallResult(
                                Completed: false,
                                Canceled: true,
                                CancellationSummary: "Quota exceeded",
                                CancellationReason: CancellationReason.Error,
                                ErrorCode: CancellationErrorCode.Forbidden,
                                ErrorDetails: "Out of call volume quota")),
                            // Backup-1 succeeds on first call, then fails with 403 on second call -> fails over to Backup-2.
                            1 => Interlocked.Increment(ref backup1Calls) == 1
                                ? Task.FromResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null))
                                : Task.FromResult(new SynthesizerCallResult(
                                    Completed: false,
                                    Canceled: true,
                                    CancellationSummary: "HTTP 403",
                                    CancellationReason: CancellationReason.Error,
                                    ErrorCode: CancellationErrorCode.AuthenticationFailure,
                                    ErrorDetails: "WebSocket upgrade failed: Authentication error (403).")),
                            // Backup-2 succeeds on first call, then fails with 429 on second call (all exhausted).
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
            idleReconnectBaseDelay: TimeSpan.FromMilliseconds(15));

        // Preconnect only warms Primary (index 0), never standby backups.
        engine.Preconnect();
        await primaryOpen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        adaptersByResource[0].RaiseConnected();
        Assert.Equal([0], openOrder);
        Assert.Null(engine.ActiveFallbackResourceName);

        // 1. Utterance #1: Primary hits Forbidden -> same-call failover to Backup-1 -> succeeds!
        SpeechChunkResult r1 = await engine.SpeakSsmlAsync("<speak>1</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Completed, r1.Outcome);
        Assert.Equal([0, 1], speakOrder);
        Assert.True(adaptersByResource[0].Disposed);
        Assert.Equal("Backup-1", engine.ActiveFallbackResourceName);

        // 2. Utterance #2: stays on Backup-1 (one-way, never retries Primary), Backup-1 hits 403 -> fails over to Backup-2 -> succeeds!
        SpeechChunkResult r2 = await engine.SpeakSsmlAsync("<speak>2</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Completed, r2.Outcome);
        Assert.Equal([0, 1, 1, 2], speakOrder);
        Assert.True(adaptersByResource[1].Disposed);
        Assert.Equal("Backup-2", engine.ActiveFallbackResourceName);

        // Idle disconnect on active Backup-2 triggers background reconnect on Backup-2 (not Primary).
        adaptersByResource[2].RaiseConnected();
        adaptersByResource[2].RaiseDisconnected();
        await backup2IdleReconnect.Task.WaitAsync(TimeSpan.FromSeconds(5));
        adaptersByResource[2].RaiseConnected();
        Assert.Contains(2, openOrder);

        // 3. Utterance #3: final resource Backup-2 hits 429 -> returns RateOrQuotaLimited and suppresses background reconnect.
        SpeechChunkResult r3 = await engine.SpeakSsmlAsync("<speak>3</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.RateOrQuotaLimited, r3.Outcome);
        Assert.Equal("Backup-2", engine.ActiveFallbackResourceName);

        int openCountBeforePreconnect = openOrder.Count;
        engine.Preconnect();
        await Task.Delay(60);
        Assert.Equal(openCountBeforePreconnect, openOrder.Count);
    }

    [Fact]
    public async Task MultiResourceFailover_TransientFailureOnPrimary_DoesNotFailOverToBackup()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "Primary", Key = "k1", Region = "southeastasia" },
            new() { Name = "Backup", Key = "k2", Region = "eastasia" },
        ];

        var calledIndices = new List<int>();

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
            NullAppLogger.Instance);

        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak>hi</speak>", CancellationToken.None);

        Assert.Equal(SpeechSynthesisOutcome.Failed, result.Outcome);
        Assert.Equal([0], calledIndices);
        Assert.Null(engine.ActiveFallbackResourceName);
    }

    [Fact]
    public async Task MultiResourceFailover_StopRequestedDuringFailedAdapterDisposal_AbortsFailoverWithoutStartingBackup()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "Primary", Key = "k1", Region = "southeastasia" },
            new() { Name = "Backup", Key = "k2", Region = "eastasia" },
        ];

        var calledIndices = new List<int>();
        var backupPreconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AzureSpeechEngine? engine = null;

        engine = new AzureSpeechEngine(
            resources,
            resourceIndex => new FakeSynthesizerAdapter(
                onOpenConnection: () =>
                {
                    if (resourceIndex == 1)
                    {
                        backupPreconnected.TrySetResult();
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
                    // Simulate StopAsync() arriving while the failed Primary adapter is being disposed before Backup starts.
                    if (resourceIndex == 0)
                    {
                        engine!.StopAsync().GetAwaiter().GetResult();
                    }
                }),
            NullAppLogger.Instance);

        using (engine)
        {
            SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak>hi</speak>", CancellationToken.None);

            Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
            Assert.Equal([0], calledIndices);
            Assert.Equal("Backup", engine.ActiveFallbackResourceName);

            // Background reconnect must NOT be suppressed because Backup was never exhausted.
            engine.Preconnect();
            await backupPreconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task MultiResourceFailover_TokenCanceledDuringNonTransientFailure_ReturnsCanceledWithoutSuppressingReconnect()
    {
        AzureSpeechResourceConfig[] resources =
        [
            new() { Name = "Primary", Key = "k1", Region = "southeastasia" },
            new() { Name = "Backup", Key = "k2", Region = "eastasia" },
        ];

        using var cts = new CancellationTokenSource();
        var openCount = 0;
        var openSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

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
                    // Cancel token concurrently as Primary reports a non-canceled error payload.
                    cts.Cancel();
                    return Task.FromResult(new SynthesizerCallResult(
                        Completed: false,
                        Canceled: false,
                        CancellationSummary: "Quota exceeded",
                        CancellationReason: CancellationReason.Error,
                        ErrorCode: CancellationErrorCode.Forbidden,
                        ErrorDetails: "Out of call volume quota"));
                }),
            NullAppLogger.Instance);

        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak>hi</speak>", cts.Token);

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
        Assert.Null(engine.ActiveFallbackResourceName);

        // Suppression must not have been latched on cancellation.
        engine.Preconnect();
        await openSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref openCount));
    }

    [Fact]
    public async Task RealAzureSpeechEngine_PreCanceledTokenAndDispose_SucceedsWithoutNetworkCall()
    {
        var config = new AzureSpeechConfig
        {
            Resources =
            [
                new AzureSpeechResourceConfig { Name = "Primary", Key = "dummy-local-key", Region = "southeastasia" },
                new AzureSpeechResourceConfig { Name = "Backup", Key = "dummy-backup-key", Region = "eastasia" },
            ],
            VoiceName = AppConfig.DefaultVoiceName,
        };

        using var engine = new AzureSpeechEngine(config, NullAppLogger.Instance);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        SpeechChunkResult result = await engine.SpeakSsmlAsync("<speak/>", cts.Token);
        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, result.Outcome);
        Assert.Null(engine.ActiveFallbackResourceName);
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
