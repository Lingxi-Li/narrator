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

        public FakeSynthesizerAdapter(
            Func<string, Task<SynthesizerCallResult>>? onSpeak = null,
            Func<Task>? onStop = null)
        {
            _onSpeak = onSpeak ?? (_ => Task.FromResult(new SynthesizerCallResult(true, false, null)));
            _onStop = onStop ?? (() => Task.CompletedTask);
        }

        public bool Disposed { get; private set; }

        public Task<SynthesizerCallResult> SpeakSsmlAsync(string ssml) => _onSpeak(ssml);

        public Task StopSpeakingAsync() => _onStop();

        public void Dispose() => Disposed = true;
    }
}
