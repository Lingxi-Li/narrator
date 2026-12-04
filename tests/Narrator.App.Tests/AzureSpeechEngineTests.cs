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

        SpeechSynthesisOutcome outcome = await engine.SpeakSsmlAsync("<speak/>", cts.Token);

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, outcome);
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

        SpeechSynthesisOutcome outcome = await engine.SpeakSsmlAsync("<speak/>", cts.Token);

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, outcome);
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
        Task<SpeechSynthesisOutcome> speakTask = engine.SpeakSsmlAsync("<speak/>", cts.Token);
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
        SpeechSynthesisOutcome outcome = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        await explicitStop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, outcome);
        Assert.Equal(1, Volatile.Read(ref stopCalls));
    }

    [Fact]
    public async Task SpeakSsmlAsync_NonUserFailure_DisposesFaultedSynthesizerAndRecreatesOnNextCall()
    {
        var createdAdapters = new List<FakeSynthesizerAdapter>();
        int callCount = 0;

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
                                : new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null));
                    });
                createdAdapters.Add(adapter);
                return adapter;
            },
            NullAppLogger.Instance);

        SpeechSynthesisOutcome first = await engine.SpeakSsmlAsync("<speak>1</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Failed, first);
        Assert.Single(createdAdapters);
        Assert.True(createdAdapters[0].Disposed, "Faulted synthesizer should be disposed immediately after drain.");

        SpeechSynthesisOutcome second = await engine.SpeakSsmlAsync("<speak>2</speak>", CancellationToken.None);
        Assert.Equal(SpeechSynthesisOutcome.Completed, second);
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

        Task<SpeechSynthesisOutcome> speakTask = engine.SpeakSsmlAsync("<speak/>", CancellationToken.None);

        // Speak must wait while the background handshake is still in progress rather than restarting it.
        await Task.Delay(60);
        Assert.False(speakCalled.Task.IsCompleted);

        adapter!.RaiseConnected();
        SpeechSynthesisOutcome outcome = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SpeechSynthesisOutcome.Completed, outcome);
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
        SpeechSynthesisOutcome outcome = await engine.SpeakSsmlAsync("<speak/>", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SpeechSynthesisOutcome.Completed, outcome);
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
        Task<SpeechSynthesisOutcome> speakTask = engine.SpeakSsmlAsync("<speak/>", cts.Token);
        await Task.Delay(40);
        cts.Cancel();

        SpeechSynthesisOutcome outcome = await speakTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, outcome);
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
        Task<SpeechSynthesisOutcome> speakTask = engine.SpeakSsmlAsync("<speak/>", cts.Token);
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cts.Cancel();
        SpeechSynthesisOutcome outcome = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, outcome);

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

        Task<SpeechSynthesisOutcome> speakTask = engine.SpeakSsmlAsync("<speak/>", CancellationToken.None);
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Stop races a Completed result and disconnects the socket while _inSpeakCall is true.
        Task stopTask = engine.StopAsync();
        await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        finishSpeak.TrySetResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null));
        releaseStop.TrySetResult();

        SpeechSynthesisOutcome outcome = await speakTask.WaitAsync(TimeSpan.FromSeconds(5));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SpeechSynthesisOutcome.Completed, outcome);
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
        Task<SpeechSynthesisOutcome> speakTask = engine.SpeakSsmlAsync("<speak/>", CancellationToken.None);
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Release the delayed background pre-connect; it must observe active foreground synthesis and skip OpenConnection.
        releasePreconnect.Set();
        await Task.Delay(60);
        Assert.Equal(0, Volatile.Read(ref openCalls));

        releaseSpeak.TrySetResult(new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null));
        Assert.Equal(SpeechSynthesisOutcome.Completed, await speakTask.WaitAsync(TimeSpan.FromSeconds(5)));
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

    [Fact]
    public async Task RealAzureSpeechEngine_PreCanceledTokenAndDispose_SucceedsWithoutNetworkCall()
    {
        var config = new AzureSpeechConfig
        {
            Key = "dummy-local-key",
            Region = "southeastasia",
            VoiceName = AppConfig.DefaultVoiceName,
        };

        using var engine = new AzureSpeechEngine(config, NullAppLogger.Instance);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        SpeechSynthesisOutcome outcome = await engine.SpeakSsmlAsync("<speak/>", cts.Token);
        Assert.Equal(SpeechSynthesisOutcome.CanceledByUser, outcome);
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
