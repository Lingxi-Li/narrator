# Narrator — Project Design Document

## 1. Overview

Narrator is a headless Windows desktop utility written in C# (.NET 10) that reads clipboard text aloud using Azure AI Speech neural voices.
It runs solely as a Windows system tray icon with no main window and responds to a single configurable global hotkey to start speaking or stop playback immediately.

### Goals

- Provide a zero-window Windows tray application (`net10.0-windows`, `WinExe`, WinForms `ApplicationContext`) with **Reload configuration** and **Exit** tray menu items.
- Integrate directly with Azure AI Speech via `Microsoft.CognitiveServices.Speech` using a configurable subscription key, region, and voice name (defaulting to `zh-CN-XiaoxiaoMultilingualNeural`).
- Register a single configurable global Windows keyboard hotkey via an observe-only pass-through low-level keyboard hook (`WH_KEYBOARD_LL`, default `Ctrl+Shift+;`) that starts speaking clipboard text when idle and interrupts playback immediately when busy, including while Remote Desktop / Windows App windows are focused.
- Perform a silent no-op (no speech, no sound or popup, no Azure request) whenever the clipboard has no usable text, including empty, whitespace-only, non-text (images, files), or text that becomes empty after text processing and sanitization.
- Run a configurable text processing and W3C SSML pipeline supporting ordered replacement rules, XML escaping, speech rate, pitch, and optional CJK/Latin boundary breaks.
- Load and live-reload `config.json` from the executable directory without restarting the process.

### Non-Goals

- Main application windows, configuration dialogs, or balloon/toast popups during normal operation.
- SAPI 5, `NaturalVoiceSAPIAdapter`, or local/offline TTS fallbacks.
- Automatic background clipboard monitoring.

## 2. Technology Stack and Solution Layout

- **SDK and Target Frameworks**: .NET 10 SDK (`net10.0-windows` for `Narrator.App` and `Narrator.App.Tests`; `net10.0` for `Narrator.Core` and `Narrator.Core.Tests`).
- **Publishing**: `Narrator.App` defaults to compressed single-file self-contained `win-x64` builds and publishing (`RuntimeIdentifier=win-x64`, `SelfContained=true`, `PublishSingleFile=true`, `EnableCompressionInSingleFile=true`, `SatelliteResourceLanguages=en-US`) without self-extracting native libraries, isolating running instances from background shared .NET runtime upgrades while keeping `dist\` compact and free of `%TEMP%` extraction caches.
- **Compiler Settings**: C# with `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`, and `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
- **Packages**:
  - `Narrator.App`: `Microsoft.CognitiveServices.Speech` (`1.53.1`).
  - `Narrator.Core`: no external NuGet dependencies.
  - `Narrator.Core.Tests` and `Narrator.App.Tests`: `Microsoft.NET.Test.Sdk`, `xunit`, `xunit.runner.visualstudio`.

```text
narrator/
├── .gitignore
├── README.md
├── Narrator.sln
├── docs/
│   └── design.md
├── scripts/
│   └── package-dist.ps1
├── src/
│   ├── Narrator.Core/
│   │   ├── Narrator.Core.csproj
│   │   ├── Config/
│   │   │   ├── AppConfig.cs
│   │   │   ├── ConfigLoader.cs
│   │   │   └── ConfigLoadResult.cs
│   │   ├── Diagnostics/
│   │   │   ├── AppFaultInfo.cs
│   │   │   └── IAppLogger.cs
│   │   ├── Hotkey/
│   │   │   ├── HotkeyChord.cs
│   │   │   ├── HotkeyModifiers.cs
│   │   │   └── HotkeyParser.cs
│   │   ├── Playback/
│   │   │   ├── IAudioPlayer.cs
│   │   │   ├── IClipboardReader.cs
│   │   │   ├── ISpeechEngine.cs
│   │   │   ├── SpeechSynthesisOutcome.cs
│   │   │   ├── PlaybackState.cs
│   │   │   └── PlaybackCoordinator.cs
│   │   └── TextProcessing/
│   │       ├── TextProcessingPipeline.cs
│   │       ├── UnicodeSanitizer.cs
│   │       ├── TextChunker.cs
│   │       └── SsmlBuilder.cs
│   └── Narrator.App/
│       ├── Narrator.App.csproj
│       ├── config.example.json
│       ├── Program.cs
│       ├── NarratorApplicationContext.cs
│       ├── Audio/
│       │   ├── WavPcmParser.cs
│       │   └── WinMmAudioPlayer.cs
│       ├── Clipboard/
│       │   └── WinFormsClipboardReader.cs
│       ├── Diagnostics/
│       │   ├── FileAppLogger.cs
│       │   └── ProcessRestartLauncher.cs
│       ├── Hotkey/
│       │   ├── IGlobalHotkey.cs
│       │   ├── NativeMethods.cs
│       │   ├── KeyboardHookChordMatcher.cs
│       │   └── GlobalHotkeyHook.cs
│       ├── Speech/
│       │   ├── AzureResourceHealthChecker.cs
│       │   └── AzureSpeechEngine.cs
│       └── UI/
│           ├── FaultDialog.cs
│           └── TrayIconFactory.cs
└── tests/
    ├── Narrator.Core.Tests/
    │   ├── Narrator.Core.Tests.csproj
    │   ├── ConfigLoaderTests.cs
    │   ├── HotkeyParserTests.cs
    │   ├── TextProcessingPipelineTests.cs
    │   ├── UnicodeSanitizerTests.cs
    │   ├── TextChunkerTests.cs
    │   ├── SsmlBuilderTests.cs
    │   └── PlaybackCoordinatorTests.cs
    └── Narrator.App.Tests/
        ├── Narrator.App.Tests.csproj
        ├── GlobalHotkeyHookTests.cs
        ├── FaultHandlingTests.cs
        ├── TrayIconFactoryTests.cs
        ├── AzureResourceHealthCheckerTests.cs
        ├── AzureSpeechEngineTests.cs
        ├── NarratorApplicationContextTests.cs
        └── WinMmAudioPlayerTests.cs
```

Separating platform-independent logic into `Narrator.Core` allows unit testing of configuration loading, hotkey parsing, text processing, SSML generation, chunking, and playback concurrency without WinForms handles or live Azure credentials.

## 3. Architecture and Component Contracts

```text
┌───────────────────────────┐         ┌─────────────────────────────┐
│ GlobalHotkeyHook          │         │ NotifyIcon + ContextMenu    │
│ Win32 WH_KEYBOARD_LL      │         │ Reload configuration / Exit │
└─────────────┬─────────────┘         └──────────────┬──────────────┘
              │ Post to UI STA                       │ Menu click (UI STA)
              ▼                                      ▼
┌───────────────────────────────────────────────────────────────────┐
│ NarratorApplicationContext (UI STA thread, lifecycle gate)        │
├─────────────────────────────┬─────────────────────────────────────┤
│ WinFormsClipboardReader     │ ConfigLoader + Hotkey re-binding    │
│ (reads on UI STA thread)    │ + AzureSpeechEngine swap            │
└─────────────┬───────────────┴──────────────────────┬──────────────┘
              │ rawText (only when Idle)             │ config + engine
              ▼                                      ▼
┌───────────────────────────────────────────────────────────────────┐
│ PlaybackCoordinator (background session)                          │
│ Preparing ─► TextProcessingPipeline ─► UnicodeSanitizer ─►        │
│ TextChunker (SSML byte & pause budgets) ─► SsmlBuilder ─► Speaking│
└─────────────────────────────┬─────────────────────────────────────┘
                              │ SpeakSsmlAsync / StopAsync
                              ▼
┌───────────────────────────────────────────────────────────────────┐
│ AzureSpeechEngine (Microsoft.CognitiveServices.Speech)            │
│ Default Windows Audio Output                                      │
└───────────────────────────────────────────────────────────────────┘
```

### 3.1 Process Startup and Single Instance (`Program`)

- `Main` is annotated with `[STAThread]` so WinForms, COM clipboard APIs, and `NotifyIcon` run on a Single-Threaded Apartment.
- On startup, `Program` creates a named `Mutex` (`Local\Narrator_SingleInstance_Mutex`, `initiallyOwned: true`, `out bool createdNew`).
- If `createdNew` is `false`, the process exits immediately with exit code `0` and shows no UI.
- `ApplicationConfiguration.Initialize()` runs first, followed immediately by `Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException)` and explicit installation of a `WindowsFormsSynchronizationContext` via `SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext())` before instantiating `NarratorApplicationContext` so UI-thread marshaling is guaranteed even before any `Control` handle is created.
- `Program` caches `Environment.ProcessPath` on startup, routes `Application.ThreadException` into `NarratorApplicationContext.ReportFatalException(...)` (while logging terminating `AppDomain.CurrentDomain.UnhandledException` notifications on a best-effort basis because the CLR terminates immediately afterward), and disposes `NarratorApplicationContext` plus releases and disposes the `Mutex` inside `finally`.
- If `context.RestartRequested` is `true` on exit, `Program` invokes `ProcessRestartLauncher.TryLaunch(...)` **after** the single-instance `Mutex` has been released and closed, calling Win32 `CreateProcessW` directly with zero extra managed assembly loads so restarts succeed even if an in-place .NET runtime upgrade deleted the process's original shared runtime directory.

### 3.2 System Tray Host and Lifecycle Serialization (`NarratorApplicationContext`)

- `NarratorApplicationContext` inherits from `System.Windows.Forms.ApplicationContext` and never creates a visible `Form`.
- It creates a `NotifyIcon` with programmatically generated 32x32 icons (`TrayIconFactory`, converted via `GetHicon` with `DestroyIcon` cleanup of the temporary native handle after cloning) and a `ContextMenuStrip` containing two items: **Reload configuration** and **Exit**.
- Left-clicking the tray icon (`NotifyIcon.MouseClick` with `MouseButtons.Left`) triggers **Reload configuration** during normal operation, or opens the unexpected-error `FaultDialog` (with **Restart**, **Exit**, and **Cancel** actions plus expandable exception details) when the application is in a faulted lockdown state; right-click opens the context menu and other mouse buttons are ignored.
- Idle (blue), active-speaking (green), resource-checking (amber yellow `#D97706`), and non-transient error/alert (red) `Icon` instances are pre-created once on startup and swapped on the UI thread via the captured `SynchronizationContext`.
- Tray icon and tooltip text (capped to WinForms' 63-character limit) are updated exclusively on the UI thread by reading live coordinator state and alert status in priority order:
  1. Red + `Narrator - Restart (<ExceptionTypeName>)` when an unexpected runtime exception has latched the faulted lockdown state (highest priority; blocks playback and configuration reload until restart or exit).
  2. Yellow + `Narrator - Checking (<resourceName>)` while startup or reload resource health checks are in progress.
  3. Red + `Narrator - <resourceName>: <shortStatus>` when a startup or reload resource health check fails (preceding the fatal error dialog and exit).
  4. Red + `Narrator - Config error` when no valid configuration is loaded (hides without clearing any underlying playback alert).
  5. Red + `Narrator - Hotkey error` when configuration is valid but hotkey registration failed (hides without clearing any underlying playback alert).
  6. Green + `Narrator - Speaking` when `PlaybackState` is `Preparing` or `Speaking` (immediate visual feedback on hotkey trigger).
  7. Red + `Narrator (<available>/<total>) - Quota exceeded`, `Narrator (<available>/<total>) - Quota or access error`, `Narrator (<available>/<total>) - Auth error`, or `Narrator (<available>/<total>) - Rate or quota limit` (or `No resources available`) when `PlaybackState` is `Idle` or `Stopping` with a latched non-transient `SpeechAlertKind` or an empty candidate pool (`0/<total>`).
  8. Blue + `Narrator (<available>/<total>)` when `PlaybackState` is `Idle` or `Stopping` with valid config, registered hotkey, remaining candidates, and no active alert (including after transient network or server timeouts).
- **Unexpected exception lockdown (`ReportFatalException` and `FaultDialog`)**:
  - Expected/recoverable conditions (clipboard busy `ExternalException` retries, `RegexMatchTimeoutException`, invalid `config.json` edits, `_engineFactory` initialization failure during reload, transient background pre-connect errors, and normal cancellation/timeouts) continue to use their dedicated recovery paths without locking down.
  - Any unexpected runtime exception reported via `IUnexpectedExceptionSource` (`WinFormsClipboardReader`, `PlaybackCoordinator`, `GlobalHotkeyHook`, `AzureSpeechEngine`), caught at top-level event/lifecycle handlers (including unexpected health-check exceptions), or delivered by `Application.ThreadException` atomically latches the first `AppFaultInfo` (first-fault-wins), pauses playback admission, stops active playback asynchronously, unregisters the global hotkey, disables **Reload configuration**, and turns the tray icon red with tooltip `Narrator - Restart (<ExceptionTypeName>)`.
  - Left-clicking the faulted tray icon displays `FaultDialog` (WinForms `TaskDialog` with a native Win32 `MessageBoxW` fallback preserving full details) showing the full exception details and offering **Restart**, **Exit**, and **Cancel** (re-entrancy guarded while open).
- All UI callbacks check a `_disposed` flag on the UI thread before touching `NotifyIcon` or menu items so late background notifications never access disposed WinForms controls.
- All `async void` WinForms event handlers (hotkey press, **Reload configuration**, and **Exit**) wrap their entire body in `try/catch` to log unexpected exceptions and keep the message pump alive.
- **Lifecycle gate and shutdown cancellation**:
  - A `SemaphoreSlim(1, 1)` (`_lifecycleGate`), a `_isExiting` flag, and a `_shutdownCts` (`CancellationTokenSource`) serialize startup health checking, **Reload configuration**, and **Exit**, while `PlaybackCoordinator.PauseAdmission()` prevents new playback from starting during health checking, reload, or exit.
  - Duplicate **Reload configuration** clicks while a startup check or reload is already in progress are ignored, and the menu item is disabled while checking or reloading.
  - Triggering **Exit** immediately sets `_isExiting = true` and cancels `_shutdownCts`, interrupting any in-flight health check or reload wait so Exit never blocks behind retries or reload's stop timeout.
- **Startup and reload resource health check (`AzureResourceHealthChecker`)**:
  - Whenever `config.json` parses cleanly on startup or **Reload configuration**, `NarratorApplicationContext` runs a blocking-admission health check sequentially over all configured `azureSpeech.resources` before committing the configuration, registering/activating the hotkey for playback, or starting `Preconnect()`.
  - The WinForms message pump remains active via `async/await` so the yellow checking icon and tooltip stay responsive and **Exit** remains available to cancel in-flight retries.
  - Each resource is probed via `POST https://<region>.tts.speech.microsoft.com/cognitiveservices/v1` using zero-billable-character SSML (`<speak version="1.0" xml:lang="..."><voice name="..."></voice></speak>`), validating subscription key, region, configured voice availability, and gateway access without consuming TTS character quota.
  - Deterministic errors (`401`, `403`, `429`, `400`, or other non-408 `4xx`) fail immediately without retry; transient network errors (DNS/socket exceptions, 5-second per-attempt timeout, `408`, or `5xx`) automatically retry twice with `2s` and `4s` backoff (3 attempts total) before failing.
  - Checking stops immediately at the first unavailable resource; the tray icon turns red, a modal error dialog reports the failed resource name, region, and reason, and Narrator exits cleanly after the user clicks **OK**.
- **Startup with missing or invalid `config.json`**:
  - The app starts in the tray with tooltip `Narrator - Config error` and writes validation errors to `narrator.log`.
  - The user can edit `config.json` and select **Reload configuration**, or select **Exit**.
- **Transactional Reload configuration flow**:
  1. Acquire `_lifecycleGate` (non-blocking `Wait(0)` so concurrent reloads are ignored) and disable the **Reload configuration** menu item.
  2. Read and validate `config.json` from `AppContext.BaseDirectory`; if invalid, log all validation errors and keep the existing valid config, hotkey, and engine active (or stay in `Config error` if none was loaded).
  3. Construct the replacement `AzureSpeechEngine` before mutating any live state so configuration or SDK initialization failures abort cleanly without touching the active hotkey or engine.
  4. Pause new playback admission on `PlaybackCoordinator` and call `StopAndWaitAsync(reloadStopTimeout, _shutdownCts.Token)` (default `5 seconds`).
  5. If stopping times out or `_isExiting` is `true`, dispose the unused replacement engine, log the reason, leave the active engine untouched (on timeout), and abort the reload.
  6. Switch the tray icon to yellow (`Narrator - Checking (<resourceName>)`), detach and dispose the already-drained previous engine so its post-stop or idle reconnects cannot run during probing, and sequentially check all configured `azureSpeech.resources` via `AzureResourceHealthChecker`.
     If any resource fails, stop checking, dispose the unused replacement engine, unregister the hotkey, switch the tray icon to red, release `_lifecycleGate`, show the modal error dialog, and exit cleanly after confirmation.
  7. Re-register the global hotkey hook (`GlobalHotkeyHook.Register`) to apply any chord changes and refresh top hook-chain priority; if registration fails, attempt to restore the previous hotkey (if one was registered) and log the Win32 error code.
  8. Commit the new configuration and replacement `AzureSpeechEngine` into `PlaybackCoordinator` and trigger background `Preconnect()` on the newly active engine.
  9. In `finally`, resume playback admission (unless `_isExiting` or a fatal health-check exit is pending), re-enable the **Reload configuration** menu item on the UI thread (unless exiting/disposed/fatal exit pending), refresh the tray tooltip, and release `_lifecycleGate`.
- **Bounded Exit flow**:
  1. Mark `_isExiting = true`, cancel `_shutdownCts`, disable tray menu items, unregister the global hotkey, and pause new playback admission.
  2. Compute a single total shutdown deadline (default `3 seconds`) covering `_lifecycleGate.WaitAsync(remaining)` plus `PlaybackCoordinator.StopAndWaitAsync(remaining)`.
  3. If `_lifecycleGate` is acquired and `StopAndWaitAsync` drains within the deadline, dispose the active speech engine cleanly.
  4. If either the gate acquisition or stop drain times out, log a warning and skip native speech-engine disposal so teardown never races a still-running native SDK call before process exit.
  5. Mark `_disposed = true`, hide (`Visible = false`) and dispose `NotifyIcon`, dispose `ContextMenuStrip` and icon resources, unhook and dispose `GlobalHotkeyHook`, and call `ExitThread()`.

### 3.3 Global Hotkey (`GlobalHotkeyHook`, `KeyboardHookChordMatcher`, and `HotkeyParser`)

- `GlobalHotkeyHook` installs a Win32 low-level keyboard hook (`SetWindowsHookExW` with `WH_KEYBOARD_LL`, `13`) via `[LibraryImport]` so the configured hotkey remains active even when Remote Desktop / Windows App sessions disable standard `RegisterHotKey` notifications.
- The hook runs on a dedicated background thread (`NarratorHotkeyHook`) with its own Win32 `GetMessageW` loop (pre-creating its queue with `PeekMessageW` before signaling readiness and exiting cleanly via `PostThreadMessageW(WM_QUIT)` + `UnhookWindowsHookEx`), keeping the callback lock-free and isolated from UI stalls to reduce the risk of Windows removing the hook on low-level hook timeout.
- `GlobalHotkeyHook` requires a non-null UI `SynchronizationContext` (captured from `SynchronizationContext.Current` or supplied explicitly) and marshals matched triggers asynchronously via `Post` with a monotonic registration-generation check so stale events after `Unregister`, `Register`, or `Dispose` are discarded and clipboard reads always execute on the UI STA thread.
- `KeyboardHookChordMatcher` tracks observed modifier key-down and key-up transitions (`Left`/`Right`/generic `Ctrl`, `Shift`, `Alt`, and `Win`, seeded from `GetAsyncKeyState` on initial registration and carried across re-registration) and trigger key held state across `WM_KEYDOWN`/`WM_KEYUP` and `WM_SYSKEYDOWN`/`WM_SYSKEYUP`, ensuring exact modifier matching and repeat deduplication remain reliable even if a downstream hook swallows events.
- The hook is strictly observe-only pass-through: it never swallows keys and never calls `SendInput`, unconditionally forwarding every event via `CallNextHookEx` so no stuck-key or modifier-masking side effects can occur.
- Because Remote Desktop clients (`msrdc.exe` / `mstsc.exe`, class `TscShellContainerClass`) install their own swallowing `WH_KEYBOARD_LL` hook on window activation and preempt earlier hooks in Windows' LIFO chain, `GlobalHotkeyHook` optionally installs a `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` observer on the same hook thread whenever `hotkeyRehookWindowClasses` is non-empty.
- On foreground activation, `GetClassNameW` checks whether the activated window's class matches `hotkeyRehookWindowClasses` (case-insensitive); non-matching local windows incur no timer or re-hook, while matching windows arm a coalesced 300 ms one-shot `SetTimer` that re-checks the current foreground class on expiry, swaps the `WH_KEYBOARD_LL` hook handle in place (installing the replacement handle before unhooking the previous handle while outside `GetMessageW` for zero blind gap and zero duplicate callbacks), and re-syncs tracked modifier state from `GetAsyncKeyState` (while preserving trigger held state for repeat deduplication) to recover any modifier key-up swallowed during `Alt+Tab` activation.
- Because Narrator runs at standard user privilege, Windows UIPI still prevents low-level hooks from intercepting keystrokes directed to elevated (administrator) foreground windows.
- Default binding is `Ctrl+Shift+;` (`HotkeyModifiers.Control | HotkeyModifiers.Shift`, virtual key `VK_OEM_1 = 0xBA`).
- `HotkeyParser.TryParse(string input, out HotkeyChord chord, out string? error)`:
  - Splits tokens on `+` while supporting a literal trailing `+` key (such as `Ctrl+Shift++`) and named aliases (`Plus`, `OemPlus`).
  - Modifiers (case-insensitive): `Ctrl`/`Control`, `Shift`, `Alt`, `Win`/`Windows`.
  - Requires at least one modifier for regular typing/navigation keys, while allowing standalone non-typing function/utility keys (`F1`–`F24`, `Pause`, and `ScrollLock`/`Scroll`) without modifiers; always rejects duplicate modifiers.
  - Supported keys (case-insensitive): `A`–`Z`, `0`–`9`, `F1`–`F24`, navigation/editing/utility keys (`Space`, `Enter`/`Return`, `Tab`, `Backspace`, `Insert`, `Delete`, `Home`, `End`, `PageUp`, `PageDown`, `Up`, `Down`, `Left`, `Right`, `Pause`, `ScrollLock`/`Scroll`, `Escape`), and OEM punctuation (`;`/`Semicolon`/`Oem1`, `=`/`Equals`/`Plus`/`OemPlus`, `,`/`Comma`/`OemComma`, `-`/`Minus`/`OemMinus`, `.`/`Period`/`OemPeriod`, `/`/`Slash`/`Oem2`, `` ` ``/`Backtick`/`OemTilde`/`Oem3`, `[`/`OemOpenBrackets`/`Oem4`, `\`/`Backslash`/`Oem5`, `]`/`OemCloseBrackets`/`Oem6`, `'`/`Quote`/`Oem7`).
  - Rejects empty input, missing key, multiple non-modifier keys, or unknown tokens.

### 3.4 Clipboard Reading (`WinFormsClipboardReader`)

- Executes synchronously on the WinForms UI STA thread only when the coordinator confirms playback is currently `Idle` and not suspended for reload/exit.
- Retries up to 5 times with a 15 ms delay on `ExternalException` to tolerate brief clipboard locks held by other Windows processes.
- Checks `Clipboard.ContainsText(TextDataFormat.UnicodeText)` (falling back to `TextDataFormat.Text`) and reads with `Clipboard.GetText(...)`.
- Returns `null` if the clipboard contains no text (empty, images, files, custom formats), is whitespace-only, or cannot be opened after retries.
- Never modifies clipboard contents.

### 3.5 Playback State Machine and Concurrency (`PlaybackCoordinator`)

`PlaybackCoordinator` lives in `Narrator.Core` and manages the playback lifecycle across four explicit states: `Idle`, `Preparing`, `Speaking`, and `Stopping`.

```text
           hotkey (clipboard has text)
  ┌──────┐ ──────────────────────────► ┌───────────┐
  │ Idle │ ◄────────────────────────── │ Preparing │ (background rules/sanitize/chunk)
  └──▲───┘    empty after processing   └─────┬─────┘
     │                                       │ chunks ready (atomic check: not cancelled)
     │ all synthesis & stop                  ▼
     │ tasks finished                  ┌──────────┐
     │                                 │ Speaking │ (sequential chunk synthesis)
     │                                 └─────┬────┘
     │                                       │ hotkey / reload / exit
     │                                       ▼
     │                                 ┌──────────┐
     └─────────────────────────────────┤ Stopping │ (cancels CTS + awaits StopAsync
                                       └──────────┘  and active session task)
```

#### Atomic Admission, Background Processing, and Coalesced Stopping

- All state transitions are guarded by `object _gate`, and `StateChanged` events are always raised **outside** `_gate` to avoid deadlocks or lock-ordering inversions.
- **Hotkey pressed while `Idle` (and admission not paused)**:
  1. Read raw clipboard text on the UI thread via `IClipboardReader.TryReadText()`.
  2. If `string.IsNullOrWhiteSpace(rawText)`, remain `Idle` and return immediately (silent no-op).
  3. Snapshot the active `AppConfig` and `ISpeechEngine`, create a session `CancellationTokenSource`, transition state to `Preparing`, increment `_generation`, and launch a background `Task` (`_activeSessionTask`).
  4. On the background thread, run `TextProcessingPipeline.Process` (rules, XML sanitization, whole-text edge cleanup, and pause normalization), honoring the session's `CancellationToken`.
  5. If preprocessing returns `null`, return to `Idle` without invoking `ISpeechEngine`.
     Otherwise, check the estimated duration of the whole utterance before splitting it into SSML chunks or checking the audio cache.
     If it exceeds `ssml.maxUtteranceDurationSeconds`, use the literal `Text too long` instead, without reapplying text rules, modifying the clipboard, or sending any of the original text to Azure.
  6. Transition `Preparing -> Speaking` under `_gate` only if the session is still active and not cancelled; if already cancelled, skip synthesis completely.
  7. For each SSML chunk, call `await engine.SpeakSsmlAsync(chunkSsml, ct)`:
     - On `SpeechSynthesisOutcome.Completed`: clear any latched `ActiveAlert` (guarded by `_configGeneration`) and proceed to the next chunk.
     - On `SpeechSynthesisOutcome.CanceledByUser`: break immediately without altering `ActiveAlert`.
     - On a non-transient alert outcome (`QuotaExceeded`, `QuotaOrAccessDenied`, `AuthenticationError`, `RateOrQuotaLimited`): latch `ActiveAlert` (guarded by `_configGeneration`), log, and break immediately so remaining chunks are aborted.
     - On generic `SpeechSynthesisOutcome.Failed`: log and break immediately without clearing a previously latched `ActiveAlert`.
  8. Wrap the entire background session body (preprocessing, chunking, SSML building, and synthesis loop) in `try/catch`: treat `OperationCanceledException` when `ct.IsCancellationRequested` as normal cancellation, and log any unexpected exception while aborting remaining chunks cleanly so no background task exception goes unobserved.
- **In-memory last-utterance audio cache (`PlaybackCoordinator` + `WinMmAudioPlayer`)**:
  - To avoid consuming Azure Speech character quota on accidental double-triggers or immediate replays of the same clipboard text, `PlaybackCoordinator` keeps at most one completed utterance in memory (keyed by the exact ordered list of chunk SSML strings, capped at `32 MB` total PCM WAV bytes, zero disk persistence, zero extra configuration).
  - On live synthesis completion (`ResultReason.SynthesizingAudioCompleted`), `AzureSpeechSynthesizerAdapter` returns the synthesized RIFF WAV `AudioData` alongside `SpeechSynthesisOutcome.Completed`.
  - Only when all chunks of an utterance complete while the session is still active (`Speaking` and not canceled) does `PlaybackCoordinator` update the cache: if every chunk passed `IAudioPlayer.CanPlayWav` and total audio stays within `32 MB`, the new entry replaces the cache; if the completed utterance is uncacheable (for example exceeding `32 MB`), the previous cache entry is evicted rather than keeping a stale older message.
  - Failed or interrupted utterances (including a stop racing the final chunk's completion) leave any previous valid cache entry intact, and committed configuration reloads (`Configure`) clear the cache.
  - On a cache hit, `PlaybackCoordinator` transitions `Idle -> Preparing -> Speaking -> Idle` as usual and plays each cached WAV locally via `WinMmAudioPlayer` (`winmm.dll` `waveOut*` with `CALLBACK_EVENT` and instant `waveOutReset` interruption via token cancellation without invoking `ISpeechEngine.StopAsync()`) with zero Azure requests and without clearing any latched `ActiveAlert`.
  - If local cached playback fails unexpectedly on chunk 0, `PlaybackCoordinator` invalidates the cache entry and falls back to live Azure synthesis; if a failure occurs on a later chunk (after earlier audio has already played), it invalidates the cache entry and aborts the session cleanly without restarting from live synthesis.
- **Alert ownership and recovery (`ActiveAlert`)**:
  - `PlaybackCoordinator` is the single authoritative owner of `ActiveAlert` (`SpeechAlertKind`), guarded by `_gate` and versioned by `_configGeneration` (incremented on every `Configure` call).
  - `ActiveAlert` is always updated before `FinishSessionAsync` transitions `_state` to `Idle` and raises `StateChanged(PlaybackState.Idle)`, so UI callbacks reading live state never observe stale or out-of-order alerts.
  - Empty or preprocessed-to-empty clipboards perform zero synthesis calls and leave `ActiveAlert` unchanged.
  - Committed configuration reloads reset `ActiveAlert` to `None` via `Configure`; invalid, failed, or aborted reloads preserve the existing latch.
- **Hotkey pressed while `Preparing` or `Speaking`**:
  1. Under `_gate`, transition state to `Stopping`, detach/cancel the session's `CancellationTokenSource`, and—only when the active session is using the live `ISpeechEngine` (rather than `Preparing` or cached local playback)—start or coalesce an in-flight `_stopTask` invoking `engine.StopAsync()`.
  2. Do not start a new utterance on this keypress.
- **Hotkey pressed while `Stopping`**:
  - Ignore the keypress until the session finishes transitioning back to `Idle`.
- **Returning to `Idle` cleanly**:
  - The session's `finally` block awaits any coalesced `_stopTask` (catching and logging exceptions from `StopAsync` so no task exception goes unobserved), clears `_activeCts` before disposing the `CancellationTokenSource`, and only then transitions `_state` back to `Idle` under `_gate` and raises `StateChanged(PlaybackState.Idle)`.
  - This guarantees that a subsequent utterance can never start while an earlier `SpeakSsmlAsync` or `StopSpeakingAsync` is still in flight.
- **Lifecycle suspension (`PauseAdmission` / `StopAndWaitAsync`)**:
  - Sets `_admissionPaused = true` under `_gate`, initiates the same coalesced stop if a session is active, and awaits `_activeSessionTask` (which itself drains `_stopTask`) up to the caller's timeout and optional shutdown `CancellationToken`.
  - Returns `true` only when `_activeSessionTask` has actually completed; returns `false` on timeout or cancellation so callers know an engine call may still be in flight.

### 3.6 Azure Speech Engine (`AzureSpeechEngine`)

- Wraps `Microsoft.CognitiveServices.Speech.SpeechSynthesizer` with `SpeechConfig.FromSubscription(resource.Key, resource.Region)`, `AudioConfig.FromDefaultSpeakerOutput()`, and `Connection.FromSpeechSynthesizer(synthesizer)`.
- **Random candidate-pool routing and dual-slot connection management**:
  - `AzureSpeechConfig.Resources` supplies one or more candidate resources (`name`, `key`, and resolved `region`), loaded into an active candidate pool on startup and refilled on every committed configuration reload.
  - All candidate `SpeechConfig` objects are validated eagerly in the constructor so reload fails cleanly before mutating live state.
  - `AzureSpeechEngine` maintains at most two live `ResourceSlot` connections at any time: the `current` utterance's resource and a pre-selected random `next` resource for the following utterance (only one connection when both refer to the same resource or before the first utterance, and zero connections when the candidate pool is empty).
  - At the start of each live utterance (`ISpeechEngine.BeginUtterance()`, invoked once per live synthesis session by `PlaybackCoordinator` and skipped on cached replays), `next` is promoted to `current`, a new random `next` is chosen from the remaining candidate pool, any slot outside `{current, next}` is detached and disposed, existing warm slots in `{current, next}` are reused without switching, and a distinct `next` slot starts pre-connecting in parallel while `current` speaks.
  - All chunks of the same utterance reuse the same `current` resource unless it becomes unavailable mid-utterance.
  - When `current` returns a non-transient alert outcome (`QuotaExceeded`, `QuotaOrAccessDenied`, `AuthenticationError`, or `RateOrQuotaLimited`), `AzureSpeechEngine` removes that resource from the candidate pool, drains and disposes its slot, promotes the pre-warmed `next` resource (or picks a remaining candidate if `next` was the removed resource), chooses a new random `next`, logs the removal and remaining count (never logging keys), and retries the chunk immediately within the same `SpeakSsmlAsync` call.
  - Transient errors (`Failed`, such as timeouts or connection drops) dispose the faulted adapter without removing the resource from the candidate pool or failing over.
  - When the last remaining candidate resource is removed and the pool becomes empty (`AvailableResourceCount == 0`), all slots are disposed, background pre-connect/reconnect stops, `SpeakSsmlAsync` returns the final alert outcome to latch the red tray icon (`Narrator (0/<total>) - <reason>`), and subsequent hotkey presses become silent no-ops in `PlaybackCoordinator` until restart or **Reload configuration** refills the pool.
  - `TotalResourceCount` and `AvailableResourceCount` expose live pool counts so the idle tray tooltip always displays `Narrator (<available>/<total>)`.
- **Background automatic pre-connection**:
  - `ISpeechEngine.Preconnect()` enables background pre-connection and initiates an asynchronous WebSocket handshake via `Connection.Open(forContinuousRecognition: true)` on a background thread for the active desired slot(s) (`{current, next}`) without blocking UI startup or configuration reload.
  - `NarratorApplicationContext` calls `Preconnect()` only after initial startup succeeds or after a configuration reload commits the replacement engine, never inside the engine constructor or on an aborted reload.
  - Because `StopSpeakingAsync()` tears down the underlying Azure Speech WebSocket (even when racing a `SynthesizingAudioCompleted` result), `AzureSpeechEngine` automatically schedules a background re-warm on the speaking slot once cleanup drains whenever an SDK stop was dispatched or a mid-speak disconnect left that socket closed and the candidate pool is non-empty.
  - When a previously connected idle WebSocket fires `Connection.Disconnected` outside an active synthesis call on that slot, or when a background open attempt throws or times out silently without firing `Connected`/`Disconnected`, `AzureSpeechEngine` runs a per-slot watchdog and schedules bounded exponential-backoff retries capped by consecutive-failure and idle-reconnect limits so offline or invalid-credential states never loop indefinitely.
  - Background `OpenConnection()` and foreground `SpeakSsmlAsync()` admission on each `ResourceSlot` are serialized under a per-slot start lock (`slot.SdkStartLock`) ordered ahead of `_sync`, so background warming on `next` never blocks foreground synthesis on `current`, and superseded background opens never collide with foreground synthesis or adapter disposal.
  - Because calling `SpeechSynthesizer.SpeakSsmlAsync` while `Connection.Open(true)` is still handshaking causes the Speech SDK to discard and restart the connection from scratch, `SpeakSsmlAsync` joins an in-flight pre-connect handshake (bounded by a 5-second join timeout and immediately cancellable by the caller's token or `StopAsync()`) before invoking the SDK.
  - `AzureSpeechSynthesizerAdapter` serializes `OpenConnection()` against `Dispose()` and unsubscribes connection events before disposing `Connection`, `SpeechSynthesizer`, and `AudioConfig`.
- **Serialized start-versus-stop ordering**:
  - Uses a lightweight lock (`_sync`) guarding the candidate pool (`_candidateResourceIndices`), active `ResourceSlot` map (`_slots`), `_disposed`, `_activeGeneration`, `_speakStarted`, `_stopRequested`, `_activeSpeakSlot`, `_activeSpeakAdapter`, `_inFlightStopTask`, and per-slot `NeedsReset`, without ever holding `_sync` across `await`.
  - When `SpeakSsmlAsync(string ssml, CancellationToken ct)` enters:
    1. Under `_sync`, verifies `!_disposed` and `!ct.IsCancellationRequested`, returns the last exhaustion outcome immediately if the candidate pool is empty, ensures `_currentResourceIndex` is selected (promoting `next` if `BeginUtterance()` was not already called), replaces the slot if `slot.NeedsReset` is `true`, increments `_activeGeneration`, and sets `_speakStarted = false` and `_stopRequested = false`.
    2. Registers `using var registration = ct.Register(() => RequestStop(generation))`.
    3. Re-acquires `slot.SdkStartLock` then `_sync` and atomically checks `ct.IsCancellationRequested || _stopRequested || _speakCallStopRequested || slot.IsDetached || _disposed`: if cancelled, returns `SpeechSynthesisOutcome.CanceledByUser` without invoking the SDK; otherwise initiates `speakTask = synthesizer.SpeakSsmlAsync(ssml)`, records `_activeSpeakAdapter`, and sets `_speakStarted = true` before releasing `_sync`.
    4. Because `RequestStop(generation)` acquires `_sync`, sets `_stopRequested = true` and `_speakCallStopRequested = true`, and invokes `_activeSpeakAdapter.StopSpeakingAsync()` (coalesced into `_inFlightStopTask` for that generation) **only** when `_speakStarted` is `true`, a stop can never run before `SpeakSsmlAsync` is started, can never miss an already-started synthesis call, and never disrupts a parallel background pre-connect on the `next` slot.
    5. Awaits `speakTask` with `using var result = await speakTask.ConfigureAwait(false)` so every `SpeechSynthesisResult` is deterministically disposed, and `using` on `CancellationTokenRegistration` unregisters the callback before returning.
    6. Before returning from `SpeakSsmlAsync` (or before retrying another candidate on failover), `DrainStopAndCleanupAsync` awaits any `_inFlightStopTask` created for that generation (observing and logging any stop exception), resets `_speakStarted = false` and `slot.IsInSpeakCall = false`, and disposes any faulted or removed slot before any replacement pre-connect opens.
  - **Result and exception handling**:
    - `ResultReason.SynthesizingAudioCompleted` -> returns `SpeechSynthesisOutcome.Completed` along with captured WAV audio bytes for the last-utterance cache.
    - `ResultReason.Canceled`:
      - If `ct.IsCancellationRequested` or `_stopRequested` -> returns `SpeechSynthesisOutcome.CanceledByUser`.
      - Otherwise passes structured `CancellationReason`, `CancellationErrorCode`, and `ErrorDetails` across `ISpeechSynthesizerAdapter`, logs the summary, marks `slot.NeedsReset = true`, and classifies `CancellationReason.Error` deterministically:
        1. `CancellationErrorCode.Forbidden` or explicit non-concurrency quota phrases (`"out of call volume quota"`, `"ran out of quota"`, `"quota exceeded"` excluding `"concurrent"`) -> `SpeechSynthesisOutcome.QuotaExceeded`.
        2. `CancellationErrorCode.AuthenticationFailure` with `"(403)"` -> `SpeechSynthesisOutcome.QuotaOrAccessDenied`; otherwise -> `SpeechSynthesisOutcome.AuthenticationError`.
        3. `CancellationErrorCode.TooManyRequests` -> `SpeechSynthesisOutcome.RateOrQuotaLimited`.
        4. All other cancellation errors (such as `ServiceTimeout`, `ServiceUnavailable`, `ServiceError`, or `BadRequest`/`ConnectionFailure` without explicit quota phrases) -> `SpeechSynthesisOutcome.Failed`.
      - When a non-transient alert outcome (`QuotaExceeded`, `QuotaOrAccessDenied`, `AuthenticationError`, `RateOrQuotaLimited`) occurs while the call has not been canceled, `AzureSpeechEngine` removes that resource from the candidate pool and detaches its slot; once `DrainStopAndCleanupAsync` disposes that failed slot, if candidates remain, it retries immediately on the promoted `next` (or remaining candidate) and schedules background pre-connect for the new `next`, and when the pool becomes empty (`0/<total>`), all slots are disposed and background reconnects stop until reload or restart.
    - Unexpected exceptions thrown by SDK creation or `SpeakSsmlAsync` are caught, logged, mark `slot.NeedsReset = true`, and return `SpeechSynthesisOutcome.Failed` (unless `ct.IsCancellationRequested`, in which case `CanceledByUser` is returned).
  - **Faulted and evicted slot cleanup**:
    - Once `SpeakSsmlAsync` finishes draining any `_inFlightStopTask`, if `slot.NeedsReset` or `slot.IsDetached` is `true`, `DrainStopAndCleanupAsync` removes and disposes the faulted slot immediately rather than leaking it until the next utterance.
    - When `BeginUtterance()` evicts a slot whose `OpenConnection()` is still executing, disposal is tracked in `_pendingSlotDisposals` and completed asynchronously once `slot.SdkStartLock` releases so utterance start is never delayed, while replacement background pre-connects wait for pending disposals to finish so live adapters never exceed two.
  - **Separated stop and disposal**:
    - `StopAsync()` triggers `RequestStop` for the active generation (if `_speakStarted` is `true`) and awaits `_inFlightStopTask` so callers can drain stopping asynchronously.
    - `Dispose()` never initiates a new fire-and-forget `StopSpeakingAsync()`; it marks `_disposed = true`, detaches all active slots, cancels `_disposeCts`, waits for each slot's `SdkStartLock` and any tracked pending slot disposals, and disposes every adapter cleanly.
    - Callers (`NarratorApplicationContext`) must only invoke `Dispose()` after `PlaybackCoordinator.StopAndWaitAsync` returns `true`; on an exit timeout where drainage did not finish, disposal is intentionally skipped so process exit cannot trigger native use-after-free crashes.

## 4. Configuration Schema and Validation

### 4.1 File Location and Credential Safety

- Runtime configuration path: `Path.Combine(AppContext.BaseDirectory, "config.json")`.
- Template file: `src/Narrator.App/config.example.json` (copied to the build output directory with placeholder key `YOUR_AZURE_SPEECH_KEY`).
- `.gitignore` excludes `config.json`, `narrator.log*`, `bin/`, `obj/`, `dist/`, and `release/` so credentials, local logs, and local build/package outputs are never committed.

### 4.2 Example Configuration (`config.example.json`)

```json
{
  "azureSpeech": {
    "region": "southeastasia",
    "voiceName": "zh-CN-Xiaochen:DragonHDFlashLatestNeural",
    "resources": [
      {
        "name": "SoutheastAsia",
        "key": "YOUR_AZURE_SPEECH_KEY"
      },
      {
        "name": "EastAsia",
        "key": "YOUR_AZURE_SPEECH_KEY",
        "region": "eastasia"
      }
    ]
  },
  "hotkey": "F13",
  "hotkeyRehookWindowClasses": [
    "TscShellContainerClass"
  ],
  "ssml": {
    "lang": "zh-CN",
    "rate": "1.0",
    "pitch": "default",
    "cjkLatinBreakMs": 0,
    "maxUtteranceDurationSeconds": 30,
    "maxChunkLength": 5000
  },
  "textProcessing": {
    "groups": [
      {
        "name": "Fine tuning",
        "description": "Fine-tuned spoken text adjustments applied before Markdown cleanup.",
        "enabled": true,
        "rules": [
          {
            "name": "Strip generic angle brackets with space",
            "pattern": "(?<!\\\\)(?<=\\w)<([^\\s<>`\\\\]+)>",
            "replacement": " $1",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip angle brackets",
            "pattern": "(?<!\\\\)<([^\\s<>`\\\\]+)>",
            "replacement": "$1",
            "isRegex": true,
            "enabled": true
          }
        ]
      },
      {
        "name": "Markdown structure",
        "description": "Strip block-level Markdown syntax markers that carry no spoken value.",
        "enabled": true,
        "rules": [
          {
            "name": "Strip Markdown blockquote markers",
            "pattern": "(?m)^[ \\t]{0,3}(?:>+[ \\t]+)+|(?m)^[ \\t]{0,3}>+[ \\t]*$",
            "replacement": "",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip Markdown table separator rows",
            "pattern": "(?m)^[ \\t]*(?:\\|[ \\t]*:?-{3,}:?[ \\t]*(?:\\|[ \\t]*:?-{3,}:?[ \\t]*)*\\|?|:?-{3,}:?[ \\t]*(?:\\|[ \\t]*:?-{3,}:?[ \\t]*)+)[ \\t]*$",
            "replacement": "",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip Markdown table border pipes",
            "pattern": "(?m)^[ \\t]*\\|(?>[ \\t]+)([^\\n]*\\S)(?>[ \\t]+)\\|[ \\t]*$",
            "replacement": "\n$1\n",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip Markdown horizontal rules",
            "pattern": "(?m)^[ \\t]*([-*_])(?:[ \\t]*\\1){2,}[ \\t]*$",
            "replacement": "",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip Markdown task list markers",
            "pattern": "(?m)^[ \\t]*[-*+][ \\t]+\\[[ xX]\\][ \\t]+",
            "replacement": "\n",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Separate Markdown list items and strip bullets",
            "pattern": "(?m)^[ \\t]*(?:[-*+][ \\t]+|(?=[0-9]{1,9}[.)][ \\t]+))",
            "replacement": "\n",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip Markdown heading markers",
            "pattern": "(?m)^[ \\t]{0,3}#{1,6}[ \\t]+(.*)$",
            "replacement": "\n$1\n",
            "isRegex": true,
            "enabled": true
          }
        ]
      },
      {
        "name": "Markdown inline",
        "description": "Keep readable link, image, inline code, and emphasis text without Markdown delimiters.",
        "enabled": true,
        "rules": [
          {
            "name": "Markdown images to alt text",
            "pattern": "(?<!\\\\)!\\[([^\\]]*)\\]\\((?:[^()\\s]|\\([^()\\s]*\\))*\\)",
            "replacement": "$1",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Markdown inline links to text",
            "pattern": "(?<!\\\\)\\[([^\\]]+)\\]\\((?:[^()\\s]|\\([^()\\s]*\\))*\\)",
            "replacement": "$1",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip inline code backticks",
            "pattern": "(?<!\\\\)`([^`\\n]+)`",
            "replacement": "$1",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip Markdown bold-italic asterisks",
            "pattern": "(?<![*\\\\])\\*\\*\\*(?=\\S)([^\\n*]+?)(?<=\\S)(?<!\\\\)\\*\\*\\*(?!\\*)",
            "replacement": "$1",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip Markdown bold markers",
            "pattern": "(?<![*\\\\])\\*\\*(?=\\S)([^\\n]+?)(?<=\\S)(?<!\\\\)\\*\\*(?!\\*)|(?<![\\w_\\\\])__(?=\\S)([^\\n]+?)(?<=\\S)(?<!\\\\)__(?![\\w_])",
            "replacement": "$1$2",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip Markdown strikethrough markers",
            "pattern": "(?<!\\\\)~~(?=\\S)([^\\n]+?)(?<=\\S)(?<!\\\\)~~",
            "replacement": "$1",
            "isRegex": true,
            "enabled": true
          },
          {
            "name": "Strip Markdown italic markers",
            "pattern": "(?<![*\\\\])\\*(?=\\S)([^\\n*]+?)(?<=\\S)(?<!\\\\)\\*(?!\\*)|(?<![\\w_\\\\])_(?=\\S)([^\\n_]+?)(?<=\\S)(?<!\\\\)_(?![\\w_])",
            "replacement": "$1$2",
            "isRegex": true,
            "enabled": true
          }
        ]
      }
    ]
  }
}
```

#### Supported Default Markdown Subset

- Fine-tuning angle-bracket rules strip whitespace-free angle brackets such as `<prosody>` -> `prosody` and generics such as `Task<string>` -> `Task string`, while preserving comparison expressions (`a < b && c > d`), attribute-bearing tags with spaces (`<prosody rate="1.0">`), and escaped brackets (`\<tag\>`).
- Structural markers with no spoken value—blockquote prefixes (`> `), table separator rows (`|---|---|`), outer table border pipes on space-padded GFM rows (`| ... |`), horizontal rules (`---`, `***`, `___`), task list checkboxes (`- [x] `), unordered list bullets (`- `, `* `, `+ `), and heading markers (`## `)—are stripped while preserving escaped pipes (`\| literal \|`), inline operators such as `a > b`, `>50%`, `|x| > |y|`, and CLI flags like `-v`.
- Heading and table row rules add a newline on both sides, while list rules add one before each item, preserving numbers and allowing wrapped lines within an item.
  Together with the original line endings these produce blank lines for pause normalization without affecting earlier rules.
- Inline links `[text](url)` and images `![alt](url)` support empty targets (`[text]()`) and one level of balanced parentheses in URLs (`[text](https://example.com/a_(b))`).
- Nested multi-level parentheses, reference-style links, and double-backslash edge cases are outside the default regex subset and are preserved rather than corrupted.
- Emphasis rules strip `***bold italic***`, `**bold**`, `__bold__`, `~~strikethrough~~`, `*italic*`, and `_italic_` while preserving word-internal underscores (such as `snake_case_name`) and single-backslash-escaped delimiters (such as `\*literal\*`).

### 4.3 Defaults and Validation Rules

Deserialization uses `System.Text.Json` with `PropertyNameCaseInsensitive = true`, `ReadCommentHandling = JsonCommentHandling.Skip`, and `AllowTrailingCommas = true`.

| Field | Required | Default | Validation |
|---|---|---|---|
| `azureSpeech.resources` | Yes | — | Non-empty array of candidate Azure Speech resources (selected randomly per utterance); each item requires non-empty `name`, non-empty `key` (rejected if `"YOUR_AZURE_SPEECH_KEY"`), and optional `region` (inherits `azureSpeech.region` when omitted; at least one must be provided and match `^[a-zA-Z0-9-]+$`). Unmapped keys directly under `azureSpeech` (such as legacy `key`) are rejected. |
| `azureSpeech.region` | Conditional | — | Optional default ASCII alphanumeric/hyphen Azure region identifier (`^[a-zA-Z0-9-]+$`); required unless every entry in `azureSpeech.resources` specifies its own `region`. |
| `azureSpeech.voiceName` | No | `"zh-CN-XiaoxiaoMultilingualNeural"` | Non-empty, max length 256, no whitespace, no XML-invalid control characters, and no unpaired UTF-16 surrogates (allows Azure voice names containing `:`, e.g., `en-US-Ava:DragonHDLatestNeural`; XML attribute serialization provides escaping). |
| `hotkey` | No | `"Ctrl+Shift+;"` | Must parse via `HotkeyParser`. |
| `hotkeyRehookWindowClasses` | No | `["TscShellContainerClass"]` | Optional array of Win32 window class names (case-insensitive, deduplicated, each non-empty and `<= 256` chars) whose foreground activation triggers a debounced in-place `WH_KEYBOARD_LL` re-hook to stay ahead of focus-hooking clients such as Windows App / Remote Desktop (`msrdc.exe`/`mstsc.exe`); set to `[]` to disable foreground re-hooking. |
| `ssml.lang` | No | First two `-`-separated tokens of `voiceName` (e.g., `zh-CN`), fallback `"zh-CN"` | Valid BCP-47-like language tag (`^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$`), max length 64. |
| `ssml.rate` | No | `"1.0"` | Azure-supported `<prosody rate>`: named (`default`, `x-slow`, `slow`, `medium`, `fast`, `x-fast`), relative percentage in `[-50%, +100%]` (per Azure's contract, `+` is optional so `"50%"` means `+50%` / 1.5x and `"100%"` means `+100%` / 2.0x), or positive decimal multiplier in `[0.5, 2.0]`. |
| `ssml.pitch` | No | `"default"` | Azure-supported `<prosody pitch>`: named (`default`, `x-low`, `low`, `medium`, `high`, `x-high`), relative percentage in `[-50%, +50%]`, or signed Hz/semitone offset (`^[+-]\d+(\.\d+)?(Hz\|st)$`). |
| `ssml.cjkLatinBreakMs` | No | `0` | Integer in `[0, 2000]`. |
| `ssml.maxUtteranceDurationSeconds` | No | `30` | Positive integer; applies to the estimated duration of the whole processed text. |
| `ssml.maxChunkLength` | No | `2000` | Integer in `[200, 10000]`. |
| `textProcessing.groups` | No | `[]` | Ordered array of rule groups (`name` required non-empty string, optional `description`, optional `enabled` defaulting to `true`, and required `rules` array, which may be empty `[]`); unmapped keys directly under `textProcessing` (such as legacy `rules`) are rejected; each enabled rule in an enabled group requires non-empty `pattern` (compiled with a 200 ms match timeout when `isRegex` is `true`); `replacement` defaults to `""`, `isRegex` to `false`, `ignoreCase` to `false`, `enabled` to `true`. |

In addition to per-field checks, `ConfigLoader` verifies that the empty SSML envelope produced for the configured `voiceName`, `lang`, `rate`, and `pitch` fits well within the 48,000-byte SSML chunk budget (specifically `<= 4,096` bytes).

## 5. Text Processing and SSML Pipeline

The pipeline strictly separates plain-text rules, Unicode/XML sanitization, SSML-budget-aware chunking, and XML element serialization so user rules can never break SSML well-formedness.

### Stage 1: Ordered Plain-Text Rules (`TextProcessingPipeline`)

1. Normalize line endings to `\n` (a Unicode paragraph separator becomes `\n\n`) and strip non-semantic invisible format characters (`U+00AD` soft hyphen, `U+200B` zero-width space, `U+2060` word joiner, and `U+FEFF` BOM) so they never incur Azure billing or break line-start rules.
2. Apply enabled rules flattened in declared order from enabled `textProcessing.groups`:
   - `isRegex == true`: run the precompiled `Regex` (`RegexOptions.CultureInvariant`, optional `RegexOptions.IgnoreCase`, 200 ms match timeout); if `RegexMatchTimeoutException` occurs, log the rule name/index and skip that rule.
   - `isRegex == false`: run `string.Replace` with `Ordinal` or `OrdinalIgnoreCase`.
3. Collapse runs of horizontal whitespace (`[ \t]+`) to a single space.

### Stage 2: Unicode/XML Sanitization, Clipboard Edge Cleanup, and Pause Normalization

1. Iterate the string by UTF-16 code units while validating surrogate pairs:
   - Preserve valid surrogate pairs (`char.IsHighSurrogate` followed by `char.IsLowSurrogate`) whose Unicode scalar value is valid in XML 1.0 (`<= 0x10FFFF`).
   - Drop unpaired high or low surrogates so `XDocument`/`XElement` serialization can never fail with an invalid surrogate exception.
   - Drop XML 1.0 illegal BMP characters (`< 0x20` except `\t`, `\n`, `\r`, plus `0xFFFE` and `0xFFFF`).
2. After `UnicodeSanitizer.SanitizeForXml10`, `TextProcessingPipeline` trims whitespace, box-drawing characters, and common bullets from the edges of the entire clipboard text and unwraps matching quotation marks around it.
   This happens before chunking, never at internal chunk boundaries, and does not modify the system clipboard.
   Separate quotations, punctuation that affects intonation, and meaningful symbols such as the signs in `-50%` and `C++` are preserved.
3. Return `null` if the result is empty or contains only whitespace, decorations, quotes, brackets, and common sentence punctuation, so `PlaybackCoordinator` skips synthesis entirely.
4. Trim each line and treat one or more blank or decoration-only lines as a single paragraph boundary.
   Keep existing punctuation, including punctuation inside closing quotes or brackets; otherwise add `。` at a Chinese boundary or `. ` between English paragraphs.
   A single line wrap adds no punctuation: join Chinese text directly and separate English words with one space.
   Keep a space after an ASCII sentence ending even before Chinese text so the chunker can still recognize the boundary.
   Normalize the whole text before computing chunk budgets and cache keys, without adding SSML breaks for layout.
   Actual pause lengths still depend on the voice and the time between synthesis requests.

### Stage 3: SSML-Budget-Aware Chunking (`TextChunker`) and SSML Generation (`SsmlBuilder`)

The whole-utterance limit uses the same rate-aware estimate as the per-chunk duration budget below, counting CJK/Latin pauses before generating SSML.
An estimate equal to the limit is allowed; actual playback is not cut off by a timer.

Azure AI Speech enforces a **64 KB WebSocket SSML payload limit** and a **10-minute audio duration limit** per synthesis request.
Chunking enforces three budgets per chunk to stay well below payload limits and heuristically limit per-chunk audio duration:

- **Character budget**: `ssml.maxChunkLength` (default `2000`, max `10000`).
- **Serialized SSML UTF-8 byte budget**: `48,000` bytes (strictly enforced ceiling below Azure's 64 KB frame limit, accounting for the SSML envelope, XML entity expansion, and `<break time="...ms"/>` elements).
- **Rate-aware estimated duration budget (heuristic)**: `360,000` ms (6 minutes) computed as `(estimatedBaseSpeechMs / effectiveRateMultiplier) + insertedBreakMs`, where `estimatedBaseSpeechMs` conservatively allocates 300 ms per CJK character and 100 ms per other non-whitespace character, and `effectiveRateMultiplier` maps named/percentage/decimal `ssml.rate` values (`x-slow = 0.5`, `slow = 0.75`, `medium/default = 1.0`, `fast = 1.25`, `x-fast = 1.5`).
  Because real voice pacing varies by language and prosody, this duration budget is a conservative heuristic rather than an absolute guarantee; if Azure still cancels a chunk for service duration limits, `AzureSpeechEngine` logs the cancellation details and `PlaybackCoordinator` terminates the session cleanly.

Splitting algorithm:

1. Start with a candidate window up to `maxChunkLength` characters.
2. Select a preferred split boundary searching backward from the window end (preferring boundaries in the upper half of the window when available):
   - Paragraph break (`\n\n`)
   - Single newline (`\n`)
   - Sentence-ending punctuation (ASCII `.`, `!`, `?` and CJK full-width `U+3002`, `U+FF01`, `U+FF1F`), including trailing closing quotes and brackets that fit in the window and requiring whitespace or end after ASCII sentence endings
   - Whitespace boundary
   - Hard boundary (never splitting between a valid UTF-16 surrogate pair)
3. Build SSML for the candidate chunk and check its UTF-8 byte count and estimated duration; if either budget is exceeded, shrink the candidate window using binary search and the same boundary preference until within budget.
4. If even a single Unicode scalar value exceeds the SSML byte budget (for example, due to an invalidly constructed caller config bypassing `ConfigLoader`), throw `InvalidOperationException` immediately rather than looping infinitely.

`SsmlBuilder` constructs the W3C SSML 1.0 document using `System.Xml.Linq.XElement` and `XText`:

```xml
<speak version="1.0" xmlns="http://www.w3.org/2001/10/synthesis" xml:lang="zh-CN">
  <voice name="zh-CN-XiaoxiaoMultilingualNeural">
    <prosody rate="+10%">Hello<break time="80ms" />&#x4E16;&#x754C;</prosody>
  </voice>
</speak>
```

*(Note: at runtime `XElement` emits actual UTF-8 CJK characters; numeric character references are shown in this English design document only for readability.)*

- **CJK/Latin boundary breaks**: when `cjkLatinBreakMs > 0`, insert `<break time="{ms}ms"/>` between CJK Unified Ideographs (`U+4E00`–`U+9FFF`, `U+3400`–`U+4DBF`, or CJK Extension B+ surrogate pairs in `U+20000`–`U+2FA1F`) and ASCII alphanumeric characters (`[A-Za-z0-9]`) in both directions, whether directly adjacent or separated only by horizontal spaces/tabs.
- Because breaks are emitted as `XElement` nodes between `XText` nodes, XML escaping (`&`, `<`, `>`, quotes) is always exact and `<break>` elements can never corrupt XML entities.
- `<prosody>` is omitted when both `rate` (normalized Azure default equivalents `"default"`, `"1"`, `"1.0"`, `"0%"`, `"+0%"`, `"-0%"`) and `pitch` (normalized equivalents `"default"`, `"0%"`, `"+0%"`, `"-0%"`, `"+0Hz"`, `"-0Hz"`, `"+0st"`, `"-0st"`) are default; otherwise only non-default attributes are emitted.

## 6. Error Handling and Diagnostics

- Normal operation produces no modal dialogs or toast/balloon popups.
- `FileAppLogger` writes timestamped UTF-8 lines (`[yyyy-MM-dd HH:mm:ss.fff] [LEVEL] message`) to `narrator.log` in `AppContext.BaseDirectory`, rotates to `narrator.log.1` when size exceeds 1 MB, synchronizes writes with a lock, swallows file I/O exceptions, and never logs any `azureSpeech.resources[].key`.
- Failure handling summary:
  - Missing or invalid `config.json` at startup -> stay running in tray with `Narrator - Config error` tooltip and logged validation details.
  - Invalid `config.json` on reload -> keep previous valid config active, log errors.
  - Startup or reload Azure Speech resource health check failure -> stop at the first unavailable resource, turn the tray icon red, log the reason, display a modal error dialog identifying the failed resource, and exit cleanly after confirmation.
  - Reload stop timeout or replacement engine construction failure -> abort reload, keep existing engine and hotkey consistent, resume admission, log warning/error.
  - Hotkey registration failure -> log Win32 error code and chord string, restore previous hotkey on reload when possible, show `Narrator - Hotkey error` tooltip if no hotkey is registered.
  - Azure synthesis error or thrown exception -> log `CancellationReason`/`ErrorCode`/`ErrorDetails` or exception details and dispose the faulted synthesizer once drained; on a non-transient alert, remove the failed resource from the candidate pool and retry immediately with a remaining candidate when available, otherwise abort remaining chunks for the current session (latching the red tray alert when the candidate pool empties, after which hotkey presses are silent no-ops until reload or restart) and return to `Idle`.
  - Regex timeout -> log rule name/index and skip the timed-out rule without freezing the UI thread.
  - Unhandled or unexpected runtime exceptions (such as a missing shared runtime assembly after an in-place .NET upgrade, clipboard reader exceptions outside `ExternalException`, or unhandled playback/hotkey/UI exceptions) -> log full details, immediately latch the red tray icon with tooltip `Narrator - Restart (<ExceptionTypeName>)`, block playback and configuration reload, unregister the hotkey, and display the full exception details with **Restart** and **Exit** options when the user left-clicks the tray icon.

## 7. Testing and Verification Plan

### Unit Tests (`Narrator.Core.Tests`)

1. **`ConfigLoaderTests`**:
   - Full valid config, `config.example.json` (with test key substituted), minimal config defaults, JSON comments and trailing commas.
   - Azure voice names with colons (e.g., `en-US-Ava:DragonHDLatestNeural`) and rejection of XML-invalid characters or overly long voice names.
   - Validation of Azure `rate` semantics: accepts `"-50%"`, `"0%"`, `"50%"`, `"+100%"`, `"0.5"`, `"2.0"`; rejects `"-51%"`, `"101%"`, `"+150%"`, `"0.4"`, `"2.1"`.
   - Validation failures: missing/placeholder key, invalid region, invalid hotkey, invalid regex, invalid `pitch`, out-of-range `cjkLatinBreakMs`/`maxChunkLength`, and non-positive `maxUtteranceDurationSeconds`.
2. **`HotkeyParserTests`**:
   - Default `Ctrl+Shift+;`, modifier aliases, case insensitivity, OEM punctuation including literal `+`, function keys, alphanumeric keys, and standalone non-typing function/utility keys (`F1`–`F24`, `Pause`, `ScrollLock`/`Scroll`).
   - Rejections: empty string, modifierless typing/navigation keys (such as `A`, `;`, `Space`, `Enter`), duplicate modifier, unknown key, multiple keys.
3. **`TextProcessingPipelineTests`**:
   - Ordered regex and literal rules, `ignoreCase`, `enabled: false`, regex timeout recovery.
   - Default Markdown and fine-tuning rules: angle-bracket cleanup (`<prosody>`, `Task<string>`, preserving comparisons and escaped `\<tag\>`), structural markers (blockquotes, table separators and border pipes, horizontal rules, task/unordered list bullets, headings), inline links including balanced parentheses `[x](https://example.com/a_(b))` and empty targets `[x]()`, images, inline code, `***bold italic***`, `**bold**`, `__bold__`, `~~strikethrough~~`, `*italic*`, `_italic_`, and preservation of `snake_case_name` and escaped `\*literal\*`.
   - Whole-text edge cleanup, paragraph and Markdown boundary normalization, soft line wraps, and preservation of meaningful punctuation and symbols.
4. **`UnicodeSanitizerTests`**:
   - Strips XML 1.0 illegal control characters (`\u0001`, `\u0000`, `\uFFFE`) and unpaired high/low surrogates while preserving valid surrogate pairs (emoji, CJK Extension B) and `\t`/`\n`/`\r`.
   - Control-only input (`"\u0001\u0002"`) sanitizes to empty and triggers silent no-op.
5. **`TextChunkerTests`**:
   - Boundary priority (paragraph -> newline -> sentence including CJK `U+3002`/`U+FF01`/`U+FF1F` -> whitespace -> hard split) and surrogate-pair safety.
   - Enforces the 48 KB serialized SSML UTF-8 byte budget on dense CJK/Latin alternating input (using `\u4E2D` escapes) with breaks enabled.
   - Enforces the rate-aware estimated duration budget at `0.5` speed and high `cjkLatinBreakMs`, and throws `InvalidOperationException` if even a single scalar exceeds the byte budget.
6. **`SsmlBuilderTests`**:
   - Strict XML well-formedness via `XDocument.Parse`, XML escaping (`<`, `>`, `&`, quotes), voice names containing `:`.
   - `<prosody>` emitted with only non-default `rate`/`pitch` (including emitting `rate="100%"` as non-default 2.0x speed) and omitted for true default equivalents (`"1.0"`, `"1"`, `"0%"`, `"+0%"`, `"-0%"`, `"default"`).
   - CJK/Latin `<break time="...ms"/>` insertion in both directions (adjacent and space-separated, using `\u4E2D\u6587` escapes), disabled when `0`, safe with XML entities (`\u4E2D\u6587&English`).
7. **`PlaybackCoordinatorTests`**:
   - Empty, whitespace, control-only (`\u0001`), decoration-only, sentence-punctuation-only, and emptied-after-rules clipboard inputs -> zero synthesis calls.
   - Whole-utterance duration at and above the limit, including multi-chunk input, text rules, speech rate, and CJK/Latin pauses.
   - Outer decorations do not change chunk budgets or cache matches; decorations inside the text survive even at a chunk boundary.
   - Valid text -> transitions `Idle -> Preparing -> Speaking -> Idle` and dispatches expected SSML.
   - Hotkey during `Preparing` (cancellation before SDK invocation) -> never calls `SpeakSsmlAsync`, returns cleanly to `Idle`.
   - Deterministic start-versus-stop interleaving test verifying cancellation right before SDK start cannot leave a running synthesis behind.
   - Hotkey during `Speaking` -> cancels token, calls `StopAsync()`, stays in `Stopping` until both synthesis and stop finish, then transitions to `Idle` without starting a new utterance.
   - Hotkey during `Stopping` -> ignored.
   - Engine `Failed` outcome or thrown exception on chunk 1 -> terminates chunk loop immediately without calling chunk 2, returns to `Idle`.
   - `StopAndWaitAsync` returns `true` after draining stop + session, and returns `false` on timeout or shutdown cancellation.

### Build, Windows Integration, and Manual Verification

- `dotnet build Narrator.sln` succeeds with zero warnings and zero errors.
- `dotnet test Narrator.sln` passes all unit tests and automated Windows integration tests:
  - `KeyboardHookChordMatcher` and `GlobalHotkeyHook` exact modifier matching, key-repeat deduplication, pass-through preservation, Win32 `WH_KEYBOARD_LL` install/re-install/uninstall lifecycle, and UI STA thread marshaling on Windows.
  - `TrayIconFactory` icon generation (blue idle, green speaking, yellow checking, red error) and clean disposal without handle leaks.
  - `AzureResourceHealthChecker` sequential empty-`<voice>` SSML probing, deterministic fail-fast stop on `401`/`403`/`429`/`400`, transient backoff retries on `408`/`5xx`/network/timeout, and cancellation propagation.
  - `NarratorApplicationContext` yellow checking icon, hotkey/reload/preconnect blocking during health check, red icon + fatal error dialog + clean exit on startup or reload failure, and clean cancellation on **Exit**.
  - `AzureSpeechEngine` cancellation-before-start, disposal safety, and invalid-credentials/failure cleanup (without requiring live subscription secrets).
- Manual end-to-end verification checklist (when running with a valid `config.json` and Windows audio output):
  - Tray-only startup with no main window and single-instance exit on second launch.
  - Pressing hotkey with empty clipboard, whitespace clipboard, image clipboard, and clipboard text emptied by the configured rules (for example, `---` or `| --- | --- |`) produces complete silence and no Azure call.
  - Pressing hotkey with mixed Markdown/English/CJK clipboard speaks cleanly and pressing hotkey mid-utterance interrupts audio immediately.
  - Editing `config.json` and clicking **Reload configuration** applies new voice/rate/rules/hotkey live; clicking **Exit** terminates cleanly without leaving a ghost tray icon.
- `git status` confirms `config.json`, `narrator.log*`, `bin/`, and `obj/` are ignored by `.gitignore`.
