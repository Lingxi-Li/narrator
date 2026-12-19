using System.Collections.Concurrent;
using System.Xml.Linq;
using Narrator.Core.Config;
using Narrator.Core.Playback;
using Xunit;

namespace Narrator.Core.Tests;

public sealed class PlaybackCoordinatorTests
{
    private const string MultiChunkSsml = """{ "maxChunkLength": 200, "maxUtteranceDurationSeconds": 60 }""";

    private static AppConfig CreateConfig(string rulesJson = "[]", string ssmlJson = """{ "maxChunkLength": 200 }""")
    {
        string json = $$"""
            {
              "azureSpeech": {
                "region": "southeastasia",
                "resources": [{ "name": "Primary", "key": "test-key" }]
              },
              "ssml": {{ssmlJson}},
              "textProcessing": {
                "groups": [
                  {
                    "name": "Test rules",
                    "description": "Unit test rule group.",
                    "rules": {{rulesJson}}
                  }
                ]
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
    [InlineData("\u2500 \u2022 \u2500")]
    [InlineData("\u2026\u2026\uFF01\uFF01\uFF01")]
    [InlineData("\u201C ...?! \u201D")]
    [InlineData("\u201C\u2026\u2026\u201D\uFF01")]
    [InlineData("\u300C?\u300D\u2026")]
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
        Assert.Equal(0, engine.BeginUtteranceCalls);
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
        // The normalized sentences fit in one 200-character chunk; the original paragraphs do not.
        string first = new string('a', 120) + ".";
        string second = new string('b', 78);
        var clipboard = new StubClipboardReader(first + "\n\n" + second);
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

        string ssml = Assert.Single(engine.ReceivedSsml);
        Assert.Equal(first + " " + second, XElement.Parse(ssml).Value);
        Assert.Equal([PlaybackState.Preparing, PlaybackState.Speaking, PlaybackState.Idle], states.ToArray());
        Assert.Equal(PlaybackState.Idle, coordinator.State);
    }

    [Theory]
    [InlineData('\u4E2D', 100, false)]
    [InlineData('\u4E2D', 101, true)]
    [InlineData('a', 301, true)]
    public async Task OnHotkeyPressed_DefaultLimitChecksWholeProcessedTextBeforeChunking(char character, int count, bool tooLong)
    {
        string text = new(character, count);
        AppConfig config = CreateConfig("""
            [
              { "pattern": "prefix:", "replacement": "" },
              { "pattern": "Text too long", "replacement": "changed" }
            ]
            """);

        string spoken = await SpeakSingleChunkAsync("prefix:" + text, config);

        Assert.Equal(tooLong ? "Text too long" : text, spoken);
    }

    [Theory]
    [InlineData(800, "\u4E2DA")]
    [InlineData(801, "Text too long")]
    public async Task OnHotkeyPressed_CustomLimitScalesSpeechButNotCjkLatinPauses(int breakMs, string expected)
    {
        AppConfig config = CreateConfig(ssmlJson: $$"""
            { "rate": "2.0", "cjkLatinBreakMs": {{breakMs}}, "maxUtteranceDurationSeconds": 1 }
            """);

        Assert.Equal(expected, await SpeakSingleChunkAsync("\u4E2D A", config));
    }

    private static async Task<string> SpeakSingleChunkAsync(string clipboardText, AppConfig config)
    {
        var engine = new FakeSpeechEngine();
        var coordinator = new PlaybackCoordinator(new StubClipboardReader(clipboardText));
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.StateChanged += state =>
        {
            if (state == PlaybackState.Idle)
            {
                idle.TrySetResult();
            }
        };
        coordinator.Configure(config, engine);

        coordinator.OnHotkeyPressed();
        await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));

        return XElement.Parse(Assert.Single(engine.ReceivedSsml)).Value;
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
        coordinator.Configure(CreateConfig(ssmlJson: MultiChunkSsml), engine);

        coordinator.OnHotkeyPressed();
        await idleReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(engine.ReceivedSsml);
        Assert.Equal(PlaybackState.Idle, coordinator.State);
    }

    [Fact]
    public async Task OnHotkeyPressed_EngineThrowsException_ResetsToIdleAbortsRemainingChunksAndReportsUnexpectedException()
    {
        string twoChunks = new string('a', 180) + "\n\n" + new string('b', 180);
        var clipboard = new StubClipboardReader(twoChunks);
        var idleReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? faultContext = null;
        Exception? faultException = null;

        var boom = new InvalidOperationException("boom");
        var engine = new FakeSpeechEngine(onSpeak: (_, _) => Task.FromException<SpeechSynthesisOutcome>(boom));
        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.UnexpectedExceptionOccurred += (ctx, ex) =>
        {
            faultContext = ctx;
            faultException = ex;
        };
        coordinator.StateChanged += s =>
        {
            if (s == PlaybackState.Idle)
            {
                idleReached.TrySetResult();
            }
        };
        coordinator.Configure(CreateConfig(ssmlJson: MultiChunkSsml), engine);

        coordinator.OnHotkeyPressed();
        await idleReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(engine.ReceivedSsml);
        Assert.Equal(PlaybackState.Idle, coordinator.State);
        Assert.NotNull(faultContext);
        Assert.Same(boom, faultException);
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

    [Theory]
    [InlineData(SpeechSynthesisOutcome.QuotaExceeded, SpeechAlertKind.QuotaExceeded)]
    [InlineData(SpeechSynthesisOutcome.QuotaOrAccessDenied, SpeechAlertKind.QuotaOrAccessDenied)]
    [InlineData(SpeechSynthesisOutcome.AuthenticationError, SpeechAlertKind.AuthenticationError)]
    [InlineData(SpeechSynthesisOutcome.RateOrQuotaLimited, SpeechAlertKind.RateOrQuotaLimited)]
    public async Task OnHotkeyPressed_AlertOutcomeOnFirstChunk_LatchesAlertBeforeIdleAndAbortsRemainingChunks(
        SpeechSynthesisOutcome outcome,
        SpeechAlertKind expectedAlert)
    {
        string twoChunks = new string('a', 180) + "\n\n" + new string('b', 180);
        var clipboard = new StubClipboardReader(twoChunks);
        SpeechAlertKind alertObservedOnIdle = SpeechAlertKind.None;
        var idleReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var engine = new FakeSpeechEngine(onSpeak: (_, _) => Task.FromResult(outcome));
        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += s =>
        {
            if (s == PlaybackState.Idle)
            {
                alertObservedOnIdle = coordinator.ActiveAlert;
                idleReached.TrySetResult();
            }
        };
        coordinator.Configure(CreateConfig(ssmlJson: MultiChunkSsml), engine);

        coordinator.OnHotkeyPressed();
        await idleReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(engine.ReceivedSsml);
        Assert.Equal(expectedAlert, alertObservedOnIdle);
        Assert.Equal(expectedAlert, coordinator.ActiveAlert);
    }

    [Fact]
    public async Task ActiveAlert_ChunkGranularityAndPreservationRules_BehaveDeterministically()
    {
        string twoChunks = new string('a', 180) + "\n\n" + new string('b', 180);
        var clipboard = new MutableClipboardReader(twoChunks);
        var outcomes = new Queue<SpeechSynthesisOutcome>();
        var idleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var engine = new FakeSpeechEngine(onSpeak: (_, _) => Task.FromResult(outcomes.Dequeue()));
        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += s =>
        {
            if (s == PlaybackState.Idle)
            {
                idleTcs.TrySetResult();
            }
        };
        coordinator.Configure(CreateConfig(ssmlJson: MultiChunkSsml), engine);

        async Task RunUtteranceAsync(params SpeechSynthesisOutcome[] chunkOutcomes)
        {
            foreach (SpeechSynthesisOutcome o in chunkOutcomes)
            {
                outcomes.Enqueue(o);
            }

            idleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            coordinator.OnHotkeyPressed();
            await idleTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // 1. Quota error latches alert.
        await RunUtteranceAsync(SpeechSynthesisOutcome.QuotaExceeded);
        Assert.Equal(SpeechAlertKind.QuotaExceeded, coordinator.ActiveAlert);

        // 2. Empty clipboard leaves latch unchanged.
        clipboard.Text = "   ";
        coordinator.OnHotkeyPressed();
        Assert.Equal(SpeechAlertKind.QuotaExceeded, coordinator.ActiveAlert);

        // 3. Generic Failed on chunk 1 preserves existing latch.
        clipboard.Text = twoChunks;
        await RunUtteranceAsync(SpeechSynthesisOutcome.Failed);
        Assert.Equal(SpeechAlertKind.QuotaExceeded, coordinator.ActiveAlert);

        // 4. Cancel on chunk 1 before completion preserves existing latch.
        await RunUtteranceAsync(SpeechSynthesisOutcome.CanceledByUser);
        Assert.Equal(SpeechAlertKind.QuotaExceeded, coordinator.ActiveAlert);

        // 5. Chunk 1 Completed -> Chunk 2 Failed clears alert because Chunk 1 proved service works.
        await RunUtteranceAsync(SpeechSynthesisOutcome.Completed, SpeechSynthesisOutcome.Failed);
        Assert.Equal(SpeechAlertKind.None, coordinator.ActiveAlert);

        // 6. Chunk 1 Completed -> Chunk 2 QuotaExceeded re-latches alert.
        await RunUtteranceAsync(SpeechSynthesisOutcome.Completed, SpeechSynthesisOutcome.QuotaExceeded);
        Assert.Equal(SpeechAlertKind.QuotaExceeded, coordinator.ActiveAlert);

        // 7. Chunk 1 Completed -> Chunk 2 CanceledByUser clears alert.
        await RunUtteranceAsync(SpeechSynthesisOutcome.Completed, SpeechSynthesisOutcome.CanceledByUser);
        Assert.Equal(SpeechAlertKind.None, coordinator.ActiveAlert);
    }

    [Fact]
    public async Task Configure_ClearsActiveAlertAndIgnoresStaleSessionOutcome()
    {
        var clipboard = new StubClipboardReader("Stale test");
        var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeak = new TaskCompletionSource<SpeechSynthesisOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var oldEngine = new FakeSpeechEngine(onSpeak: (_, _) =>
        {
            speakStarted.TrySetResult();
            return releaseSpeak.Task;
        });
        var newEngine = new FakeSpeechEngine();

        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += s =>
        {
            if (s == PlaybackState.Idle)
            {
                idleReached.TrySetResult();
            }
        };
        coordinator.Configure(CreateConfig(), oldEngine);

        coordinator.OnHotkeyPressed();
        await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Swap configuration while old session is still completing -> increments _configGeneration and clears alert.
        coordinator.Configure(CreateConfig(), newEngine);
        releaseSpeak.TrySetResult(SpeechSynthesisOutcome.QuotaExceeded);
        await idleReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SpeechAlertKind.None, coordinator.ActiveAlert);
    }

    [Fact]
    public async Task LastUtteranceCache_ReplaysMultiChunkLocallyWithZeroEngineCalls_AndSupportsInstantStop()
    {
        string twoChunks = new string('a', 180) + "\n\n" + new string('b', 180);
        var clipboard = new MutableClipboardReader(twoChunks);
        byte[] wav1 = [1, 2, 3, 4];
        byte[] wav2 = [5, 6, 7, 8];
        int chunkIndex = 0;

        var engine = new FakeSpeechEngine(onSpeakChunk: (_, _) =>
        {
            byte[] wav = Interlocked.Increment(ref chunkIndex) == 1 ? wav1 : wav2;
            return Task.FromResult(new SpeechChunkResult(SpeechSynthesisOutcome.Completed, wav));
        });

        var player = new FakeAudioPlayer();
        var coordinator = new PlaybackCoordinator(clipboard, audioPlayer: player);
        coordinator.Configure(CreateConfig(ssmlJson: MultiChunkSsml), engine);

        async Task RunAndWaitIdleAsync()
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<PlaybackState> handler = s => { if (s == PlaybackState.Idle) idle.TrySetResult(); };
            coordinator.StateChanged += handler;
            try
            {
                coordinator.OnHotkeyPressed();
                await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                coordinator.StateChanged -= handler;
            }
        }

        // 1. First trigger synthesizes both chunks via engine and caches the full utterance.
        await RunAndWaitIdleAsync();
        Assert.Equal(2, engine.ReceivedSsml.Count);
        Assert.Empty(player.PlayedBuffers);

        // 2. Second trigger with identical clipboard replays both chunks locally with 0 engine calls.
        await RunAndWaitIdleAsync();
        Assert.Equal(2, engine.ReceivedSsml.Count);
        Assert.Equal(0, engine.StopCalls);
        Assert.Equal([wav1, wav2], player.PlayedBuffers);

        // 3. Interrupting cached playback stops local player immediately without calling engine.StopAsync.
        var playStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleAfterStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.OnPlay = async (_, ct) =>
        {
            playStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        };

        coordinator.StateChanged += s => { if (s == PlaybackState.Idle) idleAfterStop.TrySetResult(); };
        coordinator.OnHotkeyPressed();
        await playStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackState.Speaking, coordinator.State);

        coordinator.OnHotkeyPressed();
        await idleAfterStop.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, engine.ReceivedSsml.Count);
        Assert.Equal(0, engine.StopCalls);
    }

    [Fact]
    public async Task LastUtteranceCache_PreservesCacheOnFailedOrCanceledUtterance_AndDoesNotClearLatchedAlertOnCacheHit()
    {
        var clipboard = new MutableClipboardReader("Cached phrase");
        byte[] wav = [10, 20, 30];
        var nextResults = new Queue<SpeechChunkResult>();
        nextResults.Enqueue(new SpeechChunkResult(SpeechSynthesisOutcome.Completed, wav));
        nextResults.Enqueue(new SpeechChunkResult(SpeechSynthesisOutcome.QuotaExceeded));

        var engine = new FakeSpeechEngine(onSpeakChunk: (_, _) => Task.FromResult(nextResults.Dequeue()));
        var player = new FakeAudioPlayer();
        var coordinator = new PlaybackCoordinator(clipboard, audioPlayer: player);
        coordinator.Configure(CreateConfig(), engine);

        async Task RunAndWaitIdleAsync()
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<PlaybackState> handler = s => { if (s == PlaybackState.Idle) idle.TrySetResult(); };
            coordinator.StateChanged += handler;
            try
            {
                coordinator.OnHotkeyPressed();
                await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                coordinator.StateChanged -= handler;
            }
        }

        // 1. Cache utterance A.
        await RunAndWaitIdleAsync();
        Assert.Single(engine.ReceivedSsml);
        Assert.Equal(SpeechAlertKind.None, coordinator.ActiveAlert);

        // 2. Utterance B fails with QuotaExceeded -> latches alert, does NOT evict cached utterance A.
        clipboard.Text = "Uncached phrase";
        await RunAndWaitIdleAsync();
        Assert.Equal(2, engine.ReceivedSsml.Count);
        Assert.Equal(SpeechAlertKind.QuotaExceeded, coordinator.ActiveAlert);

        // 3. Replaying utterance A hits local cache (0 Azure calls) and keeps QuotaExceeded latched.
        clipboard.Text = "Cached phrase";
        await RunAndWaitIdleAsync();
        Assert.Equal(2, engine.ReceivedSsml.Count);
        Assert.Single(player.PlayedBuffers);
        Assert.Equal(SpeechAlertKind.QuotaExceeded, coordinator.ActiveAlert);
    }

    [Fact]
    public async Task LastUtteranceCache_ClearsOnConfigureAndOversizedUtterance_AndFallsBackWhenFirstChunkPlayerFails()
    {
        var clipboard = new MutableClipboardReader("Small text");
        byte[] smallWav = [1, 2, 3, 4];
        byte[] oversizedWav = new byte[64];

        var engine = new FakeSpeechEngine(onSpeakChunk: (ssml, _) =>
        {
            byte[] audio = ssml.Contains("Huge", StringComparison.Ordinal) ? oversizedWav : smallWav;
            return Task.FromResult(new SpeechChunkResult(SpeechSynthesisOutcome.Completed, audio));
        });

        var player = new FakeAudioPlayer();
        var coordinator = new PlaybackCoordinator(
            clipboard,
            logger: null,
            audioPlayer: player,
            beforePrepareHook: null,
            maxCachedUtteranceBytes: 16);
        coordinator.Configure(CreateConfig(), engine);

        async Task RunAndWaitIdleAsync()
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<PlaybackState> handler = s => { if (s == PlaybackState.Idle) idle.TrySetResult(); };
            coordinator.StateChanged += handler;
            try
            {
                coordinator.OnHotkeyPressed();
                await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                coordinator.StateChanged -= handler;
            }
        }

        // 1. Cache small utterance.
        await RunAndWaitIdleAsync();
        Assert.Single(engine.ReceivedSsml);

        // 2. If local playback throws on chunk 0, invalidate cache and fall back to live synthesis without faulting.
        bool faultReported = false;
        coordinator.UnexpectedExceptionOccurred += (_, _) => faultReported = true;
        player.OnPlay = (_, _) => throw new InvalidOperationException("Audio device error");
        await RunAndWaitIdleAsync();
        Assert.Equal(2, engine.ReceivedSsml.Count);
        Assert.False(faultReported);

        // 3. Normal playback re-cached it; now Configure() clears cache.
        player.OnPlay = null;
        coordinator.Configure(CreateConfig(), engine);
        await RunAndWaitIdleAsync();
        Assert.Equal(3, engine.ReceivedSsml.Count);
        Assert.Empty(player.PlayedBuffers);

        // 4. Oversized completed utterance is not cached and clears previous cached entry.
        clipboard.Text = "Huge text";
        await RunAndWaitIdleAsync();
        Assert.Equal(4, engine.ReceivedSsml.Count);

        clipboard.Text = "Small text";
        await RunAndWaitIdleAsync();
        Assert.Equal(5, engine.ReceivedSsml.Count);
        Assert.Empty(player.PlayedBuffers);
    }

    [Fact]
    public async Task LastUtteranceCache_FinalChunkCompletedRacingUserStop_PreservesPreviousCache()
    {
        var clipboard = new MutableClipboardReader("First cached");
        byte[] wavA = [1, 2, 3, 4];
        byte[] wavB = [9, 9, 9, 9];
        var speakBStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeakB = new TaskCompletionSource<SpeechChunkResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStopB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var engine = new FakeSpeechEngine(
            onSpeakChunk: (ssml, _) =>
            {
                if (ssml.Contains("Second", StringComparison.Ordinal))
                {
                    speakBStarted.TrySetResult();
                    return releaseSpeakB.Task;
                }

                return Task.FromResult(new SpeechChunkResult(SpeechSynthesisOutcome.Completed, wavA));
            },
            onStop: () =>
            {
                stopBEntered.TrySetResult();
                return releaseStopB.Task;
            });

        var player = new FakeAudioPlayer();
        var coordinator = new PlaybackCoordinator(clipboard, audioPlayer: player);
        coordinator.Configure(CreateConfig(), engine);

        async Task RunAndWaitIdleAsync()
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<PlaybackState> handler = s => { if (s == PlaybackState.Idle) idle.TrySetResult(); };
            coordinator.StateChanged += handler;
            try
            {
                coordinator.OnHotkeyPressed();
                await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                coordinator.StateChanged -= handler;
            }
        }

        // 1. Populate cache with utterance A.
        await RunAndWaitIdleAsync();
        Assert.Single(engine.ReceivedSsml);

        // 2. Start utterance B, press stop, and race Completed result against the stop.
        clipboard.Text = "Second interrupted";
        var idleAfterB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<PlaybackState> bHandler = s => { if (s == PlaybackState.Idle) idleAfterB.TrySetResult(); };
        coordinator.StateChanged += bHandler;
        try
        {
            coordinator.OnHotkeyPressed();
            await speakBStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            coordinator.OnHotkeyPressed();
            await stopBEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            releaseSpeakB.TrySetResult(new SpeechChunkResult(SpeechSynthesisOutcome.Completed, wavB));
            releaseStopB.TrySetResult();
            await idleAfterB.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            coordinator.StateChanged -= bHandler;
        }

        // 3. Replaying utterance A still hits the preserved cache (0 additional engine calls).
        clipboard.Text = "First cached";
        await RunAndWaitIdleAsync();
        Assert.Equal(2, engine.ReceivedSsml.Count);
        Assert.Equal([wavA], player.PlayedBuffers);
    }

    [Fact]
    public async Task LastUtteranceCache_LaterChunkPlaybackError_InvalidatesCacheWithoutLiveFallback()
    {
        string twoChunks = new string('a', 180) + "\n\n" + new string('b', 180);
        var clipboard = new StubClipboardReader(twoChunks);
        byte[] wav1 = [1, 2, 3];
        byte[] wav2 = [4, 5, 6];
        int synthCount = 0;

        var engine = new FakeSpeechEngine(onSpeakChunk: (_, _) =>
        {
            byte[] wav = Interlocked.Increment(ref synthCount) % 2 == 1 ? wav1 : wav2;
            return Task.FromResult(new SpeechChunkResult(SpeechSynthesisOutcome.Completed, wav));
        });

        var player = new FakeAudioPlayer();
        var coordinator = new PlaybackCoordinator(clipboard, audioPlayer: player);
        coordinator.Configure(CreateConfig(ssmlJson: MultiChunkSsml), engine);

        async Task RunAndWaitIdleAsync()
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<PlaybackState> handler = s => { if (s == PlaybackState.Idle) idle.TrySetResult(); };
            coordinator.StateChanged += handler;
            try
            {
                coordinator.OnHotkeyPressed();
                await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                coordinator.StateChanged -= handler;
            }
        }

        // 1. Populate 2-chunk cache.
        await RunAndWaitIdleAsync();
        Assert.Equal(2, engine.ReceivedSsml.Count);

        // 2. Cached replay succeeds on chunk 1, throws on chunk 2 -> must invalidate cache and NOT call live engine.
        int playCalls = 0;
        player.OnPlay = (buf, _) =>
        {
            if (Interlocked.Increment(ref playCalls) == 2)
            {
                throw new InvalidOperationException("Chunk 2 playback error");
            }

            player.PlayedBuffers.Add(buf);
            return Task.FromResult(true);
        };

        await RunAndWaitIdleAsync();
        Assert.Equal(2, engine.ReceivedSsml.Count);
        Assert.Single(player.PlayedBuffers);

        // 3. Subsequent trigger synthesizes live because cache was invalidated.
        player.OnPlay = null;
        await RunAndWaitIdleAsync();
        Assert.Equal(4, engine.ReceivedSsml.Count);
    }

    [Fact]
    public async Task BeginUtterance_CalledOncePerLiveMultiChunkUtterance_AndSkippedOnCacheHit()
    {
        string first = new string('a', 199) + "\u2500";
        string second = "\u2500" + new string('b', 198) + "?";
        var clipboard = new MutableClipboardReader($"\u2500{first}{second}\u2500");
        byte[] wav = [1, 2, 3, 4];

        var engine = new FakeSpeechEngine(
            onSpeakChunk: (_, _) => Task.FromResult(new SpeechChunkResult(SpeechSynthesisOutcome.Completed, wav)));
        var player = new FakeAudioPlayer();
        var coordinator = new PlaybackCoordinator(clipboard, audioPlayer: player);
        coordinator.Configure(CreateConfig(ssmlJson: MultiChunkSsml), engine);

        async Task RunAndWaitIdleAsync()
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<PlaybackState> handler = s => { if (s == PlaybackState.Idle) idle.TrySetResult(); };
            coordinator.StateChanged += handler;
            try
            {
                coordinator.OnHotkeyPressed();
                await idle.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                coordinator.StateChanged -= handler;
            }
        }

        // Trim before splitting at 200 characters, keeping the decoration on both sides of the split.
        await RunAndWaitIdleAsync();
        Assert.Equal([first, second], engine.ReceivedSsml.Select(ssml => XElement.Parse(ssml).Value));
        Assert.Equal(1, engine.BeginUtteranceCalls);

        // The same text without the outer decoration reuses the cached audio.
        clipboard.Text = first + second;
        await RunAndWaitIdleAsync();
        Assert.Equal(2, engine.ReceivedSsml.Count);
        Assert.Equal(1, engine.BeginUtteranceCalls);
        Assert.Equal(2, player.PlayedBuffers.Count);
    }

    [Fact]
    public void OnHotkeyPressed_WhenCandidatePoolEmpty_IsSilentNoOpWithoutReadingClipboardOrFlashingState()
    {
        int clipboardReads = 0;
        var clipboard = new CountingClipboardReader("Some text", () => Interlocked.Increment(ref clipboardReads));
        var engine = new FakeSpeechEngine { TotalResourceCount = 2, AvailableResourceCount = 0 };
        var states = new ConcurrentQueue<PlaybackState>();

        var coordinator = new PlaybackCoordinator(clipboard);
        coordinator.StateChanged += states.Enqueue;
        coordinator.Configure(CreateConfig(), engine);

        coordinator.OnHotkeyPressed();

        Assert.Equal(PlaybackState.Idle, coordinator.State);
        Assert.Empty(states);
        Assert.Equal(0, Volatile.Read(ref clipboardReads));
        Assert.Equal(0, engine.BeginUtteranceCalls);
        Assert.Empty(engine.ReceivedSsml);
    }

    private sealed class CountingClipboardReader(string? text, Action onRead) : IClipboardReader
    {
        public string? TryReadText()
        {
            onRead();
            return text;
        }
    }

    private sealed class FakeAudioPlayer : IAudioPlayer
    {
        public Func<byte[], CancellationToken, Task<bool>>? OnPlay { get; set; }
        public List<byte[]> PlayedBuffers { get; } = [];

        public bool CanPlayWav(byte[] wavData) => wavData.Length > 0;

        public Task<bool> PlayWavAsync(byte[] wavData, CancellationToken cancellationToken)
        {
            if (OnPlay is not null)
            {
                return OnPlay(wavData, cancellationToken);
            }

            PlayedBuffers.Add(wavData);
            return Task.FromResult(true);
        }
    }

    private sealed class MutableClipboardReader(string? text) : IClipboardReader
    {
        public string? Text { get; set; } = text;
        public string? TryReadText() => Text;
    }

    private sealed class StubClipboardReader(string? text) : IClipboardReader
    {
        public string? TryReadText() => text;
    }

    private sealed class FakeSpeechEngine : ISpeechEngine
    {
        private readonly Func<string, CancellationToken, Task<SpeechChunkResult>> _onSpeak;
        private readonly Func<Task> _onStop;

        public FakeSpeechEngine(
            Func<string, CancellationToken, Task<SpeechSynthesisOutcome>>? onSpeak = null,
            Func<Task>? onStop = null)
            : this(
                onSpeak is null
                    ? null
                    : async (ssml, ct) => new SpeechChunkResult(await onSpeak(ssml, ct).ConfigureAwait(false)),
                onStop)
        {
        }

        public FakeSpeechEngine(
            Func<string, CancellationToken, Task<SpeechChunkResult>>? onSpeakChunk,
            Func<Task>? onStop = null)
        {
            _onSpeak = onSpeakChunk ?? ((_, _) => Task.FromResult(new SpeechChunkResult(SpeechSynthesisOutcome.Completed)));
            _onStop = onStop ?? (() => Task.CompletedTask);
        }

        private int _stopCalls;
        private int _beginUtteranceCalls;

        public List<string> ReceivedSsml { get; } = [];
        public int StopCalls => Volatile.Read(ref _stopCalls);
        public int BeginUtteranceCalls => Volatile.Read(ref _beginUtteranceCalls);
        public int TotalResourceCount { get; set; } = 1;
        public int AvailableResourceCount { get; set; } = 1;

        public void Preconnect()
        {
        }

        public void BeginUtterance() => Interlocked.Increment(ref _beginUtteranceCalls);

        public Task<SpeechChunkResult> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken)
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
