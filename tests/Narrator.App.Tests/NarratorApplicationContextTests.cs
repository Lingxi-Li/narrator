using System.Diagnostics;
using Narrator.App.Hotkey;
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
                  "key": "{{key}}",
                  "region": "{{region}}"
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
                Assert.Equal("key-v1", context.ActiveConfig!.AzureSpeech.Key);
                Assert.Equal("Ctrl+Shift+;", hotkey.CurrentChord!.Value.DisplayText);

                File.WriteAllText(
                    configPath,
                    """{ "azureSpeech": { "key": "key-v2", "region": "eastus" }, "hotkey": "Alt+F9" }""");

                await context.ReloadConfigurationAsync();

                Assert.Equal("key-v1", context.ActiveConfig!.AzureSpeech.Key);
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
                    """{ "azureSpeech": { "key": "key-v2", "region": "eastus" }, "hotkey": "Alt+F9" }""");

                await context.ReloadConfigurationAsync();

                Assert.True(hotkey.IsRegistered);
                Assert.Equal("Ctrl+Shift+;", hotkey.CurrentChord!.Value.DisplayText);
                Assert.Equal("key-v2", context.ActiveConfig!.AzureSpeech.Key);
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
                    """{ "azureSpeech": { "key": "key-v2", "region": "eastus" } }""");

                await context.ReloadConfigurationAsync();

                Assert.Equal(2, createdEngines.Count);
                Assert.Same(createdEngines[0], context.ActiveEngine);
                Assert.False(createdEngines[0].Disposed, "Active engine must not be disposed when stop timed out.");
                Assert.True(createdEngines[1].Disposed, "Unused replacement engine must be disposed when reload aborts.");
                Assert.Equal(0, createdEngines[1].PreconnectCalls);
                Assert.Equal("key-v1", context.ActiveConfig!.AzureSpeech.Key);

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
                    """{ "azureSpeech": { "key": "key-v2", "region": "eastus" } }""");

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
                Assert.Equal("Narrator", context.CurrentTooltip);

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
                Assert.Equal("Narrator", context.CurrentTooltip);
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
                Assert.Equal(PlaybackState.Idle, context.PlaybackState);
            });
        }
        finally
        {
            File.Delete(configPath);
        }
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
        public Func<HotkeyChord, bool>? FailPredicate { get; set; }

        public bool Register(HotkeyChord chord, out int win32Error)
        {
            if (FailPredicate?.Invoke(chord) == true)
            {
                win32Error = 1409; // ERROR_HOTKEY_ALREADY_REGISTERED
                IsRegistered = false;
                CurrentChord = null;
                return false;
            }

            win32Error = 0;
            IsRegistered = true;
            CurrentChord = chord;
            return true;
        }

        public void Unregister()
        {
            IsRegistered = false;
            CurrentChord = null;
        }

        public void RaisePressed() => HotkeyPressed?.Invoke(this, EventArgs.Empty);

        public void Dispose() => Unregister();
    }

    private sealed class StubSpeechEngine : ISpeechEngine
    {
        private readonly Func<string, CancellationToken, Task<SpeechSynthesisOutcome>> _onSpeak;
        private readonly Func<Task> _onStop;

        public StubSpeechEngine(
            Func<string, CancellationToken, Task<SpeechSynthesisOutcome>>? onSpeak = null,
            Func<Task>? onStop = null)
        {
            _onSpeak = onSpeak ?? ((_, _) => Task.FromResult(SpeechSynthesisOutcome.Completed));
            _onStop = onStop ?? (() => Task.CompletedTask);
        }

        public bool Disposed { get; private set; }
        public int PreconnectCalls { get; private set; }

        public void Preconnect() => PreconnectCalls++;

        public Task<SpeechSynthesisOutcome> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken)
            => _onSpeak(ssml, cancellationToken);

        public Task StopAsync() => _onStop();

        public void Dispose() => Disposed = true;
    }
}
