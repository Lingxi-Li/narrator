using System.Collections.Concurrent;
using Narrator.Core.Config;
using Narrator.Core.Playback;
using Xunit;

namespace Narrator.Core.Tests;

public sealed class PlaybackCoordinatorTests
{
    private static AppConfig CreateConfig(string rulesJson = "[]", int maxChunkLength = 200)
    {
        string json = $$"""
            {
              "azureSpeech": {
                "key": "test-key",
                "region": "southeastasia"
              },
              "ssml": {
                "maxChunkLength": {{maxChunkLength}}
              },
              "textProcessing": {
                "rules": {{rulesJson}}
              }
            }
            """;

        ConfigLoadResult loaded = ConfigLoader.LoadFromJson(json);
        Assert.True(loaded.IsSuccess, string.Join("; ", loaded.Errors));
        return loaded.Config!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\r\n  ")]
    public void OnHotkeyPressed_EmptyOrWhitespaceClipboard_RemainsIdleWithZeroEngineCalls(string? clipboardText)
    {
        var clipboard = new StubClipboardReader(clipboardText);
        var engine = new FakeSpeechEngine();
        var states = new ConcurrentQueue<PlaybackState>();
        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += states.Enqueue;
        coordinator.Configure(CreateConfig(), engine);

        coordinator.OnHotkeyPressed();

        Assert.Equal(PlaybackState.Idle, coordinator.State);
        Assert.Empty(states);
        Assert.Empty(engine.ReceivedSsml);
        Assert.Equal(0, engine.StopCalls);
    }

    [Theory]
    [InlineData("\u0001\u0002")]
    [InlineData("STRIP_ME")]
    public async Task OnHotkeyPressed_EmptiedAfterProcessing_CompletesNaturallyWithZeroEngineCalls(string clipboardText)
    {
        var clipboard = new StubClipboardReader(clipboardText);
        var engine = new FakeSpeechEngine();
        var idleReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new ConcurrentQueue<PlaybackState>();

        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += s =>
        {
            states.Enqueue(s);
            if (s == PlaybackState.Idle)
            {
                idleReached.TrySetResult();
            }
        };
        coordinator.Configure(
            CreateConfig("""[{ "name": "Strip", "pattern": "STRIP_ME", "replacement": "" }]"""),
            engine);

        coordinator.OnHotkeyPressed();
        await idleReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([PlaybackState.Preparing, PlaybackState.Idle], states.ToArray());
        Assert.Equal(PlaybackState.Idle, coordinator.State);
        Assert.Empty(engine.ReceivedSsml);
        Assert.Equal(0, engine.StopCalls);
    }

    [Fact]
    public async Task OnHotkeyPressed_FastCompletionRepeatedly_AlwaysPublishesOrderedStateTransitions()
    {
        var clipboard = new StubClipboardReader("Quick");
        var engine = new FakeSpeechEngine();
        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.Configure(CreateConfig(), engine);

        for (int i = 0; i < 40; i++)
        {
            var states = new ConcurrentQueue<PlaybackState>();
            var idleReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<PlaybackState> handler = s =>
            {
                states.Enqueue(s);
                if (s == PlaybackState.Idle)
                {
                    idleReached.TrySetResult();
                }
            };

            coordinator.StateChanged += handler;
            try
            {
                coordinator.OnHotkeyPressed();
                await idleReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal([PlaybackState.Preparing, PlaybackState.Speaking, PlaybackState.Idle], states.ToArray());
            }
            finally
            {
                coordinator.StateChanged -= handler;
            }
        }
    }

    [Fact]
    public async Task StopAndWaitAsync_WithBlockingCancellationCallback_RespectsDeadlineWithoutBlockingCaller()
    {
        var clipboard = new StubClipboardReader("Blocking cancel callback");
        var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeak = new TaskCompletionSource<SpeechSynthesisOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new ManualResetEventSlim(false);

        var engine = new FakeSpeechEngine(onSpeak: (_, ct) =>
        {
            ct.Register(() => releaseCallback.Wait(TimeSpan.FromSeconds(5)));
            speakStarted.TrySetResult();
            return releaseSpeak.Task;
        });

        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.Configure(CreateConfig(), engine);

        coordinator.OnHotkeyPressed();
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool drained = await coordinator.StopAndWaitAsync(TimeSpan.FromMilliseconds(50));
        sw.Stop();

        Assert.False(drained);
        Assert.True(sw.ElapsedMilliseconds < 300, $"StopAndWaitAsync took {sw.ElapsedMilliseconds}ms and overran its 50ms deadline.");

        releaseCallback.Set();
        releaseSpeak.TrySetResult(SpeechSynthesisOutcome.CanceledByUser);
        Assert.True(await coordinator.StopAndWaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task OnHotkeyPressed_ValidText_TransitionsIdlePreparingSpeakingIdle()
    {
        var clipboard = new StubClipboardReader("Hello narrator");
        var engine = new FakeSpeechEngine();
        var states = new ConcurrentQueue<PlaybackState>();
        var idleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += s =>
        {
            states.Enqueue(s);
            if (s == PlaybackState.Idle)
            {
                idleTcs.TrySetResult();
            }
        };
        coordinator.Configure(CreateConfig(), engine);

        coordinator.OnHotkeyPressed();
        await idleTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(engine.ReceivedSsml);
        Assert.Contains("Hello narrator", engine.ReceivedSsml[0]);
        Assert.Equal([PlaybackState.Preparing, PlaybackState.Speaking, PlaybackState.Idle], states.ToArray());
        Assert.Equal(PlaybackState.Idle, coordinator.State);
    }

    [Fact]
    public async Task OnHotkeyPressed_WhileSpeaking_StaysStoppingUntilBothSpeakAndStopFinish()
    {
        var clipboard = new StubClipboardReader("Interrupt me please");
        var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeak = new TaskCompletionSource<SpeechSynthesisOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var engine = new FakeSpeechEngine(
            onSpeak: (_, ct) =>
            {
                speakStarted.TrySetResult();
                return releaseSpeak.Task;
            },
            onStop: () =>
            {
                stopCalled.TrySetResult();
                return releaseStop.Task;
            });

        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += s =>
        {
            if (s == PlaybackState.Idle)
            {
                idleReached.TrySetResult();
            }
        };
        coordinator.Configure(CreateConfig(), engine);

        coordinator.OnHotkeyPressed();
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackState.Speaking, coordinator.State);

        // Press hotkey to stop.
        coordinator.OnHotkeyPressed();
        Assert.Equal(PlaybackState.Stopping, coordinator.State);
        await stopCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Pressing again while Stopping must be ignored.
        coordinator.OnHotkeyPressed();
        Assert.Equal(PlaybackState.Stopping, coordinator.State);

        // Finish SpeakSsmlAsync first; coordinator must remain Stopping while StopAsync is still running.
        releaseSpeak.TrySetResult(SpeechSynthesisOutcome.CanceledByUser);
        await Task.Delay(50);
        Assert.Equal(PlaybackState.Stopping, coordinator.State);
        Assert.False(idleReached.Task.IsCompleted);

        // Now complete StopAsync -> coordinator transitions to Idle.
        releaseStop.TrySetResult();
        await idleReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackState.Idle, coordinator.State);
        Assert.Single(engine.ReceivedSsml);
    }

    [Fact]
    public async Task OnHotkeyPressed_EngineFailureOnFirstChunk_AbortsRemainingChunks()
    {
        string twoChunks = new string('a', 180) + "\n\n" + new string('b', 180);
        var clipboard = new StubClipboardReader(twoChunks);
        var idleReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var engine = new FakeSpeechEngine(onSpeak: (_, _) => Task.FromResult(SpeechSynthesisOutcome.Failed));
        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += s =>
        {
            if (s == PlaybackState.Idle)
            {
                idleReached.TrySetResult();
            }
        };
        coordinator.Configure(CreateConfig(maxChunkLength: 200), engine);

        coordinator.OnHotkeyPressed();
        await idleReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(engine.ReceivedSsml);
        Assert.Equal(PlaybackState.Idle, coordinator.State);
    }

    [Fact]
    public async Task OnHotkeyPressed_EngineThrowsException_ResetsToIdleAndAbortsRemainingChunks()
    {
        string twoChunks = new string('a', 180) + "\n\n" + new string('b', 180);
        var clipboard = new StubClipboardReader(twoChunks);
        var idleReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var engine = new FakeSpeechEngine(onSpeak: (_, _) => Task.FromException<SpeechSynthesisOutcome>(new InvalidOperationException("boom")));
        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += s =>
        {
            if (s == PlaybackState.Idle)
            {
                idleReached.TrySetResult();
            }
        };
        coordinator.Configure(CreateConfig(maxChunkLength: 200), engine);

        coordinator.OnHotkeyPressed();
        await idleReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(engine.ReceivedSsml);
        Assert.Equal(PlaybackState.Idle, coordinator.State);
    }

    [Fact]
    public async Task StopAndWaitAsync_ReturnsFalseOnTimeoutAndTrueAfterDrain()
    {
        var clipboard = new StubClipboardReader("Long utterance");
        var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeak = new TaskCompletionSource<SpeechSynthesisOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        var engine = new FakeSpeechEngine(onSpeak: (_, _) =>
        {
            speakStarted.TrySetResult();
            return releaseSpeak.Task;
        });

        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.Configure(CreateConfig(), engine);

        coordinator.OnHotkeyPressed();
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        bool drainedEarly = await coordinator.StopAndWaitAsync(TimeSpan.FromMilliseconds(50));
        Assert.False(drainedEarly);

        releaseSpeak.TrySetResult(SpeechSynthesisOutcome.CanceledByUser);
        bool drainedAfter = await coordinator.StopAndWaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(drainedAfter);
        Assert.Equal(PlaybackState.Idle, coordinator.State);
    }

    private sealed class StubClipboardReader(string? text) : IClipboardReader
    {
        public string? TryReadText() => text;
    }

    private sealed class FakeSpeechEngine : ISpeechEngine
    {
        private readonly Func<string, CancellationToken, Task<SpeechSynthesisOutcome>> _onSpeak;
        private readonly Func<Task> _onStop;

        public FakeSpeechEngine(
            Func<string, CancellationToken, Task<SpeechSynthesisOutcome>>? onSpeak = null,
            Func<Task>? onStop = null)
        {
            _onSpeak = onSpeak ?? ((_, _) => Task.FromResult(SpeechSynthesisOutcome.Completed));
            _onStop = onStop ?? (() => Task.CompletedTask);
        }

        private int _stopCalls;

        public List<string> ReceivedSsml { get; } = [];
        public int StopCalls => Volatile.Read(ref _stopCalls);

        public void Preconnect()
        {
        }

        public Task<SpeechSynthesisOutcome> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken)
        {
            lock (ReceivedSsml)
            {
                ReceivedSsml.Add(ssml);
            }

            return _onSpeak(ssml, cancellationToken);
        }

        public Task StopAsync()
        {
            Interlocked.Increment(ref _stopCalls);
            return _onStop();
        }

        public void Dispose()
        {
        }
    }
}
