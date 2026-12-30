# Narrator

Narrator is a lightweight, headless Windows system tray utility written in C# (.NET 10) that reads clipboard text aloud using Azure AI Speech neural voices.

## Features

- Runs silently in the Windows system tray with no main window, two menu actions (**Reload configuration** and **Exit**), and left-click on the tray icon to reload configuration (or open the full exception dialog with **Restart** and **Exit** options if an unexpected runtime exception locks the app into red fault state).
- Integrates directly with Azure AI Speech via `Microsoft.CognitiveServices.Speech` with configurable region, subscription key, and voice (default `zh-CN-XiaoxiaoMultilingualNeural`).
- Uses a single Windows global hotkey via an observe-only low-level keyboard hook (`WH_KEYBOARD_LL`, default `Ctrl+Shift+;`) that passes all keystrokes through unchanged and starts reading clipboard text when idle or stops playback immediately when speaking.
- Performs a silent no-op (no sound, no popup, no Azure request) when the clipboard is empty, whitespace-only, non-text, or empty after text processing.
- Applies ordered, configurable text and regex replacement rules (including Markdown cleanup and custom pronunciations) before generating XML-safe W3C SSML with optional speech rate, pitch, and CJK/Latin boundary breaks.
- Reads paragraphs, headings, and list items as adjacent sentences without adding extra pauses for layout.
  Ordinary line wraps join the surrounding text, keeping spaces between English words.
- Trims decorative borders, bullets, and matching outer quotes from the clipboard text before splitting it into requests, without changing the clipboard itself.
  Sentence punctuation is kept for intonation but skipped when there is nothing else to read.

## Prerequisites

- Windows 10/11 (x64)
- .NET 10 SDK (only required to build from source; published builds are self-contained)
- Microsoft Visual C++ Redistributable (x64), required by the native `Microsoft.CognitiveServices.Speech` SDK binaries
- An Azure AI Speech resource (subscription key and region)

## Setup and Running

1. Build or publish the solution (compressed single-file self-contained `win-x64` publish to `dist\`, enabled by default in `Narrator.App.csproj`):

```powershell
dotnet publish src\Narrator.App\Narrator.App.csproj -c Release -r win-x64 -o dist
```

2. Copy `src\Narrator.App\config.example.json` to `config.json` in the executable output directory (for example, `dist\config.json`).
3. Edit `config.json` and replace `YOUR_AZURE_SPEECH_KEY`, `region`, and any optional `hotkey`, `ssml`, or `textProcessing` settings.
4. Launch `Narrator.exe`.
5. Copy text to the clipboard and press `F13` (or your configured hotkey) to start speaking, then press it again at any time to stop immediately.
6. After editing `config.json`, left-click the tray icon (or right-click it and choose **Reload configuration**) to apply changes without restarting.

## Packaging

Create a portable single-file self-contained zip archive directly from an existing `dist\` directory without rebuilding:

```powershell
pwsh -File scripts\package-dist.ps1
```

The script reads the embedded runtime manifest in `dist\Narrator.exe` to package only `Narrator.exe` and its required external native files from `dist\` together with `src\Narrator.App\config.example.json` written as `config.json` inside `release\Narrator-win-x64.zip`.
Target machines do not require a separate .NET runtime installation, only Microsoft Visual C++ Redistributable (x64).

## Configuration Reference

- `azureSpeech.resources`: Required non-empty array of candidate Azure AI Speech resources (never committed because `config.json` is excluded via `.gitignore`).
  Each entry requires `name` and `key`, with an optional `region` overriding `azureSpeech.region`.
  On startup and **Reload configuration**, Narrator checks each configured resource in order with a zero-billable-character SSML probe while displaying a yellow tray icon (retrying transient network errors up to 3 attempts); if any resource is unavailable, checking stops at that resource, the tray icon turns red, and an error dialog exits Narrator on confirmation.
  During playback, Narrator selects a candidate resource at random for each utterance while maintaining at most two pre-connected sockets (the current resource and the pre-selected next resource), and always displays remaining availability in the idle tray tooltip (`Narrator (<available>/<total>)`).
  If a resource hits a non-transient error (quota, 403, 401, or 429), it is removed from the candidate pool and retried automatically; when the candidate pool becomes empty, the tray icon turns red and hotkey presses become silent no-ops until restart or **Reload configuration**.
- `azureSpeech.region`: Default Azure Speech region identifier (for example, `southeastasia`); optional if every entry in `azureSpeech.resources` specifies its own `region`.
- `azureSpeech.voiceName`: Optional neural voice name (defaults to `zh-CN-XiaoxiaoMultilingualNeural`).
- `hotkey`: Optional global hotkey chord (defaults to `Ctrl+Shift+;`; requires at least one modifier except for standalone `F1`–`F24`, `Pause`, or `ScrollLock`).
- `hotkeyRehookWindowClasses`: Optional array of Win32 window class names (defaults to `["TscShellContainerClass"]`) that automatically refresh `WH_KEYBOARD_LL` priority when focused so hotkeys continue working inside Remote Desktop / Windows App sessions; set to `[]` to disable.
- `ssml.lang`: Optional BCP-47 language tag (defaults to the locale prefix of `voiceName`).
- `ssml.rate`: Optional Azure `<prosody rate>` value: named (`default`, `x-slow`, `slow`, `medium`, `fast`, `x-fast`), relative percentage (`-50%` to `+100%`), or multiplier (`0.5` to `2.0`).
- `ssml.pitch`: Optional Azure `<prosody pitch>` value: named, relative percentage (`-50%` to `+50%`), or signed `Hz`/`st` offset.
- `ssml.cjkLatinBreakMs`: Optional pause duration in milliseconds (`0`–`2000`) inserted at CJK/Latin boundaries (`0` disables breaks).
- `ssml.maxUtteranceDurationSeconds`: Maximum estimated reading time for the entire processed text, in whole seconds (positive integer, default `30`).
  If the estimate exceeds this limit, Narrator reads only `Text too long` without sending the original text to Azure or changing the clipboard.
  The estimate accounts for speech rate and CJK/Latin pauses; it is not a playback timer.
- `ssml.maxChunkLength`: Optional maximum characters per synthesis chunk (`200`–`10000`, default `2000`).
- `textProcessing.groups`: Optional ordered array of rule groups (`name`, optional `description`, optional `enabled` defaulting to `true`, and `rules` array where each rule supports `name`, `pattern`, `replacement`, `isRegex`, `ignoreCase`, and `enabled`).
  When upgrading an older `config.json`, merge the `Markdown structure` rules from `config.example.json` to keep headings, list items, and table rows distinct from ordinary wrapped lines.

## Testing

Run all unit and Windows integration tests:

```powershell
dotnet test Narrator.sln
```

See [docs/design.md](docs/design.md) for the full architecture and design specification.
