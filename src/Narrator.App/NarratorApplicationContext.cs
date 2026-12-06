using Narrator.App.Audio;
using Narrator.App.Clipboard;
using Narrator.App.Hotkey;
using Narrator.App.Speech;
using Narrator.App.UI;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Narrator.Core.Hotkey;
using Narrator.Core.Playback;

namespace Narrator.App;

public sealed class NarratorApplicationContext : ApplicationContext
{
    private const int MaxNotifyIconTextLength = 63;
    private static readonly TimeSpan DefaultReloadStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultExitTotalTimeout = TimeSpan.FromSeconds(3);

    private readonly string _configPath;
    private readonly IAppLogger _logger;
    private readonly Func<AzureSpeechConfig, IAppLogger, ISpeechEngine> _engineFactory;
    private readonly TimeSpan _reloadStopTimeout;
    private readonly TimeSpan _exitTotalTimeout;
    private readonly SynchronizationContext _uiContext;
    private readonly IGlobalHotkey _hotkeyWindow;
    private readonly PlaybackCoordinator _coordinator;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly ToolStripMenuItem _reloadMenuItem;
    private readonly ToolStripMenuItem _exitMenuItem;
    private readonly Icon _trayIcon;
    private readonly Icon _speakingTrayIcon;
    private readonly Icon _errorTrayIcon;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();

    private AppConfig? _activeConfig;
    private ISpeechEngine? _activeEngine;
    private volatile bool _isExiting;
    private bool _disposed;

    public NarratorApplicationContext(string configPath, IAppLogger logger)
        : this(
            configPath,
            logger,
            new WinFormsClipboardReader(logger),
            new GlobalHotkeyWindow(),
            static (cfg, log) => new AzureSpeechEngine(cfg, log),
            DefaultReloadStopTimeout,
            DefaultExitTotalTimeout,
            showTrayIcon: true,
            audioPlayer: new WinMmAudioPlayer(logger))
    {
    }

    internal NarratorApplicationContext(
        string configPath,
        IAppLogger logger,
        IClipboardReader clipboardReader,
        IGlobalHotkey hotkeyWindow,
        Func<AzureSpeechConfig, IAppLogger, ISpeechEngine> engineFactory,
        TimeSpan reloadStopTimeout,
        TimeSpan exitTotalTimeout,
        bool showTrayIcon = false,
        Action? beforePrepareHook = null,
        IAudioPlayer? audioPlayer = null)
    {
        _configPath = configPath ?? throw new ArgumentNullException(nameof(configPath));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hotkeyWindow = hotkeyWindow ?? throw new ArgumentNullException(nameof(hotkeyWindow));
        _engineFactory = engineFactory ?? throw new ArgumentNullException(nameof(engineFactory));
        _reloadStopTimeout = reloadStopTimeout;
        _exitTotalTimeout = exitTotalTimeout;
        _uiContext = SynchronizationContext.Current
            ?? throw new InvalidOperationException("WindowsFormsSynchronizationContext must be installed before creating NarratorApplicationContext.");

        try
        {
            _trayIcon = TrayIconFactory.CreateDefaultIcon();
            _speakingTrayIcon = TrayIconFactory.CreateSpeakingIcon();
            _errorTrayIcon = TrayIconFactory.CreateErrorIcon();
            _reloadMenuItem = new ToolStripMenuItem("Reload configuration", null, OnReloadClicked);
            _exitMenuItem = new ToolStripMenuItem("Exit", null, OnExitClicked);

            _contextMenu = new ContextMenuStrip();
            _contextMenu.Items.Add(_reloadMenuItem);
            _contextMenu.Items.Add(_exitMenuItem);

            _notifyIcon = new NotifyIcon
            {
                Icon = _trayIcon,
                ContextMenuStrip = _contextMenu,
                Visible = showTrayIcon,
                Text = TruncateTooltip("Narrator"),
            };

            _hotkeyWindow.HotkeyPressed += OnHotkeyPressed;

            _coordinator = new PlaybackCoordinator(clipboardReader, _logger, audioPlayer, beforePrepareHook);
            _coordinator.StateChanged += OnPlaybackStateChanged;

            LoadInitialConfiguration();
            UpdateTrayStatusOnUiThread();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal string CurrentTooltip => _notifyIcon.Text;
    internal bool IsSpeakingIconActive => ReferenceEquals(_notifyIcon.Icon, _speakingTrayIcon);
    internal bool IsErrorIconActive => ReferenceEquals(_notifyIcon.Icon, _errorTrayIcon);
    internal AppConfig? ActiveConfig => _activeConfig;
    internal ISpeechEngine? ActiveEngine => _activeEngine;
    internal PlaybackState PlaybackState => _coordinator.State;
    internal SpeechAlertKind ActiveAlert => _coordinator.ActiveAlert;

    private void LoadInitialConfiguration()
    {
        ConfigLoadResult result = ConfigLoader.LoadFromFile(_configPath);
        if (!result.IsSuccess || result.Config is null)
        {
            LogConfigErrors("Initial configuration load failed", result.Errors);
            return;
        }

        ISpeechEngine engine;
        try
        {
            engine = _engineFactory(result.Config.AzureSpeech, _logger);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to initialize Azure Speech engine on startup.", ex);
            return;
        }

        _activeConfig = result.Config;
        _activeEngine = engine;
        _coordinator.Configure(_activeConfig, _activeEngine);
        _activeEngine.Preconnect();

        if (!_hotkeyWindow.Register(_activeConfig.Hotkey, out int win32Error))
        {
            _logger.Error(
                $"Failed to register global hotkey '{_activeConfig.Hotkey.DisplayText}' (Win32 error {win32Error}).");
        }
        else
        {
            _logger.Info(
                $"Narrator started. Voice='{_activeConfig.AzureSpeech.VoiceName}', Region='{_activeConfig.AzureSpeech.Region}', Hotkey='{_activeConfig.Hotkey.DisplayText}'.");
        }
    }

    private void OnHotkeyPressed(object? sender, EventArgs e)
    {
        try
        {
            if (_disposed || _isExiting)
            {
                return;
            }

            if (_activeConfig is null)
            {
                _logger.Warn("Hotkey pressed while no valid configuration is loaded.");
                return;
            }

            _coordinator.OnHotkeyPressed();
        }
        catch (Exception ex)
        {
            _logger.Error("Unhandled exception while handling hotkey.", ex);
        }
    }

    private void OnPlaybackStateChanged(PlaybackState _)
    {
        PostToUiThread(UpdateTrayStatusOnUiThread);
    }

    private async void OnReloadClicked(object? sender, EventArgs e)
    {
        try
        {
            await ReloadConfigurationAsync();
        }
        catch (Exception ex)
        {
            _logger.Error("Unhandled exception during configuration reload.", ex);
        }
    }

    internal async Task ReloadConfigurationAsync()
    {
        if (_disposed || _isExiting)
        {
            return;
        }

        if (!_lifecycleGate.Wait(0))
        {
            _logger.Info("Configuration reload ignored because another lifecycle transition is already in progress.");
            return;
        }

        bool admissionPaused = false;
        ISpeechEngine? replacementEngine = null;

        try
        {
            SetReloadMenuEnabledOnUiThread(false);

            ConfigLoadResult result = ConfigLoader.LoadFromFile(_configPath);
            if (!result.IsSuccess || result.Config is null)
            {
                LogConfigErrors("Configuration reload failed; keeping previous configuration", result.Errors);
                return;
            }

            AppConfig newConfig = result.Config;

            try
            {
                replacementEngine = _engineFactory(newConfig.AzureSpeech, _logger);
            }
            catch (Exception ex)
            {
                _logger.Error("Failed to initialize replacement Azure Speech engine; keeping previous configuration.", ex);
                return;
            }

            _coordinator.PauseAdmission();
            admissionPaused = true;

            bool drained = await _coordinator.StopAndWaitAsync(_reloadStopTimeout, _shutdownCts.Token);
            if (!drained)
            {
                _logger.Warn(
                    _isExiting
                        ? "Configuration reload aborted because Exit was requested."
                        : $"Configuration reload aborted because active playback did not stop within {_reloadStopTimeout.TotalSeconds:0.#}s.");
                return;
            }

            if (_isExiting || _disposed)
            {
                return;
            }

            // Update hotkey registration if missing or changed; restore previous binding on failure.
            HotkeyChord? previousChord = _hotkeyWindow.CurrentChord;
            bool wasRegistered = _hotkeyWindow.IsRegistered;
            bool needHotkeyUpdate = !wasRegistered
                || !previousChord.HasValue
                || previousChord.Value.Modifiers != newConfig.Hotkey.Modifiers
                || previousChord.Value.VirtualKey != newConfig.Hotkey.VirtualKey;

            if (needHotkeyUpdate)
            {
                if (!_hotkeyWindow.Register(newConfig.Hotkey, out int win32Error))
                {
                    _logger.Error(
                        $"Failed to register reloaded hotkey '{newConfig.Hotkey.DisplayText}' (Win32 error {win32Error}).");

                    if (wasRegistered && previousChord.HasValue)
                    {
                        if (_hotkeyWindow.Register(previousChord.Value, out int restoreError))
                        {
                            _logger.Warn($"Restored previous hotkey '{previousChord.Value.DisplayText}'.");
                        }
                        else
                        {
                            _logger.Error(
                                $"Failed to restore previous hotkey '{previousChord.Value.DisplayText}' (Win32 error {restoreError}).");
                        }
                    }
                }
            }

            ISpeechEngine? previousEngine = _activeEngine;
            _activeConfig = newConfig;
            _activeEngine = replacementEngine;
            replacementEngine = null; // Ownership transferred.

            _coordinator.Configure(_activeConfig, _activeEngine);
            _activeEngine.Preconnect();

            if (previousEngine is not null)
            {
                try
                {
                    previousEngine.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.Error("Failed to dispose previous Azure Speech engine after reload.", ex);
                }
            }

            _logger.Info(
                $"Configuration reloaded. Voice='{_activeConfig.AzureSpeech.VoiceName}', Region='{_activeConfig.AzureSpeech.Region}', Hotkey='{_activeConfig.Hotkey.DisplayText}'.");
        }
        finally
        {
            if (replacementEngine is not null)
            {
                try
                {
                    replacementEngine.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.Error("Failed to dispose unused replacement Azure Speech engine.", ex);
                }
            }

            if (admissionPaused && !_isExiting)
            {
                _coordinator.ResumeAdmission();
            }

            if (!_isExiting && !_disposed)
            {
                SetReloadMenuEnabledOnUiThread(true);
                UpdateTrayStatusOnUiThread();
            }

            _lifecycleGate.Release();
        }
    }

    private async void OnExitClicked(object? sender, EventArgs e)
    {
        try
        {
            await ExitApplicationAsync();
        }
        catch (Exception ex)
        {
            _logger.Error("Unhandled exception during application exit.", ex);
            ExitThread();
        }
    }

    internal async Task ExitApplicationAsync()
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        _shutdownCts.Cancel();

        _reloadMenuItem.Enabled = false;
        _exitMenuItem.Enabled = false;
        _hotkeyWindow.Unregister();
        _coordinator.PauseAdmission();

        DateTime deadlineUtc = DateTime.UtcNow + _exitTotalTimeout;
        bool gateAcquired = false;

        try
        {
            TimeSpan remainingForGate = deadlineUtc - DateTime.UtcNow;
            if (remainingForGate > TimeSpan.Zero)
            {
                gateAcquired = await _lifecycleGate.WaitAsync(remainingForGate);
            }

            if (gateAcquired)
            {
                TimeSpan remainingForStop = deadlineUtc - DateTime.UtcNow;
                bool drained = remainingForStop > TimeSpan.Zero
                    && await _coordinator.StopAndWaitAsync(remainingForStop);

                if (drained)
                {
                    _coordinator.Configure(null, null);
                    ISpeechEngine? engineToDispose = _activeEngine;
                    _activeEngine = null;

                    if (engineToDispose is not null)
                    {
                        try
                        {
                            engineToDispose.Dispose();
                        }
                        catch (Exception ex)
                        {
                            _logger.Error("Failed to dispose Azure Speech engine during exit.", ex);
                        }
                    }
                }
                else
                {
                    _logger.Warn("Active playback did not drain before exit timeout; skipping native engine disposal.");
                }
            }
            else
            {
                _logger.Warn("Lifecycle gate was not acquired before exit timeout; proceeding with UI teardown.");
            }
        }
        finally
        {
            if (gateAcquired)
            {
                _lifecycleGate.Release();
            }
        }

        CleanupUiAndExit();
    }

    private void CleanupUiAndExit()
    {
        if (!_disposed)
        {
            _disposed = true;
            _coordinator.StateChanged -= OnPlaybackStateChanged;
            _hotkeyWindow.HotkeyPressed -= OnHotkeyPressed;
            _hotkeyWindow.Dispose();

            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _contextMenu.Dispose();
            _trayIcon.Dispose();
            _speakingTrayIcon.Dispose();
            _errorTrayIcon.Dispose();
        }

        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _isExiting = true;
            _shutdownCts.Cancel();
            if (_coordinator is not null)
            {
                _coordinator.PauseAdmission();
                _coordinator.StateChanged -= OnPlaybackStateChanged;
            }

            if (_hotkeyWindow is not null)
            {
                _hotkeyWindow.HotkeyPressed -= OnHotkeyPressed;
                _hotkeyWindow.Dispose();
            }

            if (_notifyIcon is not null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
            }

            _contextMenu?.Dispose();
            _reloadMenuItem?.Dispose();
            _exitMenuItem?.Dispose();
            _trayIcon?.Dispose();
            _speakingTrayIcon?.Dispose();
            _errorTrayIcon?.Dispose();
            _disposed = true;
        }

        if (disposing)
        {
            _shutdownCts.Dispose();
            _lifecycleGate.Dispose();
        }

        base.Dispose(disposing);
    }

    private void PostToUiThread(Action action)
    {
        if (_disposed)
        {
            return;
        }

        _uiContext.Post(_ =>
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.Error("UI callback failed.", ex);
            }
        }, null);
    }

    private void SetReloadMenuEnabledOnUiThread(bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        _reloadMenuItem.Enabled = enabled;
    }

    private void UpdateTrayStatusOnUiThread()
    {
        if (_disposed)
        {
            return;
        }

        PlaybackState state = _coordinator.State;
        SpeechAlertKind alert = _coordinator.ActiveAlert;
        bool isSpeaking = state is PlaybackState.Preparing or PlaybackState.Speaking;

        Icon targetIcon;
        string statusText;

        if (_activeConfig is null)
        {
            targetIcon = _errorTrayIcon;
            statusText = "Narrator - Config error";
        }
        else if (!_hotkeyWindow.IsRegistered)
        {
            targetIcon = _errorTrayIcon;
            statusText = "Narrator - Hotkey error";
        }
        else if (isSpeaking)
        {
            targetIcon = _speakingTrayIcon;
            statusText = "Narrator - Speaking";
        }
        else if (alert != SpeechAlertKind.None)
        {
            targetIcon = _errorTrayIcon;
            statusText = alert switch
            {
                SpeechAlertKind.QuotaExceeded => "Narrator - Quota exceeded",
                SpeechAlertKind.QuotaOrAccessDenied => "Narrator - Quota or access error",
                SpeechAlertKind.AuthenticationError => "Narrator - Auth error",
                SpeechAlertKind.RateOrQuotaLimited => "Narrator - Rate or quota limit",
                _ => "Narrator",
            };
        }
        else
        {
            targetIcon = _trayIcon;
            statusText = "Narrator";
        }

        if (!ReferenceEquals(_notifyIcon.Icon, targetIcon))
        {
            _notifyIcon.Icon = targetIcon;
        }

        _notifyIcon.Text = TruncateTooltip(statusText);
    }

    private void LogConfigErrors(string prefix, IReadOnlyList<string> errors)
    {
        _logger.Error($"{prefix}: {string.Join(" | ", errors)}");
    }

    private static string TruncateTooltip(string text)
    {
        return text.Length <= MaxNotifyIconTextLength
            ? text
            : text[..MaxNotifyIconTextLength];
    }
}
