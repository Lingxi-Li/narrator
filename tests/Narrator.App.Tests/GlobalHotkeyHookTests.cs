using System.Runtime.InteropServices;
using Narrator.App.Hotkey;
using Narrator.Core.Diagnostics;
using Narrator.Core.Hotkey;
using Xunit;

namespace Narrator.App.Tests;

public sealed class GlobalHotkeyHookTests
{
    private const ushort UnassignedTestTriggerVk = 0xE9;
    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;

    [Fact]
    public void Constructor_WithoutSynchronizationContext_ThrowsInvalidOperationException()
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Assert.Throws<InvalidOperationException>(() => new GlobalHotkeyHook());
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void Matcher_CtrlShiftSemicolon_TracksModifierTransitionsTriggersOnceAndIgnoresRepeatUntilKeyUp()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+;", out HotkeyChord chord, out string? error), error);
        var matcher = new KeyboardHookChordMatcher(chord);

        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, NativeMethods.VkLControl));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, NativeMethods.VkRControl));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, NativeMethods.VkLShift));

        // Releasing one Control key while the other remains held keeps Control active.
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, NativeMethods.VkLControl));

        Assert.True(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));
        Assert.True(matcher.IsTriggerHeld);

        // Auto-repeat while held must not re-trigger.
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));

        // Keyup resets held state without triggering.
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, chord.VirtualKey));
        Assert.False(matcher.IsTriggerHeld);

        // Next press triggers again cleanly.
        Assert.True(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));

        // Releasing trigger and remaining modifiers returns to clean idle state.
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, chord.VirtualKey));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, NativeMethods.VkLShift));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, NativeMethods.VkRControl));
        Assert.Equal(TrackedModifierKeys.None, matcher.CurrentTrackedModifierKeys);
    }

    [Fact]
    public void Matcher_AltChordUsingSysKeyMessages_MatchesAndResetsOnSysKeyUp()
    {
        Assert.True(HotkeyParser.TryParse("Alt+F9", out HotkeyChord chord, out string? error), error);
        var matcher = new KeyboardHookChordMatcher(chord);

        Assert.False(matcher.ShouldTrigger(NativeMethods.WmSysKeyDown, NativeMethods.VkLMenu));
        Assert.True(matcher.ShouldTrigger(NativeMethods.WmSysKeyDown, chord.VirtualKey));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmSysKeyDown, chord.VirtualKey));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmSysKeyUp, chord.VirtualKey));
        Assert.False(matcher.IsTriggerHeld);
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, NativeMethods.VkLMenu));
        Assert.Equal(TrackedModifierKeys.None, matcher.CurrentTrackedModifierKeys);
    }

    [Fact]
    public void Matcher_ModifiersReleasedBeforeTriggerKey_ResetsOnTriggerKeyUp()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+;", out HotkeyChord chord, out string? error), error);
        var matcher = new KeyboardHookChordMatcher(chord);

        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, NativeMethods.VkLControl));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, NativeMethods.VkLShift));
        Assert.True(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));

        // User lifts Ctrl and Shift while still holding ';'.
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, NativeMethods.VkLControl));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, NativeMethods.VkLShift));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, chord.VirtualKey));
        Assert.False(matcher.IsTriggerHeld);
    }

    [Theory]
    [InlineData(new uint[0])]
    [InlineData(new uint[] { NativeMethods.VkLControl })]
    [InlineData(new uint[] { NativeMethods.VkRShift })]
    [InlineData(new uint[] { NativeMethods.VkLControl, NativeMethods.VkLShift, NativeMethods.VkLMenu })]
    [InlineData(new uint[] { NativeMethods.VkLControl, NativeMethods.VkLShift, NativeMethods.VkLWin })]
    public void Matcher_NonExactModifiers_NeverTriggers(uint[] pressedModifierVks)
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+;", out HotkeyChord chord, out string? error), error);
        var matcher = new KeyboardHookChordMatcher(chord);

        foreach (uint vk in pressedModifierVks)
        {
            Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, vk));
        }

        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, chord.VirtualKey));
        Assert.False(matcher.IsTriggerHeld);
    }

    [Fact]
    public void Matcher_UnrelatedKeys_NeverTrigger()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+;", out HotkeyChord chord, out string? error), error);
        var matcher = new KeyboardHookChordMatcher(
            chord,
            TrackedModifierKeys.LeftControl | TrackedModifierKeys.LeftShift);

        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, 0x41u));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, 0x41u));
    }

    [Fact]
    public void Matcher_StandaloneF13_TriggersWithoutModifiersAndIgnoresModifiedPresses()
    {
        Assert.True(HotkeyParser.TryParse("F13", out HotkeyChord chord, out string? error), error);
        Assert.Equal(HotkeyModifiers.None, chord.Modifiers);
        Assert.Equal(0x7Cu, chord.VirtualKey);

        var matcher = new KeyboardHookChordMatcher(chord);

        // Standalone F13 triggers once and ignores repeats until released.
        Assert.True(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, chord.VirtualKey));

        // Pressing Ctrl+F13 must NOT trigger standalone F13, even if Ctrl is lifted while F13 repeats.
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, NativeMethods.VkLControl));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, NativeMethods.VkLControl));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));
        Assert.False(matcher.ShouldTrigger(NativeMethods.WmKeyUp, chord.VirtualKey));

        // Plain F13 triggers again once released and freshly pressed without modifiers.
        Assert.True(matcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));
    }

    [Fact]
    public void Matcher_InitiallyHeldAcrossReload_IgnoresRepeatUntilKeyUp()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+;", out HotkeyChord chord, out string? error), error);
        var reloadedMatcher = new KeyboardHookChordMatcher(
            chord,
            TrackedModifierKeys.LeftControl | TrackedModifierKeys.LeftShift,
            initiallyHeld: true);

        Assert.False(reloadedMatcher.ShouldTrigger(NativeMethods.WmKeyDown, chord.VirtualKey));
        Assert.False(reloadedMatcher.ShouldTrigger(NativeMethods.WmKeyUp, chord.VirtualKey));
        Assert.False(reloadedMatcher.IsTriggerHeld);
    }

    [Fact]
    public async Task Register_StartupTimeoutBeforeHookInstall_CancelsThreadExitsAndNeverInstallsLateHook()
    {
        var testChord = new HotkeyChord(HotkeyModifiers.None, UnassignedTestTriggerVk, "TestUnassigned0xE9");
        var hookThreadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHookThread = new ManualResetEventSlim(false);
        var hookThreadExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int lateTriggers = 0;

        using var hook = new GlobalHotkeyHook(
            logger: NullAppLogger.Instance,
            uiContext: new SynchronizationContext(),
            hookStartupTimeout: TimeSpan.FromMilliseconds(40),
            hookShutdownTimeout: TimeSpan.FromMilliseconds(40),
            beforeHookInstallHook: () =>
            {
                hookThreadEntered.TrySetResult();
                releaseHookThread.Wait(TimeSpan.FromSeconds(5));
            },
            onHookThreadExitedHook: () => hookThreadExited.TrySetResult());

        hook.HotkeyPressed += (_, _) => Interlocked.Increment(ref lateTriggers);

        bool registered = hook.Register(testChord, out int win32Err);
        Assert.False(registered);
        Assert.Equal(1460, win32Err);
        Assert.False(hook.IsRegistered);
        await hookThreadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Release the delayed thread: it must observe cancellation before installing any hook and actually terminate.
        releaseHookThread.Set();
        await hookThreadExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        hook.Unregister();
        Assert.False(hook.IsRegistered);
        Assert.False(hook.IsHookThreadAlive);

        // Sending the unassigned trigger key must produce zero late callbacks.
        SendKey(UnassignedTestTriggerVk, keyUp: false);
        SendKey(UnassignedTestTriggerVk, keyUp: true);
        await Task.Delay(80);
        Assert.Equal(0, Volatile.Read(ref lateTriggers));
    }

    [Fact]
    public void RegisterReRegisterUnregisterAndDispose_WorksCleanlyWithWin32LowLevelHook()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Alt+Shift+F24", out HotkeyChord chord1, out string? err1), err1);
        Assert.True(HotkeyParser.TryParse("Ctrl+Alt+F23", out HotkeyChord chord2, out string? err2), err2);

        var hook = new GlobalHotkeyHook(uiContext: new SynchronizationContext());
        try
        {
            Assert.False(hook.IsRegistered);
            Assert.Null(hook.CurrentChord);

            Assert.True(hook.Register(chord1, out int win32Err1), $"Hook install failed with Win32 error {win32Err1}.");
            Assert.True(hook.IsRegistered);
            Assert.Equal(chord1, hook.CurrentChord);

            // Re-registering with a different chord cleanly swaps the hook.
            Assert.True(hook.Register(chord2, out int win32Err2), $"Hook re-install failed with Win32 error {win32Err2}.");
            Assert.True(hook.IsRegistered);
            Assert.Equal(chord2, hook.CurrentChord);

            // Rapid unregister / re-register cycles never hang or leak hook threads.
            for (int i = 0; i < 5; i++)
            {
                hook.Unregister();
                Assert.False(hook.IsRegistered);
                Assert.Null(hook.CurrentChord);

                Assert.True(hook.Register(chord1, out int loopErr), $"Loop {i} failed with Win32 error {loopErr}.");
                Assert.True(hook.IsRegistered);
            }
        }
        finally
        {
            hook.Dispose();
        }

        Assert.False(hook.IsRegistered);
        Assert.Null(hook.CurrentChord);
        Assert.Throws<ObjectDisposedException>(() => hook.Register(chord1, out _));
    }

    [Fact]
    public void LiveWin32Hook_WhenDownstreamHookSwallowsTriggerKey_StillDeduplicatesRepeatsUntilKeyUp()
    {
        Exception? threadFailure = null;
        int callbackCount = 0;
        int swallowedByDownstream = 0;

        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            using var pumpContext = new ApplicationContext();

            SynchronizationContext.Current!.Post(async _ =>
            {
                IntPtr swallowingHook = IntPtr.Zero;
                NativeMethods.LowLevelKeyboardProc? swallowingProc = null;

                try
                {
                    // Install a downstream hook FIRST that swallows the trigger key (so GetAsyncKeyState stays 0).
                    swallowingProc = (nCode, wParam, lParam) =>
                    {
                        if (nCode >= 0)
                        {
                            NativeMethods.KbdLlHookStruct kb = Marshal.PtrToStructure<NativeMethods.KbdLlHookStruct>(lParam);
                            if (kb.VkCode == UnassignedTestTriggerVk)
                            {
                                Interlocked.Increment(ref swallowedByDownstream);
                                return (IntPtr)1;
                            }
                        }

                        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                    };

                    swallowingHook = NativeMethods.SetWindowsHookEx(
                        NativeMethods.WhKeyboardLl,
                        swallowingProc,
                        NativeMethods.GetModuleHandle(null),
                        0);
                    Assert.NotEqual(IntPtr.Zero, swallowingHook);

                    var firstFired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var secondFired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var testChord = new HotkeyChord(HotkeyModifiers.None, UnassignedTestTriggerVk, "TestUnassigned0xE9");

                    using var hook = new GlobalHotkeyHook();
                    hook.HotkeyPressed += (_, _) =>
                    {
                        int n = Interlocked.Increment(ref callbackCount);
                        if (n == 1) firstFired.TrySetResult();
                        else if (n == 2) secondFired.TrySetResult();
                    };

                    Assert.True(hook.Register(testChord, out int win32Err), $"Register failed with Win32 error {win32Err}.");

                    // First press + two auto-repeats + release, all swallowed downstream.
                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    SendKey(UnassignedTestTriggerVk, keyUp: true);

                    await firstFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await Task.Delay(80);

                    Assert.Equal(1, Volatile.Read(ref callbackCount));
                    Assert.Equal(4, Volatile.Read(ref swallowedByDownstream));

                    // Fresh press after keyup triggers a second time.
                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    SendKey(UnassignedTestTriggerVk, keyUp: true);

                    await secondFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await Task.Delay(50);

                    Assert.Equal(2, Volatile.Read(ref callbackCount));
                    Assert.Equal(6, Volatile.Read(ref swallowedByDownstream));
                }
                catch (Exception ex)
                {
                    threadFailure = ex;
                }
                finally
                {
                    if (swallowingHook != IntPtr.Zero)
                    {
                        NativeMethods.UnhookWindowsHookEx(swallowingHook);
                    }

                    GC.KeepAlive(swallowingProc);
                    pumpContext.ExitThread();
                }
            }, null);

            Application.Run(pumpContext);
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "WinForms STA test thread timed out.");
        Assert.Null(threadFailure);
    }

    [Fact]
    public void LiveWin32Hook_MarshalsHotkeyPressedToUiStaThreadAndPassesAllKeysThrough()
    {
        Exception? threadFailure = null;
        int uiThreadId = 0;
        int callbackThreadId = 0;
        int callbackCount = 0;
        int downstreamSawTrigger = 0;

        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            uiThreadId = Environment.CurrentManagedThreadId;
            using var pumpContext = new ApplicationContext();

            SynchronizationContext.Current!.Post(async _ =>
            {
                IntPtr observerHook = IntPtr.Zero;
                NativeMethods.LowLevelKeyboardProc? observerProc = null;

                try
                {
                    // Install a downstream observer hook FIRST (LIFO means GlobalHotkeyHook installed next runs BEFORE it).
                    observerProc = (nCode, wParam, lParam) =>
                    {
                        if (nCode >= 0)
                        {
                            NativeMethods.KbdLlHookStruct kb = Marshal.PtrToStructure<NativeMethods.KbdLlHookStruct>(lParam);
                            if (kb.VkCode == UnassignedTestTriggerVk)
                            {
                                Interlocked.Increment(ref downstreamSawTrigger);
                            }
                        }

                        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                    };

                    observerHook = NativeMethods.SetWindowsHookEx(
                        NativeMethods.WhKeyboardLl,
                        observerProc,
                        NativeMethods.GetModuleHandle(null),
                        0);
                    Assert.NotEqual(IntPtr.Zero, observerHook);

                    var firedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var testChord = new HotkeyChord(HotkeyModifiers.None, UnassignedTestTriggerVk, "TestUnassigned0xE9");

                    using var hook = new GlobalHotkeyHook();
                    hook.HotkeyPressed += (_, _) =>
                    {
                        callbackThreadId = Environment.CurrentManagedThreadId;
                        Interlocked.Increment(ref callbackCount);
                        firedTcs.TrySetResult();
                    };

                    Assert.True(hook.Register(testChord, out int win32Err), $"Register failed with Win32 error {win32Err}.");

                    // Inject unassigned VK 0xE9 (down, repeat down, up) — zero side effects on desktop windows.
                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    SendKey(UnassignedTestTriggerVk, keyUp: true);

                    await firedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await Task.Delay(80);

                    // Fires once (deduping repeat), marshals to UI STA, and passes ALL 3 events through unchanged.
                    Assert.Equal(1, Volatile.Read(ref callbackCount));
                    Assert.Equal(uiThreadId, callbackThreadId);
                    Assert.Equal(3, Volatile.Read(ref downstreamSawTrigger));

                    // Re-registering while the same trigger key is held preserves held state without retriggering.
                    var secondFiredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    hook.HotkeyPressed += (_, _) => secondFiredTcs.TrySetResult();

                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    await secondFiredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(2, Volatile.Read(ref callbackCount));

                    // Reload/re-register BEFORE keyup arrives.
                    Assert.True(hook.Register(testChord, out int reloadErr), $"Reload Register failed with Win32 error {reloadErr}.");

                    // Repeat and release after reload must pass through and must not fire a 3rd callback.
                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    SendKey(UnassignedTestTriggerVk, keyUp: true);
                    await Task.Delay(80);

                    Assert.Equal(2, Volatile.Read(ref callbackCount));
                    Assert.Equal(6, Volatile.Read(ref downstreamSawTrigger));
                }
                catch (Exception ex)
                {
                    threadFailure = ex;
                }
                finally
                {
                    if (observerHook != IntPtr.Zero)
                    {
                        NativeMethods.UnhookWindowsHookEx(observerHook);
                    }

                    GC.KeepAlive(observerProc);
                    pumpContext.ExitThread();
                }
            }, null);

            Application.Run(pumpContext);
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "WinForms STA test thread timed out.");
        Assert.Null(threadFailure);
    }

    [Fact]
    public void LiveWin32Hook_ForegroundMatchRehooksAheadOfCompetingSwallowingHook_AndSkipsNonMatchingClasses()
    {
        Exception? threadFailure = null;
        int callbackCount = 0;
        int rehookCount = 0;
        string? lastRehookClass = null;

        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            using var pumpContext = new ApplicationContext();

            SynchronizationContext.Current!.Post(async _ =>
            {
                IntPtr competingSwallowHook = IntPtr.Zero;
                NativeMethods.LowLevelKeyboardProc? competingSwallowProc = null;

                try
                {
                    IntPtr rdpHwnd = new(0x1001);
                    IntPtr localHwnd = new(0x2002);
                    IntPtr currentForeground = localHwnd;

                    var rehookedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var firedAfterRehook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var testChord = new HotkeyChord(HotkeyModifiers.None, UnassignedTestTriggerVk, "TestUnassigned0xE9");

                    using var hook = new GlobalHotkeyHook(
                        logger: NullAppLogger.Instance,
                        uiContext: SynchronizationContext.Current,
                        foregroundRehookDelay: TimeSpan.FromMilliseconds(35),
                        getForegroundWindow: () => Volatile.Read(ref currentForeground),
                        getWindowClassName: hwnd => hwnd == rdpHwnd ? "TscShellContainerClass" : "Notepad",
                        onRehookedHook: cls =>
                        {
                            Interlocked.Increment(ref rehookCount);
                            lastRehookClass = cls;
                            Volatile.Read(ref rehookedTcs).TrySetResult();
                        });

                    hook.HotkeyPressed += (_, _) =>
                    {
                        Interlocked.Increment(ref callbackCount);
                        firedAfterRehook.TrySetResult();
                    };

                    Assert.True(
                        hook.Register(testChord, out int win32Err, ["TscShellContainerClass"]),
                        $"Register failed with Win32 error {win32Err}.");

                    // Install a competing hook AFTER GlobalHotkeyHook so it sits AHEAD in Windows LIFO order
                    // and swallows the trigger key (reproducing msrdc.exe focus-in hook behavior).
                    competingSwallowProc = (nCode, wParam, lParam) =>
                    {
                        if (nCode >= 0)
                        {
                            NativeMethods.KbdLlHookStruct kb = Marshal.PtrToStructure<NativeMethods.KbdLlHookStruct>(lParam);
                            if (kb.VkCode == UnassignedTestTriggerVk)
                            {
                                return (IntPtr)1;
                            }
                        }

                        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                    };

                    competingSwallowHook = NativeMethods.SetWindowsHookEx(
                        NativeMethods.WhKeyboardLl,
                        competingSwallowProc,
                        NativeMethods.GetModuleHandle(null),
                        0);
                    Assert.NotEqual(IntPtr.Zero, competingSwallowHook);

                    // 1. Before re-hook, competing hook swallows 0xE9 before GlobalHotkeyHook can see it.
                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    SendKey(UnassignedTestTriggerVk, keyUp: true);
                    await Task.Delay(60);
                    Assert.Equal(0, Volatile.Read(ref callbackCount));

                    // 2. Non-matching foreground window ("Notepad") must NOT trigger re-hook.
                    Volatile.Write(ref currentForeground, localHwnd);
                    hook.SimulateForegroundEventForTesting(localHwnd);
                    await Task.Delay(80);
                    Assert.Equal(0, Volatile.Read(ref rehookCount));

                    // 3. Switching to RDP then away to Notepad before debounce expires cancels the pending timer.
                    Volatile.Write(ref currentForeground, rdpHwnd);
                    hook.SimulateForegroundEventForTesting(rdpHwnd);
                    Volatile.Write(ref currentForeground, localHwnd);
                    hook.SimulateForegroundEventForTesting(localHwnd);
                    await Task.Delay(80);
                    Assert.Equal(0, Volatile.Read(ref rehookCount));

                    // 4. Simulate a stale LeftAlt left stuck from Alt+Tab into RDP, then focus RDP and stay focused.
                    hook.InjectTrackedModifierForTesting(TrackedModifierKeys.LeftAlt);
                    Volatile.Write(ref currentForeground, rdpHwnd);
                    hook.SimulateForegroundEventForTesting(rdpHwnd);

                    await rehookedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(1, Volatile.Read(ref rehookCount));
                    Assert.Equal("TscShellContainerClass", lastRehookClass);

                    // 5. GlobalHotkeyHook is now back AHEAD of the competing swallowing hook and stale Alt is cleared!
                    //    Hold 0xE9 down (swallowed downstream by competingSwallowHook so GetAsyncKeyState stays 0),
                    //    trigger a second foreground re-hook while still held, and verify repeats do NOT re-trigger.
                    var secondRehookTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Volatile.Write(ref rehookedTcs, secondRehookTcs);

                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    await firedAfterRehook.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(1, Volatile.Read(ref callbackCount));

                    // Trigger another foreground re-hook while 0xE9 is still held (and swallowed downstream).
                    hook.SimulateForegroundEventForTesting(rdpHwnd);
                    await secondRehookTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(2, Volatile.Read(ref rehookCount));

                    // Auto-repeat while still held after re-hook must NOT fire a 2nd callback; release resets state.
                    SendKey(UnassignedTestTriggerVk, keyUp: false);
                    SendKey(UnassignedTestTriggerVk, keyUp: true);
                    await Task.Delay(80);
                    Assert.Equal(1, Volatile.Read(ref callbackCount));
                }
                catch (Exception ex)
                {
                    threadFailure = ex;
                }
                finally
                {
                    if (competingSwallowHook != IntPtr.Zero)
                    {
                        NativeMethods.UnhookWindowsHookEx(competingSwallowHook);
                    }

                    GC.KeepAlive(competingSwallowProc);
                    pumpContext.ExitThread();
                }
            }, null);

            Application.Run(pumpContext);
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "WinForms STA test thread timed out.");
        Assert.Null(threadFailure);
    }

    [Fact]
    public async Task ForegroundWindowCallbackException_IsCaughtAndReportedViaUnexpectedExceptionOccurred()
    {
        var testChord = new HotkeyChord(HotkeyModifiers.None, UnassignedTestTriggerVk, "TestUnassigned0xE9");
        var faultTcs = new TaskCompletionSource<(string Context, Exception Ex)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var boom = new InvalidOperationException("Simulated GetClassName failure");

        using var hook = new GlobalHotkeyHook(
            logger: NullAppLogger.Instance,
            uiContext: new SynchronizationContext(),
            getWindowClassName: _ => throw boom);

        hook.UnexpectedExceptionOccurred += (ctx, ex) => faultTcs.TrySetResult((ctx, ex));

        Assert.True(hook.Register(testChord, out int win32Err, ["TscShellContainerClass"]), $"Register failed: {win32Err}");

        hook.SimulateForegroundEventForTesting(new IntPtr(0x1234));

        (string ctx, Exception ex) = await faultTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("foreground window", ctx, StringComparison.OrdinalIgnoreCase);
        Assert.Same(boom, ex);
        Assert.True(hook.IsHookThreadAlive);
    }

    private static void SendKey(ushort vk, bool keyUp)
    {
        TestInput[] inputs =
        [
            new TestInput
            {
                Type = InputKeyboard,
                Union = new TestInputUnion
                {
                    Keyboard = new TestKeybdInput
                    {
                        Vk = vk,
                        Scan = 0,
                        Flags = keyUp ? KeyEventFKeyUp : 0,
                        Time = 0,
                        ExtraInfo = 0,
                    },
                },
            },
        ];

        uint sent = SendInput(1, inputs, Marshal.SizeOf<TestInput>());
        Assert.Equal(1u, sent);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, TestInput[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct TestInput
    {
        public uint Type;
        public TestInputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct TestInputUnion
    {
        [FieldOffset(0)]
        public TestMouseInput Mouse;

        [FieldOffset(0)]
        public TestKeybdInput Keyboard;

        [FieldOffset(0)]
        public TestHardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestMouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestKeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestHardwareInput
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }
}
