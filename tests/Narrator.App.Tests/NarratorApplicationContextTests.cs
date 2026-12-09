using System.Diagnostics;
using Narrator.App.Clipboard;
using Narrator.App.Hotkey;
using Narrator.App.Speech;
using Narrator.App.UI;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Narrator.Core.Hotkey;
using Narrator.Core.Playback;
using Xunit;

namespace Narrator.App.Tests;

public sealed class NarratorApplicationContextTests
{
    private static string WriteTempConfig(string key, string region = "southeastasia", string hotkey = "Ctrl+Shift+;")
    {
        string path = Path.Combine(Path.GetTempPath(), $"narrator-test-{Guid.NewGuid():N}.json");
        File.WriteAllText(
            path,
            $$"""
              {
                "azureSpeech": {
                  "region": "{{region}}",
                  "resources": [
                    { "name": "Primary", "key": "{{key}}" }
                  ]
                },
                "hotkey": "{{hotkey}}"
              }
              """);
        return path;
    }

    private static void RunOnWinFormsStaThread(Func<Task> testBody)
    {
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            using var pumpContext = new ApplicationContext();

            SynchronizationContext.Current!.Post(async _ =>
            {
                try
                {
                    await testBody();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    pumpContext.ExitThread();
                }
            }, null);

            Application.Run(pumpContext);
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "WinForms STA test thread timed out.");
        Assert.Null(failure);
    }

    [Fact]
    public void Reload_WhenEngineFactoryThrows_PreservesPreviousConfigEngineAndHotkey()
    {
        string configPath = WriteTempConfig("key-v1", hotkey: "Ctrl+Shift+;");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var createdEngines = new List<StubSpeechEngine>();
                int factoryCalls = 0;

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("hello"),
                    hotkey,
                    (_, _) =>
                    {
                        factoryCalls++;
                        if (factoryCalls == 2)
                        {
                            throw new InvalidOperationException("Simulated SDK init failure");
                        }

                        var eng = new StubSpeechEngine();
                        createdEngines.Add(eng);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                Assert.Single(createdEngines);
                Assert.Equal(1, createdEngines[0].PreconnectCalls);
                Assert.Equal("key-v1", context.ActiveConfig!.AzureSpeech.Resources[0].Key);
                Assert.Equal("Ctrl+Shift+;", hotkey.CurrentChord!.Value.DisplayText);

                File.WriteAllText(
                    configPath,
                    """{ "azureSpeech": { "region": "eastus", "resources": [{ "name": "Primary", "key": "key-v2" }] }, "hotkey": "Alt+F9" }""");

                await context.ReloadConfigurationAsync();

                Assert.Equal("key-v1", context.ActiveConfig!.AzureSpeech.Resources[0].Key);
                Assert.Same(createdEngines[0], context.ActiveEngine);
                Assert.False(createdEngines[0].Disposed);
                Assert.Equal(1, createdEngines[0].PreconnectCalls);
                Assert.Equal("Ctrl+Shift+;", hotkey.CurrentChord!.Value.DisplayText);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void Reload_WhenNewHotkeyFailsRegistration_RestoresPreviousHotkey()
    {
        string configPath = WriteTempConfig("key-v1", hotkey: "Ctrl+Shift+;");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey
                {
                    FailPredicate = chord => chord.VirtualKey == 0x78u, // Fail F9
                };

                var createdEngines = new List<StubSpeechEngine>();
                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("hello"),
                    hotkey,
                    (_, _) =>
                    {
                        var eng = new StubSpeechEngine();
                        createdEngines.Add(eng);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                Assert.Equal("Ctrl+Shift+;", hotkey.CurrentChord!.Value.DisplayText);
                Assert.Equal(1, createdEngines[0].PreconnectCalls);

                File.WriteAllText(
                    configPath,
                    """{ "azureSpeech": { "region": "eastus", "resources": [{ "name": "Primary", "key": "key-v2" }] }, "hotkey": "Alt+F9" }""");

                await context.ReloadConfigurationAsync();

                Assert.True(hotkey.IsRegistered);
                Assert.Equal("Ctrl+Shift+;", hotkey.CurrentChord!.Value.DisplayText);
                Assert.Equal("key-v2", context.ActiveConfig!.AzureSpeech.Resources[0].Key);
                Assert.Equal(2, createdEngines.Count);
                Assert.Equal(1, createdEngines[1].PreconnectCalls);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void Reload_WhenStopTimesOut_AbortsReloadWithoutDisposingActiveEngine()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var neverFinishSpeak = new TaskCompletionSource<SpeechSynthesisOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                var createdEngines = new List<StubSpeechEngine>();

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("speak forever"),
                    hotkey,
                    (_, _) =>
                    {
                        var eng = new StubSpeechEngine(onSpeak: (_, _) =>
                        {
                            speakStarted.TrySetResult();
                            return neverFinishSpeak.Task;
                        });
                        createdEngines.Add(eng);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromMilliseconds(80),
                    exitTotalTimeout: TimeSpan.FromMilliseconds(80));

                hotkey.RaisePressed();
                await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                File.WriteAllText(
                    configPath,
                    """{ "azureSpeech": { "region": "eastus", "resources": [{ "name": "Primary", "key": "key-v2" }] } }""");

                await context.ReloadConfigurationAsync();

                Assert.Equal(2, createdEngines.Count);
                Assert.Same(createdEngines[0], context.ActiveEngine);
                Assert.False(createdEngines[0].Disposed, "Active engine must not be disposed when stop timed out.");
                Assert.True(createdEngines[1].Disposed, "Unused replacement engine must be disposed when reload aborts.");
                Assert.Equal(0, createdEngines[1].PreconnectCalls);
                Assert.Equal("key-v1", context.ActiveConfig!.AzureSpeech.Resources[0].Key);

                neverFinishSpeak.TrySetResult(SpeechSynthesisOutcome.CanceledByUser);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void Exit_InterruptingInFlightReloadAndUnstoppablePlayback_MeetsDeadlineAndSkipsEngineDisposal()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var neverFinishSpeak = new TaskCompletionSource<SpeechSynthesisOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                var createdEngines = new List<StubSpeechEngine>();

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("stuck utterance"),
                    hotkey,
                    (_, _) =>
                    {
                        var eng = new StubSpeechEngine(onSpeak: (_, _) =>
                        {
                            speakStarted.TrySetResult();
                            return neverFinishSpeak.Task;
                        });
                        createdEngines.Add(eng);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(10),
                    exitTotalTimeout: TimeSpan.FromMilliseconds(150));

                hotkey.RaisePressed();
                await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                File.WriteAllText(
                    configPath,
                    """{ "azureSpeech": { "region": "eastus", "resources": [{ "name": "Primary", "key": "key-v2" }] } }""");

                // Start a reload with a 10s stop timeout, then immediately trigger Exit with a 150ms deadline.
                Task reloadTask = context.ReloadConfigurationAsync();

                var sw = Stopwatch.StartNew();
                await context.ExitApplicationAsync();
                sw.Stop();

                await reloadTask.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.True(sw.ElapsedMilliseconds < 1500, $"Exit took {sw.ElapsedMilliseconds}ms instead of interrupting reload within deadline.");
                Assert.False(createdEngines[0].Disposed, "Active engine must not be disposed when playback did not drain before exit timeout.");

                neverFinishSpeak.TrySetResult(SpeechSynthesisOutcome.CanceledByUser);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void TrayIcon_SwitchesToGreenInPreparingAndSpeaking_AndRevertsOnInterrupt()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var prepareEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releasePrepare = new ManualResetEventSlim(false);
                var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseSpeak = new TaskCompletionSource<SpeechSynthesisOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("Hello tray feedback"),
                    hotkey,
                    (_, _) => new StubSpeechEngine(
                        onSpeak: (_, _) =>
                        {
                            speakStarted.TrySetResult();
                            return releaseSpeak.Task;
                        },
                        onStop: () => releaseStop.Task),
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1),
                    beforePrepareHook: () =>
                    {
                        prepareEntered.TrySetResult();
                        releasePrepare.Wait(TimeSpan.FromSeconds(5));
                    });

                Assert.False(context.IsSpeakingIconActive);

                // Trigger playback -> switches to green immediately while still in Preparing.
                hotkey.RaisePressed();
                await prepareEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitUntilAsync(() => context.IsSpeakingIconActive, TimeSpan.FromSeconds(5));
                Assert.Equal(PlaybackState.Preparing, context.PlaybackState);
                Assert.True(context.IsSpeakingIconActive);
                Assert.Equal("Narrator - Speaking", context.CurrentTooltip);

                // Advance into Speaking -> remains green.
                releasePrepare.Set();
                await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(PlaybackState.Speaking, context.PlaybackState);
                Assert.True(context.IsSpeakingIconActive);

                // Press hotkey again to interrupt -> enters Stopping and immediately reverts to default blue icon.
                hotkey.RaisePressed();
                await WaitUntilAsync(() => !context.IsSpeakingIconActive, TimeSpan.FromSeconds(5));
                Assert.False(context.IsSpeakingIconActive);
                Assert.Equal("Narrator (1/1)", context.CurrentTooltip);

                releaseSpeak.TrySetResult(SpeechSynthesisOutcome.CanceledByUser);
                releaseStop.TrySetResult();
                await WaitUntilAsync(() => context.PlaybackState == PlaybackState.Idle, TimeSpan.FromSeconds(5));
                Assert.False(context.IsSpeakingIconActive);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void TrayIcon_RevertsToDefaultAfterUninterruptedCompletion()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseSpeak = new TaskCompletionSource<SpeechSynthesisOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("Complete naturally"),
                    hotkey,
                    (_, _) => new StubSpeechEngine(
                        onSpeak: (_, _) =>
                        {
                            speakStarted.TrySetResult();
                            return releaseSpeak.Task;
                        }),
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                Assert.False(context.IsSpeakingIconActive);

                hotkey.RaisePressed();
                await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitUntilAsync(() => context.IsSpeakingIconActive, TimeSpan.FromSeconds(5));
                Assert.True(context.IsSpeakingIconActive);
                Assert.Equal("Narrator - Speaking", context.CurrentTooltip);

                // Complete synthesis naturally without interrupting -> icon and tooltip revert via UI callback.
                releaseSpeak.TrySetResult(SpeechSynthesisOutcome.Completed);
                await WaitUntilAsync(() => context.PlaybackState == PlaybackState.Idle && !context.IsSpeakingIconActive, TimeSpan.FromSeconds(5));
                Assert.False(context.IsSpeakingIconActive);
                Assert.Equal("Narrator (1/1)", context.CurrentTooltip);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void TrayIcon_EmptyClipboardNoOp_RemainsDefaultIcon()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("   "),
                    hotkey,
                    (_, _) => new StubSpeechEngine(),
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                Assert.False(context.IsSpeakingIconActive);

                hotkey.RaisePressed();
                await Task.Delay(50);

                Assert.False(context.IsSpeakingIconActive);
                Assert.False(context.IsErrorIconActive);
                Assert.Equal(PlaybackState.Idle, context.PlaybackState);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void TrayIcon_ConfigErrorAndHotkeyError_ShowRedErrorIconAndRecoverOnReload()
    {
        string missingConfigPath = Path.Combine(Path.GetTempPath(), $"narrator-missing-{Guid.NewGuid():N}.json");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey { FailPredicate = _ => true };

                using var context = new NarratorApplicationContext(
                    missingConfigPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("hi"),
                    hotkey,
                    (_, _) => new StubSpeechEngine(),
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                // 1. Startup with missing config -> red icon + Config error tooltip.
                Assert.True(context.IsErrorIconActive);
                Assert.Equal("Narrator - Config error", context.CurrentTooltip);

                // 2. Write valid config, reload while hotkey registration fails -> still red + Hotkey error tooltip.
                File.WriteAllText(
                    missingConfigPath,
                    """{ "azureSpeech": { "region": "southeastasia", "resources": [{ "name": "Primary", "key": "key-v1" }] } }""");

                await context.ReloadConfigurationAsync();
                Assert.True(context.IsErrorIconActive);
                Assert.Equal("Narrator - Hotkey error", context.CurrentTooltip);

                // 3. Allow hotkey registration and reload -> recovers to default blue icon.
                hotkey.FailPredicate = null;
                await context.ReloadConfigurationAsync();
                Assert.False(context.IsErrorIconActive);
                Assert.False(context.IsSpeakingIconActive);
                Assert.Equal("Narrator (1/1)", context.CurrentTooltip);
            });
        }
        finally
        {
            if (File.Exists(missingConfigPath))
            {
                File.Delete(missingConfigPath);
            }
        }
    }

    [Theory]
    [InlineData(SpeechSynthesisOutcome.QuotaExceeded, "Narrator (0/1) - Quota exceeded")]
    [InlineData(SpeechSynthesisOutcome.QuotaOrAccessDenied, "Narrator (0/1) - Quota or access error")]
    [InlineData(SpeechSynthesisOutcome.AuthenticationError, "Narrator (0/1) - Auth error")]
    [InlineData(SpeechSynthesisOutcome.RateOrQuotaLimited, "Narrator (0/1) - Rate or quota limit")]
    public void TrayIcon_WhenCandidatePoolEmpties_TurnsRedBlocksHotkeySilentlyAndRecoversOnReload(
        SpeechSynthesisOutcome alertOutcome,
        string expectedTooltip)
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var clipboard = new MutableClipboardReader("Trigger speech");
                int speakCalls = 0;

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    clipboard,
                    hotkey,
                    (cfg, _) =>
                    {
                        StubSpeechEngine? eng = null;
                        eng = new StubSpeechEngine(
                            onSpeak: (_, _) =>
                            {
                                Interlocked.Increment(ref speakCalls);
                                eng!.AvailableResourceCount = 0;
                                return Task.FromResult(alertOutcome);
                            },
                            totalResourceCount: cfg.Resources.Count);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                Assert.False(context.IsErrorIconActive);
                Assert.Equal("Narrator (1/1)", context.CurrentTooltip);

                // 1. Last resource fails with non-transient alert -> pool empties (0/1), icon turns red with specific tooltip.
                hotkey.RaisePressed();
                await WaitUntilAsync(
                    () => context.PlaybackState == PlaybackState.Idle
                        && context.IsErrorIconActive
                        && context.CurrentTooltip == expectedTooltip,
                    TimeSpan.FromSeconds(5));
                Assert.True(context.IsErrorIconActive);
                Assert.Equal(expectedTooltip, context.CurrentTooltip);
                Assert.Equal(1, Volatile.Read(ref speakCalls));

                // 2. Subsequent hotkey presses while pool is empty are silent no-ops (no green flash, no engine call).
                hotkey.RaisePressed();
                await Task.Delay(50);
                Assert.Equal(PlaybackState.Idle, context.PlaybackState);
                Assert.False(context.IsSpeakingIconActive);
                Assert.True(context.IsErrorIconActive);
                Assert.Equal(expectedTooltip, context.CurrentTooltip);
                Assert.Equal(1, Volatile.Read(ref speakCalls));

                // 3. Invalid config reload preserves existing alert and red icon.
                File.WriteAllText(configPath, "{ invalid json");
                await context.ReloadConfigurationAsync();
                Assert.True(context.IsErrorIconActive);
                Assert.Equal(expectedTooltip, context.CurrentTooltip);

                // 4. Valid config reload refills candidate pool (1/1) and restores blue icon.
                File.WriteAllText(
                    configPath,
                    """{ "azureSpeech": { "region": "southeastasia", "resources": [{ "name": "Primary", "key": "key-v2" }] } }""");
                await context.ReloadConfigurationAsync();
                Assert.False(context.IsErrorIconActive);
                Assert.False(context.IsSpeakingIconActive);
                Assert.Equal("Narrator (1/1)", context.CurrentTooltip);
                Assert.Equal(SpeechAlertKind.None, context.ActiveAlert);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void TrayIcon_TransientFailureWhenHealthy_StaysDefaultBlue_AndCommittedReloadClearsRedAlert()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var outcomes = new Queue<SpeechSynthesisOutcome>();
                outcomes.Enqueue(SpeechSynthesisOutcome.Failed);
                outcomes.Enqueue(SpeechSynthesisOutcome.QuotaExceeded);

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("Hello"),
                    hotkey,
                    (cfg, _) =>
                    {
                        StubSpeechEngine? eng = null;
                        eng = new StubSpeechEngine(
                            onSpeak: (_, _) =>
                            {
                                SpeechSynthesisOutcome next = outcomes.Dequeue();
                                if (next == SpeechSynthesisOutcome.QuotaExceeded)
                                {
                                    eng!.AvailableResourceCount = 0;
                                }

                                return Task.FromResult(next);
                            },
                            totalResourceCount: cfg.Resources.Count);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                // 1. Transient failure from healthy state settles back to default blue.
                hotkey.RaisePressed();
                await WaitUntilAsync(
                    () => outcomes.Count == 1
                        && context.PlaybackState == PlaybackState.Idle
                        && !context.IsSpeakingIconActive
                        && !context.IsErrorIconActive
                        && context.CurrentTooltip == "Narrator (1/1)",
                    TimeSpan.FromSeconds(5));
                Assert.False(context.IsErrorIconActive);
                Assert.Equal("Narrator (1/1)", context.CurrentTooltip);

                // 2. Quota failure empties pool and turns icon red.
                hotkey.RaisePressed();
                await WaitUntilAsync(
                    () => context.PlaybackState == PlaybackState.Idle
                        && context.IsErrorIconActive
                        && context.CurrentTooltip == "Narrator (0/1) - Quota exceeded",
                    TimeSpan.FromSeconds(5));
                Assert.True(context.IsErrorIconActive);
                Assert.Equal("Narrator (0/1) - Quota exceeded", context.CurrentTooltip);

                // 3. Committed config reload refills pool and clears red alert back to blue.
                await context.ReloadConfigurationAsync();
                Assert.False(context.IsErrorIconActive);
                Assert.Equal("Narrator (1/1)", context.CurrentTooltip);
                Assert.Equal(SpeechAlertKind.None, context.ActiveAlert);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void TrayIcon_CachedReplay_SwitchesGreenAndRevertsToBlueWithoutCallingEngineAgain()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                int engineCalls = 0;
                byte[] cachedWav = [1, 2, 3, 4];
                var replayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseReplay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var audioPlayer = new StubAudioPlayer((wav, _) =>
                {
                    replayStarted.TrySetResult();
                    return releaseReplay.Task;
                });

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("Repeat me"),
                    hotkey,
                    (_, _) => new StubSpeechEngine(
                        onSpeakChunk: (_, _) =>
                        {
                            Interlocked.Increment(ref engineCalls);
                            return Task.FromResult(new SpeechChunkResult(SpeechSynthesisOutcome.Completed, cachedWav));
                        }),
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1),
                    audioPlayer: audioPlayer);

                // 1. First trigger calls Azure engine and populates cache.
                hotkey.RaisePressed();
                await WaitUntilAsync(
                    () => Volatile.Read(ref engineCalls) == 1
                        && context.PlaybackState == PlaybackState.Idle
                        && !context.IsSpeakingIconActive
                        && context.CurrentTooltip == "Narrator (1/1)",
                    TimeSpan.FromSeconds(5));

                // 2. Second trigger replays cached audio locally, switching tray icon green then back to blue.
                hotkey.RaisePressed();
                await replayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitUntilAsync(
                    () => context.IsSpeakingIconActive && context.CurrentTooltip == "Narrator - Speaking",
                    TimeSpan.FromSeconds(5));

                Assert.Equal(1, Volatile.Read(ref engineCalls));

                releaseReplay.TrySetResult(true);
                await WaitUntilAsync(
                    () => context.PlaybackState == PlaybackState.Idle
                        && !context.IsSpeakingIconActive
                        && context.CurrentTooltip == "Narrator (1/1)",
                    TimeSpan.FromSeconds(5));

                Assert.Equal(1, Volatile.Read(ref engineCalls));
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void TrayTooltip_AlwaysShowsRemainingResourceRatio_AndResetsOnReload()
    {
        string configPath = Path.Combine(Path.GetTempPath(), $"narrator-test-{Guid.NewGuid():N}.json");
        File.WriteAllText(
            configPath,
            """
            {
              "azureSpeech": {
                "region": "southeastasia",
                "resources": [
                  { "name": "R1", "key": "key-1" },
                  { "name": "R2", "key": "key-2", "region": "eastasia" }
                ]
              }
            }
            """);
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                int factoryCalls = 0;

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("Pool tooltip test"),
                    hotkey,
                    (cfg, _) =>
                    {
                        int n = Interlocked.Increment(ref factoryCalls);
                        StubSpeechEngine? eng = null;
                        int speakStep = 0;
                        eng = new StubSpeechEngine(
                            onSpeak: (_, _) =>
                            {
                                if (n == 1)
                                {
                                    int step = Interlocked.Increment(ref speakStep);
                                    if (step == 1)
                                    {
                                        // First resource removed, failover to second succeeds -> 1/2 remaining.
                                        eng!.AvailableResourceCount = 1;
                                        return Task.FromResult(SpeechSynthesisOutcome.Completed);
                                    }

                                    // Final resource removed -> 0/2 remaining + red alert.
                                    eng!.AvailableResourceCount = 0;
                                    return Task.FromResult(SpeechSynthesisOutcome.QuotaExceeded);
                                }

                                return Task.FromResult(SpeechSynthesisOutcome.Completed);
                            },
                            totalResourceCount: cfg.Resources.Count);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                // 1. Healthy startup -> "Narrator (2/2)".
                Assert.Equal("Narrator (2/2)", context.CurrentTooltip);

                // 2. After one resource is removed -> idle tooltip updates to "Narrator (1/2)" (blue).
                hotkey.RaisePressed();
                await WaitUntilAsync(
                    () => context.PlaybackState == PlaybackState.Idle
                        && !context.IsSpeakingIconActive
                        && context.CurrentTooltip == "Narrator (1/2)",
                    TimeSpan.FromSeconds(5));
                Assert.False(context.IsErrorIconActive);
                Assert.Equal("Narrator (1/2)", context.CurrentTooltip);

                // 3. After final resource is removed -> red icon + "Narrator (0/2) - Quota exceeded".
                hotkey.RaisePressed();
                await WaitUntilAsync(
                    () => context.PlaybackState == PlaybackState.Idle
                        && context.IsErrorIconActive
                        && context.CurrentTooltip == "Narrator (0/2) - Quota exceeded",
                    TimeSpan.FromSeconds(5));
                Assert.True(context.IsErrorIconActive);

                // 4. Reloading configuration refills pool -> tooltip resets to "Narrator (2/2)" (blue).
                await context.ReloadConfigurationAsync();
                Assert.False(context.IsErrorIconActive);
                Assert.Equal("Narrator (2/2)", context.CurrentTooltip);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void StartupHealthCheck_ShowsYellowIconAndBlocksHotkeyPreconnectAndReload_UntilHealthy()
    {
        string configPath = Path.Combine(Path.GetTempPath(), $"narrator-test-{Guid.NewGuid():N}.json");
        File.WriteAllText(
            configPath,
            """
            {
              "azureSpeech": {
                "region": "southeastasia",
                "resources": [
                  { "name": "Primary", "key": "key-1" },
                  { "name": "Backup", "key": "key-2", "region": "eastasia" }
                ]
              }
            }
            """);
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var createdEngines = new List<StubSpeechEngine>();
                int speakCalls = 0;
                var releaseCheck = new TaskCompletionSource<ResourceHealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                Action<AzureSpeechResourceConfig>? notifyChecking = null;
                var checker = new StubResourceHealthChecker((cfg, _, onChecking, _) =>
                {
                    notifyChecking = onChecking;
                    onChecking?.Invoke(cfg.Resources[0]);
                    return releaseCheck.Task;
                });

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("Blocked while checking"),
                    hotkey,
                    (cfg, _) =>
                    {
                        var eng = new StubSpeechEngine(
                            onSpeak: (_, _) =>
                            {
                                Interlocked.Increment(ref speakCalls);
                                return Task.FromResult(SpeechSynthesisOutcome.Completed);
                            },
                            totalResourceCount: cfg.Resources.Count);
                        createdEngines.Add(eng);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1),
                    resourceHealthChecker: checker);

                // While health check is running -> yellow icon, checking tooltip, hotkey/reload/preconnect blocked.
                Assert.True(context.IsCheckingIconActive);
                Assert.Equal("Narrator - Checking (Primary)", context.CurrentTooltip);
                Assert.False(context.IsReloadMenuEnabled);
                Assert.False(hotkey.IsRegistered);
                Assert.Single(createdEngines);
                Assert.Equal(0, createdEngines[0].PreconnectCalls);

                hotkey.RaisePressed();
                await context.ReloadConfigurationAsync();
                Assert.Equal(0, Volatile.Read(ref speakCalls));
                Assert.Single(createdEngines);

                // Progress to second resource updates tooltip while remaining yellow.
                notifyChecking!(new AzureSpeechResourceConfig
                {
                    Name = "Backup",
                    Key = "key-2",
                    Region = "eastasia",
                });
                await WaitUntilAsync(
                    () => context.CurrentTooltip == "Narrator - Checking (Backup)",
                    TimeSpan.FromSeconds(5));
                Assert.True(context.IsCheckingIconActive);

                // Passing check commits config, registers hotkey, starts preconnect, and switches to blue.
                releaseCheck.TrySetResult(new ResourceHealthCheckResult(IsHealthy: true));
                await context.StartupTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(context.IsCheckingIconActive);
                Assert.False(context.IsErrorIconActive);
                Assert.Equal("Narrator (2/2)", context.CurrentTooltip);
                Assert.True(hotkey.IsRegistered);
                Assert.True(context.IsReloadMenuEnabled);
                Assert.Equal(1, createdEngines[0].PreconnectCalls);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartupHealthCheck_WhenResourceFails_TurnsRedShowsDialogAndExitsApplicationRun(bool failSynchronously)
    {
        string configPath = WriteTempConfig("bad-key", region: "southeastasia");
        try
        {
            Exception? threadFailure = null;
            string? dialogTitle = null;
            string? dialogMessage = null;
            bool iconWasRedWhenDialogShown = false;
            string? tooltipWhenDialogShown = null;
            StubSpeechEngine? engine = null;
            var hotkey = new FakeGlobalHotkey();

            var failureResult = new ResourceHealthCheckResult(
                IsHealthy: false,
                FailedResourceName: "Primary",
                FailedResourceRegion: "southeastasia",
                FailureReason: "Authentication failed (HTTP 401). Check the subscription key and region.",
                ShortStatus: "Auth error",
                HttpStatusCode: 401);

            var checker = new StubResourceHealthChecker(async (_, _, _, _) =>
            {
                if (!failSynchronously)
                {
                    await Task.Delay(25).ConfigureAwait(false);
                }

                return failureResult;
            });

            var thread = new Thread(() =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                    NarratorApplicationContext? contextRef = null;
                    using var context = new NarratorApplicationContext(
                        configPath,
                        NullAppLogger.Instance,
                        new StubClipboardReader("hello"),
                        hotkey,
                        (_, _) =>
                        {
                            engine = new StubSpeechEngine();
                            return engine;
                        },
                        reloadStopTimeout: TimeSpan.FromSeconds(1),
                        exitTotalTimeout: TimeSpan.FromSeconds(1),
                        resourceHealthChecker: checker,
                        showErrorDialog: (title, message) =>
                        {
                            dialogTitle = title;
                            dialogMessage = message;
                            iconWasRedWhenDialogShown = contextRef!.IsErrorIconActive;
                            tooltipWhenDialogShown = contextRef.CurrentTooltip;
                        });
                    contextRef = context;

                    Application.Run(context);
                }
                catch (Exception ex)
                {
                    threadFailure = ex;
                }
            });

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "Application.Run did not exit after fatal startup dialog.");
            Assert.Null(threadFailure);

            Assert.Equal("Narrator - Resource Check Failed", dialogTitle);
            Assert.Contains("Primary", dialogMessage, StringComparison.Ordinal);
            Assert.Contains("southeastasia", dialogMessage, StringComparison.Ordinal);
            Assert.Contains("HTTP 401", dialogMessage, StringComparison.Ordinal);
            Assert.True(iconWasRedWhenDialogShown);
            Assert.Equal("Narrator - Primary: Auth error", tooltipWhenDialogShown);
            Assert.False(hotkey.IsRegistered);
            Assert.NotNull(engine);
            Assert.True(engine!.Disposed);
            Assert.Equal(0, engine.PreconnectCalls);
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void StartupHealthCheck_WhenExitRequestedWhileChecking_CancelsWithoutDialogAndDisposesEngine()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                StubSpeechEngine? engine = null;
                bool dialogShown = false;
                var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var checkCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var checker = new StubResourceHealthChecker(async (_, _, _, ct) =>
                {
                    checkStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                        return new ResourceHealthCheckResult(IsHealthy: true);
                    }
                    catch (OperationCanceledException)
                    {
                        checkCanceled.TrySetResult();
                        throw;
                    }
                });

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("hello"),
                    hotkey,
                    (_, _) =>
                    {
                        engine = new StubSpeechEngine();
                        return engine;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(2),
                    resourceHealthChecker: checker,
                    showErrorDialog: (_, _) => dialogShown = true);

                await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(context.IsCheckingIconActive);

                await context.ExitApplicationAsync();
                await checkCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await context.StartupTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(dialogShown);
                Assert.NotNull(engine);
                Assert.True(engine!.Disposed);
                Assert.Equal(0, engine.PreconnectCalls);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void ReloadHealthCheck_WhenResourceFails_TurnsRedShowsDialogAndExitsCleanly()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var createdEngines = new List<StubSpeechEngine>();
                int checkCalls = 0;
                var reloadCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseReloadCheck = new TaskCompletionSource<ResourceHealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);

                string? dialogTitle = null;
                string? dialogMessage = null;
                bool iconWasRedWhenDialogShown = false;
                string? tooltipWhenDialogShown = null;
                bool hotkeyRegisteredWhenDialogShown = true;

                var checker = new StubResourceHealthChecker((cfg, _, onChecking, _) =>
                {
                    int call = Interlocked.Increment(ref checkCalls);
                    if (call == 1)
                    {
                        return Task.FromResult(new ResourceHealthCheckResult(IsHealthy: true));
                    }

                    onChecking?.Invoke(cfg.Resources[0]);
                    reloadCheckStarted.TrySetResult();
                    return releaseReloadCheck.Task;
                });

                NarratorApplicationContext? contextRef = null;
                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("hello"),
                    hotkey,
                    (_, _) =>
                    {
                        var eng = new StubSpeechEngine();
                        createdEngines.Add(eng);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(2),
                    resourceHealthChecker: checker,
                    showErrorDialog: (title, message) =>
                    {
                        dialogTitle = title;
                        dialogMessage = message;
                        iconWasRedWhenDialogShown = contextRef!.IsErrorIconActive;
                        tooltipWhenDialogShown = contextRef.CurrentTooltip;
                        hotkeyRegisteredWhenDialogShown = hotkey.IsRegistered;
                    });
                contextRef = context;

                Assert.Single(createdEngines);
                Assert.True(hotkey.IsRegistered);
                Assert.Equal("Narrator (1/1)", context.CurrentTooltip);

                File.WriteAllText(
                    configPath,
                    """
                    {
                      "azureSpeech": {
                        "region": "southeastasia",
                        "resources": [
                          { "name": "Primary", "key": "key-v1" },
                          { "name": "Backup", "key": "key-v2", "region": "eastasia" }
                        ]
                      }
                    }
                    """);

                Task reloadTask = context.ReloadConfigurationAsync();
                await reloadCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(context.IsCheckingIconActive);
                Assert.Equal("Narrator - Checking (Primary)", context.CurrentTooltip);
                Assert.False(context.IsReloadMenuEnabled);

                releaseReloadCheck.TrySetResult(new ResourceHealthCheckResult(
                    IsHealthy: false,
                    FailedResourceName: "Backup",
                    FailedResourceRegion: "eastasia",
                    FailureReason: "Voice 'zh-CN-Xiaoxiao2:DragonHDFlashLatestNeural' is unavailable in region 'eastasia' (HTTP 400).",
                    ShortStatus: "Voice error",
                    HttpStatusCode: 400));

                await reloadTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal("Narrator - Resource Check Failed", dialogTitle);
                Assert.Contains("Backup", dialogMessage, StringComparison.Ordinal);
                Assert.Contains("eastasia", dialogMessage, StringComparison.Ordinal);
                Assert.True(iconWasRedWhenDialogShown);
                Assert.Equal("Narrator - Backup: Voice error", tooltipWhenDialogShown);
                Assert.False(hotkeyRegisteredWhenDialogShown);
                Assert.Equal(2, createdEngines.Count);
                Assert.True(createdEngines[0].Disposed, "Previous engine should be disposed on exit.");
                Assert.True(createdEngines[1].Disposed, "Unused replacement engine should be disposed when check fails.");
                Assert.Equal(0, createdEngines[1].PreconnectCalls);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void ReloadHealthCheck_WhenHealthy_TransitionsYellowToBlueAndCommitsReplacementEngine()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var createdEngines = new List<StubSpeechEngine>();
                int checkCalls = 0;
                var reloadCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseReloadCheck = new TaskCompletionSource<ResourceHealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);

                var checker = new StubResourceHealthChecker((_, _, _, _) =>
                {
                    int call = Interlocked.Increment(ref checkCalls);
                    if (call == 1)
                    {
                        return Task.FromResult(new ResourceHealthCheckResult(IsHealthy: true));
                    }

                    reloadCheckStarted.TrySetResult();
                    return releaseReloadCheck.Task;
                });

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("hello"),
                    hotkey,
                    (_, _) =>
                    {
                        var eng = new StubSpeechEngine();
                        createdEngines.Add(eng);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1),
                    resourceHealthChecker: checker);

                File.WriteAllText(
                    configPath,
                    """{ "azureSpeech": { "region": "eastus", "resources": [{ "name": "Primary", "key": "key-v2" }] } }""");

                Task reloadTask = context.ReloadConfigurationAsync();
                await reloadCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(context.IsCheckingIconActive);
                Assert.Equal("Narrator - Checking (Primary)", context.CurrentTooltip);
                Assert.Equal(0, createdEngines[1].PreconnectCalls);

                releaseReloadCheck.TrySetResult(new ResourceHealthCheckResult(IsHealthy: true));
                await reloadTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(context.IsCheckingIconActive);
                Assert.False(context.IsErrorIconActive);
                Assert.Equal("Narrator (1/1)", context.CurrentTooltip);
                Assert.True(context.IsReloadMenuEnabled);
                Assert.Same(createdEngines[1], context.ActiveEngine);
                Assert.True(createdEngines[0].Disposed);
                Assert.Equal(1, createdEngines[1].PreconnectCalls);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void ReloadHealthCheck_DuringActivePlayback_DisposesOldRealEngineSoNoPreconnectRunsWhileChecking()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                int openCountBeforeCheck = 0;
                int openCountDuringOrAfterCheck = 0;
                bool inHealthCheck = false;
                var speakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var speakTcs = new TaskCompletionSource<SynthesizerCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var reloadCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseReloadCheck = new TaskCompletionSource<ResourceHealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                int checkCalls = 0;
                int engineCreates = 0;

                var checker = new StubResourceHealthChecker((_, _, _, _) =>
                {
                    if (Interlocked.Increment(ref checkCalls) == 1)
                    {
                        return Task.FromResult(new ResourceHealthCheckResult(IsHealthy: true));
                    }

                    Volatile.Write(ref inHealthCheck, true);
                    reloadCheckStarted.TrySetResult();
                    return releaseReloadCheck.Task;
                });

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("Speak during reload"),
                    hotkey,
                    (cfg, log) =>
                    {
                        Interlocked.Increment(ref engineCreates);
                        return new AzureSpeechEngine(
                            cfg.Resources,
                            _ => new FakeSynthesizerAdapter(
                                onOpen: () =>
                                {
                                    if (Volatile.Read(ref inHealthCheck))
                                    {
                                        Interlocked.Increment(ref openCountDuringOrAfterCheck);
                                    }
                                    else
                                    {
                                        Interlocked.Increment(ref openCountBeforeCheck);
                                    }
                                },
                                onSpeak: _ =>
                                {
                                    speakStarted.TrySetResult();
                                    return speakTcs.Task;
                                },
                                onStop: () =>
                                {
                                    speakTcs.TrySetResult(new SynthesizerCallResult(
                                        Completed: false,
                                        Canceled: true,
                                        CancellationSummary: "Stopped"));
                                    return Task.CompletedTask;
                                }),
                            log,
                            preconnectJoinTimeout: TimeSpan.FromMilliseconds(200),
                            idleReconnectBaseDelay: TimeSpan.FromMilliseconds(10));
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(2),
                    exitTotalTimeout: TimeSpan.FromSeconds(1),
                    resourceHealthChecker: checker);

                // Wait for startup preconnect on engine 1.
                await WaitUntilAsync(() => Volatile.Read(ref openCountBeforeCheck) >= 1, TimeSpan.FromSeconds(5));

                // Start playback on engine 1, then trigger reload while speaking.
                hotkey.RaisePressed();
                await speakStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Task reloadTask = context.ReloadConfigurationAsync();
                await reloadCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Give any stray post-stop or idle reconnect timers on engine 1 a chance to fire if not disposed.
                await Task.Delay(80);
                Assert.True(context.IsCheckingIconActive);
                Assert.Equal(0, Volatile.Read(ref openCountDuringOrAfterCheck));

                // Complete reload health check -> replacement engine 2 now preconnects.
                Volatile.Write(ref inHealthCheck, false);
                releaseReloadCheck.TrySetResult(new ResourceHealthCheckResult(IsHealthy: true));
                await reloadTask.WaitAsync(TimeSpan.FromSeconds(5));

                await WaitUntilAsync(() => Volatile.Read(ref openCountBeforeCheck) >= 2, TimeSpan.FromSeconds(5));
                Assert.Equal(0, Volatile.Read(ref openCountDuringOrAfterCheck));
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void TrayIcon_LeftClickReloadsConfiguration_AndRightOrMiddleClickIsIgnored()
    {
        string configPath = WriteTempConfig("key-v1", region: "southeastasia");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                var createdEngines = new List<StubSpeechEngine>();

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("hello"),
                    hotkey,
                    (cfg, _) =>
                    {
                        var eng = new StubSpeechEngine(totalResourceCount: cfg.Resources.Count);
                        createdEngines.Add(eng);
                        return eng;
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                Assert.Single(createdEngines);
                Assert.Equal("key-v1", context.ActiveConfig!.AzureSpeech.Resources[0].Key);

                File.WriteAllText(
                    configPath,
                    """{ "azureSpeech": { "region": "eastus", "resources": [{ "name": "Primary", "key": "key-v2" }] } }""");

                // Right-click and middle-click must not trigger reload.
                await context.HandleTrayIconMouseClickAsync(MouseButtons.Right);
                await context.HandleTrayIconMouseClickAsync(MouseButtons.Middle);
                Assert.Single(createdEngines);
                Assert.Equal("key-v1", context.ActiveConfig!.AzureSpeech.Resources[0].Key);

                // Left single-click triggers reload and commits updated configuration.
                await context.HandleTrayIconMouseClickAsync(MouseButtons.Left);
                Assert.Equal(2, createdEngines.Count);
                Assert.True(createdEngines[0].Disposed);
                Assert.Same(createdEngines[1], context.ActiveEngine);
                Assert.Equal("key-v2", context.ActiveConfig!.AzureSpeech.Resources[0].Key);
                Assert.Equal("eastus", context.ActiveConfig!.AzureSpeech.Resources[0].Region);
                Assert.Equal(["TscShellContainerClass"], hotkey.CurrentRehookWindowClasses);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void Reload_PropagatesCustomHotkeyRehookWindowClasses_AndRestoresPreviousOnHotkeyFailure()
    {
        string configPath = Path.Combine(Path.GetTempPath(), $"narrator-test-{Guid.NewGuid():N}.json");
        File.WriteAllText(
            configPath,
            """
            {
              "azureSpeech": {
                "region": "southeastasia",
                "resources": [{ "name": "Primary", "key": "key-v1" }]
              },
              "hotkey": "Ctrl+Shift+;",
              "hotkeyRehookWindowClasses": ["TscShellContainerClass", "VMPlayerFrame"]
            }
            """);
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey
                {
                    FailPredicate = chord => chord.VirtualKey == 0x78u, // Fail F9
                };

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("hello"),
                    hotkey,
                    (_, _) => new StubSpeechEngine(),
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                Assert.Equal(["TscShellContainerClass", "VMPlayerFrame"], hotkey.CurrentRehookWindowClasses);

                // Reload #1 with empty rehook classes and failing hotkey restores previous chord & classes.
                File.WriteAllText(
                    configPath,
                    """
                    {
                      "azureSpeech": {
                        "region": "southeastasia",
                        "resources": [{ "name": "Primary", "key": "key-v2" }]
                      },
                      "hotkey": "Alt+F9",
                      "hotkeyRehookWindowClasses": []
                    }
                    """);

                await context.ReloadConfigurationAsync();

                Assert.Equal("Ctrl+Shift+;", hotkey.CurrentChord!.Value.DisplayText);
                Assert.Equal(["TscShellContainerClass", "VMPlayerFrame"], hotkey.CurrentRehookWindowClasses);

                // Reload #2 with another failing hotkey must still restore the actually registered classes
                // (not Reload #1's failed config classes).
                File.WriteAllText(
                    configPath,
                    """
                    {
                      "azureSpeech": {
                        "region": "southeastasia",
                        "resources": [{ "name": "Primary", "key": "key-v2b" }]
                      },
                      "hotkey": "Alt+F9",
                      "hotkeyRehookWindowClasses": ["OtherClass"]
                    }
                    """);

                await context.ReloadConfigurationAsync();

                Assert.Equal("Ctrl+Shift+;", hotkey.CurrentChord!.Value.DisplayText);
                Assert.Equal(["TscShellContainerClass", "VMPlayerFrame"], hotkey.CurrentRehookWindowClasses);

                // Reload with valid hotkey applies empty rehook classes.
                File.WriteAllText(
                    configPath,
                    """
                    {
                      "azureSpeech": {
                        "region": "southeastasia",
                        "resources": [{ "name": "Primary", "key": "key-v3" }]
                      },
                      "hotkey": "F13",
                      "hotkeyRehookWindowClasses": []
                    }
                    """);

                await context.ReloadConfigurationAsync();

                Assert.Equal("F13", hotkey.CurrentChord!.Value.DisplayText);
                Assert.NotNull(hotkey.CurrentRehookWindowClasses);
                Assert.Empty(hotkey.CurrentRehookWindowClasses!);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnexpectedClipboardException_LocksDownRedBlocksPlaybackAndReload_AndLeftClickShowsFaultDialog(
        bool expectedRestartRequested)
    {
        FaultDialogAction finalAction = expectedRestartRequested ? FaultDialogAction.Restart : FaultDialogAction.Exit;
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                int speakCalls = 0;
                int factoryCalls = 0;
                int dialogCalls = 0;
                AppFaultInfo? observedFault = null;
                var dialogResponses = new Queue<FaultDialogAction>([FaultDialogAction.Cancel, finalAction]);

                var clipboard = new WinFormsClipboardReader(
                    NullAppLogger.Instance,
                    () => throw new FileNotFoundException(
                        "Could not load assembly 'System.Reflection.Metadata'.",
                        "System.Reflection.Metadata, Version=10.0.0.0"),
                    retryDelayMs: 0);

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    clipboard,
                    hotkey,
                    (_, _) =>
                    {
                        Interlocked.Increment(ref factoryCalls);
                        return new StubSpeechEngine(onSpeak: (_, _) =>
                        {
                            Interlocked.Increment(ref speakCalls);
                            return Task.FromResult(SpeechSynthesisOutcome.Completed);
                        });
                    },
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1),
                    showFaultDialog: fault =>
                    {
                        dialogCalls++;
                        observedFault = fault;
                        return dialogResponses.Dequeue();
                    });

                Assert.False(context.IsFaulted);
                Assert.True(hotkey.IsRegistered);
                Assert.True(context.IsReloadMenuEnabled);

                // 1. Trigger hotkey -> clipboard throws FileNotFoundException -> enters red faulted lockdown immediately.
                hotkey.RaisePressed();

                Assert.True(context.IsFaulted);
                Assert.True(context.IsErrorIconActive);
                Assert.Equal("Narrator - Restart (FileNotFoundException)", context.CurrentTooltip);
                Assert.False(context.IsReloadMenuEnabled);
                Assert.False(hotkey.IsRegistered);
                Assert.Equal(0, Volatile.Read(ref speakCalls));
                Assert.NotNull(context.FaultInfo);
                Assert.Contains("System.Reflection.Metadata", context.FaultInfo!.Details, StringComparison.Ordinal);

                // 2. Subsequent hotkey press and ReloadConfigurationAsync are blocked; first fault wins.
                hotkey.RaisePressed();
                await context.ReloadConfigurationAsync();
                context.ReportFatalException("Second cascading fault", new InvalidOperationException("secondary"));
                Assert.Equal(0, Volatile.Read(ref speakCalls));
                Assert.Equal(1, Volatile.Read(ref factoryCalls));
                Assert.Equal("Narrator - Restart (FileNotFoundException)", context.CurrentTooltip);

                // 3. Right-click and middle-click do NOT open fault dialog.
                await context.HandleTrayIconMouseClickAsync(MouseButtons.Right);
                await context.HandleTrayIconMouseClickAsync(MouseButtons.Middle);
                Assert.Equal(0, dialogCalls);

                // 4. First left-click opens dialog -> Cancel keeps red faulted lockdown without exiting.
                await context.HandleTrayIconMouseClickAsync(MouseButtons.Left);
                Assert.Equal(1, dialogCalls);
                Assert.NotNull(observedFault);
                Assert.Equal("FileNotFoundException", observedFault!.ExceptionTypeName);
                Assert.True(context.IsFaulted);
                Assert.True(context.IsErrorIconActive);
                Assert.False(context.RestartRequested);

                // 5. Second left-click -> Exit or Restart exits cleanly with expected RestartRequested flag.
                await context.HandleTrayIconMouseClickAsync(MouseButtons.Left);
                Assert.Equal(2, dialogCalls);
                Assert.Equal(expectedRestartRequested, context.RestartRequested);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void UnexpectedBackgroundEngineException_EntersRedFaultedState_AndStaysRedAfterPlaybackReturnsIdle()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                int speakCalls = 0;

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("Hello"),
                    hotkey,
                    (_, _) => new StubSpeechEngine(onSpeak: (_, _) =>
                    {
                        Interlocked.Increment(ref speakCalls);
                        return Task.FromException<SpeechSynthesisOutcome>(new InvalidOperationException("Native crash"));
                    }),
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1));

                hotkey.RaisePressed();

                await WaitUntilAsync(
                    () => context.IsFaulted
                        && context.PlaybackState == PlaybackState.Idle
                        && context.IsErrorIconActive
                        && !context.IsReloadMenuEnabled
                        && !hotkey.IsRegistered,
                    TimeSpan.FromSeconds(5));

                Assert.Equal("Narrator - Restart (InvalidOperationException)", context.CurrentTooltip);
                Assert.Equal(1, Volatile.Read(ref speakCalls));

                // Subsequent hotkey presses and reload attempts remain blocked.
                hotkey.RaisePressed();
                await context.ReloadConfigurationAsync();
                await Task.Delay(50);
                Assert.Equal(1, Volatile.Read(ref speakCalls));
                Assert.Equal("Narrator - Restart (InvalidOperationException)", context.CurrentTooltip);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void UnexpectedHealthCheckExceptionDuringReload_EntersRedFaultedLockdownWithRestartDialogInsteadOfImmediateExit()
    {
        string configPath = WriteTempConfig("key-v1");
        try
        {
            RunOnWinFormsStaThread(async () =>
            {
                var hotkey = new FakeGlobalHotkey();
                int checkCalls = 0;
                int healthDialogCalls = 0;
                int faultDialogCalls = 0;
                AppFaultInfo? observedFault = null;

                var checker = new StubResourceHealthChecker((_, _, _, _) =>
                {
                    if (Interlocked.Increment(ref checkCalls) == 1)
                    {
                        return Task.FromResult(new ResourceHealthCheckResult(IsHealthy: true));
                    }

                    throw new TypeLoadException("Simulated missing type during reload check");
                });

                using var context = new NarratorApplicationContext(
                    configPath,
                    NullAppLogger.Instance,
                    new StubClipboardReader("Hello"),
                    hotkey,
                    (_, _) => new StubSpeechEngine(),
                    reloadStopTimeout: TimeSpan.FromSeconds(1),
                    exitTotalTimeout: TimeSpan.FromSeconds(1),
                    resourceHealthChecker: checker,
                    showErrorDialog: (_, _) => healthDialogCalls++,
                    showFaultDialog: fault =>
                    {
                        faultDialogCalls++;
                        observedFault = fault;
                        return FaultDialogAction.Restart;
                    });

                await context.ReloadConfigurationAsync();

                Assert.Equal(0, healthDialogCalls);
                Assert.True(context.IsFaulted);
                Assert.True(context.IsErrorIconActive);
                Assert.Equal("Narrator - Restart (TypeLoadException)", context.CurrentTooltip);
                Assert.False(context.IsReloadMenuEnabled);
                Assert.False(hotkey.IsRegistered);
                Assert.False(context.RestartRequested);

                await context.HandleTrayIconMouseClickAsync(MouseButtons.Left);

                Assert.Equal(1, faultDialogCalls);
                Assert.NotNull(observedFault);
                Assert.Equal("TypeLoadException", observedFault!.ExceptionTypeName);
                Assert.True(context.RestartRequested);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    private sealed class FakeSynthesizerAdapter(
        Action onOpen,
        Func<string, Task<SynthesizerCallResult>> onSpeak,
        Func<Task> onStop) : ISpeechSynthesizerAdapter
    {
        public event Action? Connected;
        public event Action? Disconnected;

        public void OpenConnection()
        {
            onOpen();
            Connected?.Invoke();
        }

        public Task<SynthesizerCallResult> SpeakSsmlAsync(string ssml) => onSpeak(ssml);

        public Task StopSpeakingAsync() => onStop();

        public void Dispose()
        {
            Disconnected?.Invoke();
        }
    }

    private sealed class StubResourceHealthChecker(
        Func<AzureSpeechConfig, string, Action<AzureSpeechResourceConfig>?, CancellationToken, Task<ResourceHealthCheckResult>> onCheck)
        : IResourceHealthChecker
    {
        public Task<ResourceHealthCheckResult> CheckAllAsync(
            AzureSpeechConfig config,
            string ssmlLang,
            Action<AzureSpeechResourceConfig>? onCheckingResource,
            CancellationToken cancellationToken)
            => onCheck(config, ssmlLang, onCheckingResource, cancellationToken);
    }

    private sealed class StubAudioPlayer(Func<byte[], CancellationToken, Task<bool>> onPlay) : IAudioPlayer
    {
        public bool CanPlayWav(byte[] wavData) => wavData.Length > 0;
        public Task<bool> PlayWavAsync(byte[] wavData, CancellationToken cancellationToken) => onPlay(wavData, cancellationToken);
    }

    private sealed class MutableClipboardReader(string? text) : IClipboardReader
    {
        public string? Text { get; set; } = text;
        public string? TryReadText() => Text;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.Elapsed >= timeout)
            {
                throw new TimeoutException($"Condition was not met within {timeout.TotalMilliseconds:F0}ms.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class StubClipboardReader(string? text) : IClipboardReader
    {
        public string? TryReadText() => text;
    }

    private sealed class FakeGlobalHotkey : IGlobalHotkey
    {
        public event EventHandler? HotkeyPressed;
        public bool IsRegistered { get; private set; }
        public HotkeyChord? CurrentChord { get; private set; }
        public IReadOnlyList<string>? CurrentRehookWindowClasses { get; private set; }
        public Func<HotkeyChord, bool>? FailPredicate { get; set; }

        public bool Register(HotkeyChord chord, out int win32Error, IReadOnlyList<string>? rehookWindowClasses = null)
        {
            if (FailPredicate?.Invoke(chord) == true)
            {
                win32Error = 1409; // ERROR_HOTKEY_ALREADY_REGISTERED
                IsRegistered = false;
                CurrentChord = null;
                CurrentRehookWindowClasses = null;
                return false;
            }

            win32Error = 0;
            IsRegistered = true;
            CurrentChord = chord;
            CurrentRehookWindowClasses = rehookWindowClasses;
            return true;
        }

        public void Unregister()
        {
            IsRegistered = false;
            CurrentChord = null;
            CurrentRehookWindowClasses = null;
        }

        public void RaisePressed() => HotkeyPressed?.Invoke(this, EventArgs.Empty);

        public void Dispose() => Unregister();
    }

    private sealed class StubSpeechEngine : ISpeechEngine
    {
        private readonly Func<string, CancellationToken, Task<SpeechChunkResult>> _onSpeak;
        private readonly Func<Task> _onStop;

        public StubSpeechEngine(
            Func<string, CancellationToken, Task<SpeechSynthesisOutcome>>? onSpeak = null,
            Func<Task>? onStop = null,
            int totalResourceCount = 1)
            : this(
                onSpeak is null
                    ? null
                    : async (ssml, ct) => new SpeechChunkResult(await onSpeak(ssml, ct).ConfigureAwait(false)),
                onStop,
                totalResourceCount)
        {
        }

        public StubSpeechEngine(
            Func<string, CancellationToken, Task<SpeechChunkResult>>? onSpeakChunk,
            Func<Task>? onStop = null,
            int totalResourceCount = 1)
        {
            _onSpeak = onSpeakChunk ?? ((_, _) => Task.FromResult(new SpeechChunkResult(SpeechSynthesisOutcome.Completed)));
            _onStop = onStop ?? (() => Task.CompletedTask);
            TotalResourceCount = totalResourceCount;
            AvailableResourceCount = totalResourceCount;
        }

        public bool Disposed { get; private set; }
        public int PreconnectCalls { get; private set; }
        public int BeginUtteranceCalls { get; private set; }
        public int TotalResourceCount { get; set; }
        public int AvailableResourceCount { get; set; }

        public void Preconnect() => PreconnectCalls++;

        public void BeginUtterance() => BeginUtteranceCalls++;

        public Task<SpeechChunkResult> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken)
            => _onSpeak(ssml, cancellationToken);

        public Task StopAsync() => _onStop();

        public void Dispose() => Disposed = true;
    }
}
