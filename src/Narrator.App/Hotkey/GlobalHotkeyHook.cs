using System.Runtime.InteropServices;
using Narrator.Core.Diagnostics;
using Narrator.Core.Hotkey;

namespace Narrator.App.Hotkey;

public sealed class GlobalHotkeyHook : IGlobalHotkey, IUnexpectedExceptionSource
{
    private static readonly TimeSpan DefaultHookStartupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultHookShutdownTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DefaultForegroundRehookDelay = TimeSpan.FromMilliseconds(300);

    private readonly SynchronizationContext _uiContext;
    private readonly IAppLogger _logger;
    private readonly TimeSpan _hookStartupTimeout;
    private readonly TimeSpan _hookShutdownTimeout;
    private readonly TimeSpan _foregroundRehookDelay;
    private readonly Func<IntPtr> _getForegroundWindow;
    private readonly Func<IntPtr, string?> _getWindowClassName;
    private readonly Action? _beforeHookInstallHook;
    private readonly Action? _onHookThreadExitedHook;
    private readonly Action<string>? _onRehookedHook;
    private readonly object _lifecycleLock = new();

    private HookSession? _activeSession;
    private long _registrationGeneration;
    private bool _isRegistered;
    private HotkeyChord? _currentChord;
    private bool _disposed;

    public GlobalHotkeyHook(IAppLogger? logger = null, SynchronizationContext? uiContext = null)
        : this(
            logger,
            uiContext,
            DefaultHookStartupTimeout,
            DefaultHookShutdownTimeout,
            DefaultForegroundRehookDelay,
            getForegroundWindow: null,
            getWindowClassName: null,
            beforeHookInstallHook: null,
            onHookThreadExitedHook: null,
            onRehookedHook: null)
    {
    }

    internal GlobalHotkeyHook(
        IAppLogger? logger,
        SynchronizationContext? uiContext,
        TimeSpan? hookStartupTimeout = null,
        TimeSpan? hookShutdownTimeout = null,
        TimeSpan? foregroundRehookDelay = null,
        Func<IntPtr>? getForegroundWindow = null,
        Func<IntPtr, string?>? getWindowClassName = null,
        Action? beforeHookInstallHook = null,
        Action? onHookThreadExitedHook = null,
        Action<string>? onRehookedHook = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _uiContext = uiContext ?? SynchronizationContext.Current
            ?? throw new InvalidOperationException("A UI SynchronizationContext must be installed or supplied before creating GlobalHotkeyHook.");
        _hookStartupTimeout = hookStartupTimeout ?? DefaultHookStartupTimeout;
        _hookShutdownTimeout = hookShutdownTimeout ?? DefaultHookShutdownTimeout;
        _foregroundRehookDelay = foregroundRehookDelay ?? DefaultForegroundRehookDelay;
        _getForegroundWindow = getForegroundWindow ?? NativeMethods.GetForegroundWindow;
        _getWindowClassName = getWindowClassName ?? GetWindowClassNameWin32;
        _beforeHookInstallHook = beforeHookInstallHook;
        _onHookThreadExitedHook = onHookThreadExitedHook;
        _onRehookedHook = onRehookedHook;
    }

    public event EventHandler? HotkeyPressed;
    public event Action<string, Exception>? UnexpectedExceptionOccurred;

    public bool IsRegistered
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _isRegistered;
            }
        }
    }

    public HotkeyChord? CurrentChord
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _currentChord;
            }
        }
    }

    internal bool IsHookThreadAlive
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _activeSession?.Thread?.IsAlive ?? false;
            }
        }
    }

    internal void SimulateForegroundEventForTesting(IntPtr hwnd)
    {
        uint threadId;
        lock (_lifecycleLock)
        {
            if (_activeSession is null)
            {
                return;
            }

            lock (_activeSession.Gate)
            {
                threadId = _activeSession.ThreadId;
            }
        }

        if (threadId != 0)
        {
            NativeMethods.PostThreadMessage(threadId, NativeMethods.WmAppForegroundEvent, 0, hwnd);
        }
    }

    internal void InjectTrackedModifierForTesting(TrackedModifierKeys modifiers)
    {
        lock (_lifecycleLock)
        {
            _activeSession?.Matcher.ResetModifierKeys(modifiers);
        }
    }

    public bool Register(
        HotkeyChord chord,
        out int win32Error,
        IReadOnlyList<string>? rehookWindowClasses = null)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            win32Error = 0;

            bool carryOverHeld = _activeSession is not null
                && _activeSession.Matcher.TriggerVirtualKey == chord.VirtualKey
                && _activeSession.Matcher.IsTriggerHeld;
            TrackedModifierKeys initialModifiers = _activeSession is not null
                ? _activeSession.Matcher.CurrentTrackedModifierKeys
                : ReadCurrentModifierKeysFromOs();

            if (_isRegistered || _activeSession is not null)
            {
                UnregisterLocked();
            }

            HashSet<string>? rehookClassSet = BuildRehookClassSet(rehookWindowClasses);
            long sessionGeneration = Interlocked.Increment(ref _registrationGeneration);
            var matcher = new KeyboardHookChordMatcher(chord, initialModifiers, initiallyHeld: carryOverHeld);
            var session = new HookSession(sessionGeneration, matcher, rehookClassSet);
            var ready = new TaskCompletionSource<(bool Installed, int Win32Error)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            NativeMethods.LowLevelKeyboardProc proc = (nCode, wParam, lParam) =>
                HookCallback(nCode, wParam, lParam, session);
            session.Proc = proc;

            var thread = new Thread(() => RunHookThread(session, ready))
            {
                IsBackground = true,
                Name = "NarratorHotkeyHook",
            };
            session.Thread = thread;

            thread.Start();

            if (!ready.Task.Wait(_hookStartupTimeout))
            {
                Interlocked.Increment(ref _registrationGeneration);
                CancelSession(session);
                if (Environment.CurrentManagedThreadId != thread.ManagedThreadId)
                {
                    if (!thread.Join(_hookShutdownTimeout))
                    {
                        // Retain ownership until Unregister/Dispose if the thread is still unwinding;
                        // CancelSession already ensured it will never install or keep an active hook.
                        _activeSession = session;
                    }
                }

                win32Error = 1460; // ERROR_TIMEOUT
                _isRegistered = false;
                _currentChord = null;
                return false;
            }

            (bool hookInstalled, int installError) = ready.Task.GetAwaiter().GetResult();
            if (!hookInstalled)
            {
                thread.Join(_hookShutdownTimeout);
                win32Error = installError != 0 ? installError : 1;
                _isRegistered = false;
                _currentChord = null;
                return false;
            }

            _activeSession = session;
            _isRegistered = true;
            _currentChord = chord;
            return true;
        }
    }

    public void Unregister()
    {
        lock (_lifecycleLock)
        {
            UnregisterLocked();
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            UnregisterLocked();
        }
    }

    private void RunHookThread(HookSession session, TaskCompletionSource<(bool Installed, int Win32Error)> ready)
    {
        IntPtr hookHandle = IntPtr.Zero;
        IntPtr winEventHook = IntPtr.Zero;
        NativeMethods.WinEventDelegate? winEventProc = null;
        nuint rehookTimerId = 0;
        bool installed = false;
        NativeMethods.LowLevelKeyboardProc proc = session.Proc!;
        uint rehookDelayMs = (uint)Math.Clamp((long)_foregroundRehookDelay.TotalMilliseconds, 1, int.MaxValue);

        try
        {
            _beforeHookInstallHook?.Invoke();

            // Ensure this thread has a Win32 message queue before publishing ThreadId
            // so PostThreadMessage(WM_QUIT) from CancelSession never races queue creation.
            NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PmNoRemove);
            uint threadId = NativeMethods.GetCurrentThreadId();

            lock (session.Gate)
            {
                if (session.Canceled || Volatile.Read(ref _registrationGeneration) != session.Generation)
                {
                    ready.TrySetResult((false, 0));
                    return;
                }

                session.ThreadId = threadId;
            }

            IntPtr moduleHandle = NativeMethods.GetModuleHandle(null);
            hookHandle = NativeMethods.SetWindowsHookEx(
                NativeMethods.WhKeyboardLl,
                proc,
                moduleHandle,
                0);

            if (hookHandle == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                ready.TrySetResult((false, error));
                return;
            }

            lock (session.Gate)
            {
                if (session.Canceled || Volatile.Read(ref _registrationGeneration) != session.Generation)
                {
                    ready.TrySetResult((false, 0));
                    return;
                }
            }

            void HandleForegroundWindowChanged(IntPtr hwnd)
            {
                try
                {
                    if (hwnd == IntPtr.Zero
                        || Volatile.Read(ref _registrationGeneration) != session.Generation
                        || session.RehookWindowClasses is not { Count: > 0 } configuredClasses)
                    {
                        return;
                    }

                    if (MatchesRehookWindowClass(hwnd, configuredClasses, out _))
                    {
                        nuint armedId = NativeMethods.SetTimer(IntPtr.Zero, rehookTimerId, rehookDelayMs, IntPtr.Zero);
                        if (armedId != 0)
                        {
                            rehookTimerId = armedId;
                        }
                    }
                    else if (rehookTimerId != 0)
                    {
                        NativeMethods.KillTimer(IntPtr.Zero, rehookTimerId);
                        rehookTimerId = 0;
                    }
                }
                catch (Exception ex)
                {
                    const string message = "Unhandled exception in foreground window hook callback.";
                    try
                    {
                        _logger.Error(message, ex);
                    }
                    catch
                    {
                    }

                    RaiseUnexpectedException(message, ex);
                }
            }

            if (session.RehookWindowClasses is { Count: > 0 })
            {
                winEventProc = (_, eventType, hwnd, idObject, idChild, _, _) =>
                {
                    if (eventType != NativeMethods.EventSystemForeground
                        || idObject != NativeMethods.ObjIdWindow
                        || idChild != NativeMethods.ChildIdSelf)
                    {
                        return;
                    }

                    HandleForegroundWindowChanged(hwnd);
                };

                winEventHook = NativeMethods.SetWinEventHook(
                    NativeMethods.EventSystemForeground,
                    NativeMethods.EventSystemForeground,
                    IntPtr.Zero,
                    winEventProc,
                    0,
                    0,
                    NativeMethods.WinEventOutOfContext);

                if (winEventHook == IntPtr.Zero)
                {
                    _logger.Warn("SetWinEventHook(EVENT_SYSTEM_FOREGROUND) failed; foreground window re-hook is unavailable.");
                }
            }

            installed = true;
            ready.TrySetResult((true, 0));

            while (NativeMethods.GetMessage(out NativeMethods.Msg msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.Message == NativeMethods.WmAppForegroundEvent && msg.Hwnd == IntPtr.Zero)
                {
                    HandleForegroundWindowChanged((IntPtr)msg.LParam);
                    continue;
                }

                if (msg.Message == NativeMethods.WmTimer
                    && msg.Hwnd == IntPtr.Zero
                    && rehookTimerId != 0
                    && msg.WParam == rehookTimerId)
                {
                    NativeMethods.KillTimer(IntPtr.Zero, rehookTimerId);
                    rehookTimerId = 0;

                    if (Volatile.Read(ref _registrationGeneration) == session.Generation
                        && session.RehookWindowClasses is { Count: > 0 } configuredClasses)
                    {
                        IntPtr currentFg = _getForegroundWindow();
                        if (currentFg != IntPtr.Zero
                            && MatchesRehookWindowClass(currentFg, configuredClasses, out string? matchedClass))
                        {
                            ReinstallKeyboardHookOnHookThread(moduleHandle, proc, session, ref hookHandle, matchedClass!);
                        }
                    }

                    continue;
                }

                NativeMethods.TranslateMessage(in msg);
                NativeMethods.DispatchMessage(in msg);
            }
        }
        catch (Exception ex)
        {
            if (!installed)
            {
                int error = Marshal.GetLastWin32Error();
                ready.TrySetResult((false, error));
            }

            const string message = "Low-level keyboard hook thread encountered an error.";
            _logger.Error(message, ex);
            RaiseUnexpectedException(message, ex);
        }
        finally
        {
            if (rehookTimerId != 0)
            {
                NativeMethods.KillTimer(IntPtr.Zero, rehookTimerId);
            }

            if (winEventHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(winEventHook);
            }

            if (hookHandle != IntPtr.Zero)
            {
                if (!NativeMethods.UnhookWindowsHookEx(hookHandle))
                {
                    int unhookError = Marshal.GetLastWin32Error();
                    _logger.Warn($"UnhookWindowsHookEx failed with Win32 error {unhookError}.");
                }
            }

            GC.KeepAlive(winEventProc);
            GC.KeepAlive(proc);
            _onHookThreadExitedHook?.Invoke();
        }
    }

    private void ReinstallKeyboardHookOnHookThread(
        IntPtr moduleHandle,
        NativeMethods.LowLevelKeyboardProc proc,
        HookSession session,
        ref IntPtr hookHandle,
        string matchedClassName)
    {
        // Install the replacement hook BEFORE unhooking the previous handle while this hook thread
        // is outside GetMessage, achieving zero blind gap and zero duplicate callbacks.
        IntPtr replacementHook = NativeMethods.SetWindowsHookEx(
            NativeMethods.WhKeyboardLl,
            proc,
            moduleHandle,
            0);

        if (replacementHook == IntPtr.Zero)
        {
            int rehookError = Marshal.GetLastWin32Error();
            _logger.Warn($"Foreground re-hook failed for window class '{matchedClassName}' (Win32 error {rehookError}); keeping existing hook.");
            return;
        }

        IntPtr previousHook = hookHandle;
        hookHandle = replacementHook;

        if (previousHook != IntPtr.Zero && !NativeMethods.UnhookWindowsHookEx(previousHook))
        {
            int unhookError = Marshal.GetLastWin32Error();
            _logger.Warn($"UnhookWindowsHookEx failed during foreground re-hook (Win32 error {unhookError}).");
        }

        // Resync tracked modifier state from OS in case the target window swallowed a modifier
        // key-up (such as Alt+Tab) before re-hook restored top chain priority, while preserving
        // trigger held state so repeat deduplication survives even when swallowed downstream.
        session.Matcher.ResetModifierKeys(ReadCurrentModifierKeysFromOs());
        _onRehookedHook?.Invoke(matchedClassName);
    }

    private bool MatchesRehookWindowClass(
        IntPtr hwnd,
        HashSet<string> rehookClasses,
        out string? matchedClassName)
    {
        matchedClassName = _getWindowClassName(hwnd);
        return !string.IsNullOrEmpty(matchedClassName) && rehookClasses.Contains(matchedClassName);
    }

    private static HashSet<string>? BuildRehookClassSet(IReadOnlyList<string>? classes)
    {
        if (classes is null || classes.Count == 0)
        {
            return null;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < classes.Count; i++)
        {
            string? trimmed = classes[i]?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                set.Add(trimmed);
            }
        }

        return set.Count > 0 ? set : null;
    }

    internal static unsafe string? GetWindowClassNameWin32(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        char* buffer = stackalloc char[257];
        int length = NativeMethods.GetClassName(hwnd, buffer, 257);
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    private void UnregisterLocked()
    {
        // Invalidate the current generation first so the hook callback immediately stops
        // suppressing keys or delivering stale posted UI callbacks.
        Interlocked.Increment(ref _registrationGeneration);
        _isRegistered = false;
        _currentChord = null;

        HookSession? session = _activeSession;
        _activeSession = null;

        if (session is null)
        {
            return;
        }

        CancelSession(session);

        Thread? thread = session.Thread;
        if (thread is not null && Environment.CurrentManagedThreadId != thread.ManagedThreadId)
        {
            if (!thread.Join(_hookShutdownTimeout))
            {
                _logger.Warn("Timed out waiting for low-level keyboard hook thread to exit.");
            }
        }
    }

    private static void CancelSession(HookSession session)
    {
        uint threadIdToQuit;
        lock (session.Gate)
        {
            session.Canceled = true;
            threadIdToQuit = session.ThreadId;
        }

        if (threadIdToQuit != 0)
        {
            NativeMethods.PostThreadMessage(threadIdToQuit, NativeMethods.WmQuit, 0, 0);
        }
    }

    private unsafe IntPtr HookCallback(
        int nCode,
        IntPtr wParam,
        IntPtr lParam,
        HookSession session)
    {
        if (nCode >= 0 && Volatile.Read(ref _registrationGeneration) == session.Generation)
        {
            try
            {
                NativeMethods.KbdLlHookStruct kb = *(NativeMethods.KbdLlHookStruct*)lParam;
                int msg = unchecked((int)wParam);

                if (session.Matcher.ShouldTrigger(msg, kb.VkCode))
                {
                    DispatchHotkeyPressed(session.Generation);
                }
            }
            catch (Exception ex)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    const string message = "Unhandled exception in low-level keyboard hook callback.";
                    _logger.Error(message, ex);
                    RaiseUnexpectedException(message, ex);
                });
            }
        }

        // Observe-only pass-through: never swallow or inject keys.
        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static TrackedModifierKeys ReadCurrentModifierKeysFromOs()
    {
        TrackedModifierKeys keys = TrackedModifierKeys.None;

        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VkLControl) & 0x8000) != 0)
        {
            keys |= TrackedModifierKeys.LeftControl;
        }

        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VkRControl) & 0x8000) != 0)
        {
            keys |= TrackedModifierKeys.RightControl;
        }

        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VkLShift) & 0x8000) != 0)
        {
            keys |= TrackedModifierKeys.LeftShift;
        }

        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VkRShift) & 0x8000) != 0)
        {
            keys |= TrackedModifierKeys.RightShift;
        }

        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VkLMenu) & 0x8000) != 0)
        {
            keys |= TrackedModifierKeys.LeftAlt;
        }

        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VkRMenu) & 0x8000) != 0)
        {
            keys |= TrackedModifierKeys.RightAlt;
        }

        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VkLWin) & 0x8000) != 0)
        {
            keys |= TrackedModifierKeys.LeftWin;
        }

        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VkRWin) & 0x8000) != 0)
        {
            keys |= TrackedModifierKeys.RightWin;
        }

        return keys;
    }

    private void DispatchHotkeyPressed(long sessionGeneration)
    {
        _uiContext.Post(_ => InvokeHotkeyPressedIfCurrent(sessionGeneration), null);
    }

    private void InvokeHotkeyPressedIfCurrent(long sessionGeneration)
    {
        if (Volatile.Read(ref _registrationGeneration) != sessionGeneration)
        {
            return;
        }

        try
        {
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            const string message = "Unhandled exception in HotkeyPressed subscriber.";
            _logger.Error(message, ex);
            RaiseUnexpectedException(message, ex);
        }
    }

    private void RaiseUnexpectedException(string context, Exception exception)
    {
        try
        {
            UnexpectedExceptionOccurred?.Invoke(context, exception);
        }
        catch (Exception ex)
        {
            _logger.Error("UnexpectedExceptionOccurred subscriber threw an exception.", ex);
        }
    }

    private sealed class HookSession(
        long generation,
        KeyboardHookChordMatcher matcher,
        HashSet<string>? rehookWindowClasses)
    {
        public long Generation { get; } = generation;
        public KeyboardHookChordMatcher Matcher { get; } = matcher;
        public HashSet<string>? RehookWindowClasses { get; } = rehookWindowClasses;
        public object Gate { get; } = new();
        public bool Canceled;
        public uint ThreadId;
        public Thread? Thread;
        public NativeMethods.LowLevelKeyboardProc? Proc;
    }
}
