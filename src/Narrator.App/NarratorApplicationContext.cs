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
    private readonly IClipboardReader _clipboardReader;
    private readonly Func<AzureSpeechConfig, IAppLogger, ISpeechEngine> _engineFactory;
    private readonly IResourceHealthChecker _resourceHealthChecker;
    private readonly bool _ownsResourceHealthChecker;
    private readonly Action<string, string> _showErrorDialog;
    private readonly Func<AppFaultInfo, FaultDialogAction> _showFaultDialog;
    private readonly TimeSpan _reloadStopTimeout;
    private readonly TimeSpan _exitTotalTimeout;
    private readonly SynchronizationContext _uiContext;
    private readonly int _uiThreadId;
    private readonly IGlobalHotkey _hotkeyWindow;
    private readonly PlaybackCoordinator _coordinator;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly ToolStripMenuItem _reloadMenuItem;
    private readonly ToolStripMenuItem _exitMenuItem;
    private readonly Icon _trayIcon;
    private readonly Icon _speakingTrayIcon;
    private readonly Icon _checkingTrayIcon;
    private readonly Icon _errorTrayIcon;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();

    private AppConfig? _activeConfig;
    private ISpeechEngine? _activeEngine;
    private IReadOnlyList<string>? _registeredRehookWindowClasses;
    private AppFaultInfo? _faultInfo;
    private bool _isFaultDialogOpen;
    private bool _restartRequested;
    private bool _isCheckingResources;
    private string? _checkingResourceName;
    private ResourceHealthCheckResult? _healthCheckFailure;
    private bool _pendingFatalExit;
    private Task _startupTask = Task.CompletedTask;
    private volatile bool _isExiting;
    private bool _disposed;

    public NarratorApplicationContext(string configPath, IAppLogger logger)
        : this(
            configPath,
            logger,
            new WinFormsClipboardReader(logger),
            new GlobalHotkeyHook(logger),
            static (cfg, log) => new AzureSpeechEngine(cfg, log),
            DefaultReloadStopTimeout,
            DefaultExitTotalTimeout,
            showTrayIcon: true,
            beforePrepareHook: null,
            audioPlayer: new WinMmAudioPlayer(logger),
            resourceHealthChecker: new AzureResourceHealthChecker(logger),
            ownsResourceHealthChecker: true,
            showErrorDialog: ShowDefaultErrorDialog,
            showFaultDialog: FaultDialog.Show)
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
        IAudioPlayer? audioPlayer = null,
        IResourceHealthChecker? resourceHealthChecker = null,
        Action<string, string>? showErrorDialog = null,
        Func<AppFaultInfo, FaultDialogAction>? showFaultDialog = null)
        : this(
            configPath,
            logger,
            clipboardReader,
            hotkeyWindow,
            engineFactory,
            reloadStopTimeout,
            exitTotalTimeout,
            showTrayIcon,
            beforePrepareHook,
            audioPlayer,
            resourceHealthChecker ?? AlwaysHealthyResourceHealthChecker.Instance,
            ownsResourceHealthChecker: false,
            showErrorDialog ?? ShowDefaultErrorDialog,
            showFaultDialog ?? FaultDialog.Show)
    {
    }

    private NarratorApplicationContext(
        string configPath,
        IAppLogger logger,
        IClipboardReader clipboardReader,
        IGlobalHotkey hotkeyWindow,
        Func<AzureSpeechConfig, IAppLogger, ISpeechEngine> engineFactory,
        TimeSpan reloadStopTimeout,
        TimeSpan exitTotalTimeout,
        bool showTrayIcon,
        Action? beforePrepareHook,
        IAudioPlayer? audioPlayer,
        IResourceHealthChecker resourceHealthChecker,
        bool ownsResourceHealthChecker,
        Action<string, string> showErrorDialog,
        Func<AppFaultInfo, FaultDialogAction> showFaultDialog)
    {
        _configPath = configPath ?? throw new ArgumentNullException(nameof(configPath));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clipboardReader = clipboardReader ?? throw new ArgumentNullException(nameof(clipboardReader));
        _hotkeyWindow = hotkeyWindow ?? throw new ArgumentNullException(nameof(hotkeyWindow));
        _engineFactory = engineFactory ?? throw new ArgumentNullException(nameof(engineFactory));
        _resourceHealthChecker = resourceHealthChecker ?? throw new ArgumentNullException(nameof(resourceHealthChecker));
        _ownsResourceHealthChecker = ownsResourceHealthChecker;
        _showErrorDialog = showErrorDialog ?? throw new ArgumentNullException(nameof(showErrorDialog));
        _showFaultDialog = showFaultDialog ?? throw new ArgumentNullException(nameof(showFaultDialog));
        _reloadStopTimeout = reloadStopTimeout;
        _exitTotalTimeout = exitTotalTimeout;
        _uiContext = SynchronizationContext.Current
            ?? throw new InvalidOperationException("WindowsFormsSynchronizationContext must be installed before creating NarratorApplicationContext.");
        _uiThreadId = Environment.CurrentManagedThreadId;

        try
        {
            _trayIcon = TrayIconFactory.CreateDefaultIcon();
            _speakingTrayIcon = TrayIconFactory.CreateSpeakingIcon();
            _checkingTrayIcon = TrayIconFactory.CreateCheckingIcon();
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
            _notifyIcon.MouseClick += OnTrayIconMouseClick;

            _hotkeyWindow.HotkeyPressed += OnHotkeyPressed;
            SubscribeFaultSource(_clipboardReader);
            SubscribeFaultSource(_hotkeyWindow);

            _coordinator = new PlaybackCoordinator(_clipboardReader, _logger, audioPlayer, beforePrepareHook);
            _coordinator.StateChanged += OnPlaybackStateChanged;
            _coordinator.UnexpectedExceptionOccurred += OnComponentUnexpectedException;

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
    internal bool IsCheckingIconActive => ReferenceEquals(_notifyIcon.Icon, _checkingTrayIcon);
    internal bool IsErrorIconActive => ReferenceEquals(_notifyIcon.Icon, _errorTrayIcon);
    internal bool IsReloadMenuEnabled => _reloadMenuItem.Enabled;
    internal bool IsFaulted => Volatile.Read(ref _faultInfo) is not null;
    internal AppFaultInfo? FaultInfo => Volatile.Read(ref _faultInfo);
    internal bool RestartRequested => _restartRequested;
    internal AppConfig? ActiveConfig => _activeConfig;
    internal ISpeechEngine? ActiveEngine => _activeEngine;
    internal PlaybackState PlaybackState => _coordinator.State;
    internal SpeechAlertKind ActiveAlert => _coordinator.ActiveAlert;
    internal Task StartupTask => _startupTask;

    private void LoadInitialConfiguration()
    {
        ConfigLoadResult result = ConfigLoader.LoadFromFile(_configPath);
        if (!result.IsSuccess || result.Config is null)
        {
            LogConfigErrors("Initial configuration load failed", result.Errors);
            return;
        }

        ISpeechEngine candidateEngine;
        try
        {
            candidateEngine = _engineFactory(result.Config.AzureSpeech, _logger);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to initialize Azure Speech engine on startup.", ex);
            return;
        }

        _lifecycleGate.Wait();
        _coordinator.PauseAdmission();
        _isCheckingResources = true;
        _checkingResourceName = result.Config.AzureSpeech.Resources[0].Name;
        SetReloadMenuEnabledOnUiThread(false);
        UpdateTrayStatusOnUiThread();

        _startupTask = CompleteStartupHealthCheckAsync(result.Config, candidateEngine);
    }

    private async Task CompleteStartupHealthCheckAsync(AppConfig config, ISpeechEngine candidateEngine)
    {
        CancellationToken shutdownToken = _shutdownCts.Token;
        ISpeechEngine? pendingEngine = candidateEngine;
        ResourceHealthCheckResult? fatalFailure = null;

        try
        {
            ResourceHealthCheckResult healthResult = await ExecuteHealthCheckAsync(config, shutdownToken);
            if (_isExiting || _disposed || IsFaulted)
            {
                return;
            }

            if (!healthResult.IsHealthy)
            {
                _isCheckingResources = false;
                _checkingResourceName = null;
                _healthCheckFailure = healthResult;
                _pendingFatalExit = true;
                fatalFailure = healthResult;
                UpdateTrayStatusOnUiThread();
            }
            else
            {
                _isCheckingResources = false;
                _checkingResourceName = null;
                _healthCheckFailure = null;

                _activeConfig = config;
                _activeEngine = pendingEngine;
                pendingEngine = null; // Ownership transferred.
                SubscribeFaultSource(_activeEngine);

                _coordinator.Configure(_activeConfig, _activeEngine);
                _activeEngine.Preconnect();

                if (!_hotkeyWindow.Register(_activeConfig.Hotkey, out int win32Error, _activeConfig.HotkeyRehookWindowClasses))
                {
                    _registeredRehookWindowClasses = null;
                    _logger.Error(
                        $"Failed to register global hotkey '{_activeConfig.Hotkey.DisplayText}' (Win32 error {win32Error}).");
                }
                else
                {
                    _registeredRehookWindowClasses = _activeConfig.HotkeyRehookWindowClasses;
                    _logger.Info(
                        $"Narrator started. Voice='{_activeConfig.AzureSpeech.VoiceName}', ResourceCount={_activeConfig.AzureSpeech.Resources.Count}, Hotkey='{_activeConfig.Hotkey.DisplayText}', RehookClasses={_activeConfig.HotkeyRehookWindowClasses.Count}.");
                }
            }
        }
        catch (OperationCanceledException) when (_isExiting || _disposed || shutdownToken.IsCancellationRequested)
        {
            _logger.Info("Startup resource health check cancelled due to shutdown.");
        }
        catch (Exception ex)
        {
            const string message = "Unhandled exception during startup.";
            LogErrorSafe(message, ex);
            ReportFatalException(message, ex);
        }
        finally
        {
            _isCheckingResources = false;
            _checkingResourceName = null;

            if (pendingEngine is not null)
            {
                try
                {
                    pendingEngine.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.Error("Failed to dispose unused Azure Speech engine after startup check.", ex);
                }
            }

            if (!_pendingFatalExit && !IsFaulted && !_isExiting && !_disposed)
            {
                _coordinator.ResumeAdmission();
                SetReloadMenuEnabledOnUiThread(true);
                UpdateTrayStatusOnUiThread();
            }

            try
            {
                _lifecycleGate.Release();
            }
            catch (ObjectDisposedException) when (_disposed)
            {
            }
        }

        if (fatalFailure.HasValue && !_isExiting && !_disposed && !IsFaulted)
        {
            // Yield to the UI message loop so Application.Run has subscribed to ThreadExit before exiting.
            await YieldToUiContextAsync();
            await HandleFatalHealthCheckFailureAsync(fatalFailure.Value);
        }
    }

    private void OnHotkeyPressed(object? sender, EventArgs e)
    {
        try
        {
            if (_disposed || _isExiting || _isCheckingResources || _pendingFatalExit || IsFaulted)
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
            const string message = "Unhandled exception while handling hotkey.";
            LogErrorSafe(message, ex);
            ReportFatalException(message, ex);
        }
    }

    private void OnPlaybackStateChanged(PlaybackState _)
    {
        PostToUiThread(UpdateTrayStatusOnUiThread);
    }

    private async void OnTrayIconMouseClick(object? sender, MouseEventArgs e)
    {
        try
        {
            await HandleTrayIconMouseClickAsync(e.Button);
        }
        catch (Exception ex)
        {
            const string message = "Unhandled exception during tray icon click.";
            LogErrorSafe(message, ex);
            ReportFatalException(message, ex);
        }
    }

    internal async Task HandleTrayIconMouseClickAsync(MouseButtons button)
    {
        if (button != MouseButtons.Left || _disposed || _isExiting)
        {
            return;
        }

        if (Volatile.Read(ref _faultInfo) is { } fault)
        {
            await HandleFaultDialogOnUiThreadAsync(fault);
            return;
        }

        await ReloadConfigurationAsync();
    }

    private async void OnReloadClicked(object? sender, EventArgs e)
    {
        try
        {
            await ReloadConfigurationAsync();
        }
        catch (Exception ex)
        {
            const string message = "Unhandled exception during configuration reload.";
            LogErrorSafe(message, ex);
            ReportFatalException(message, ex);
        }
    }

    internal async Task ReloadConfigurationAsync()
    {
        if (_disposed || _isExiting || _pendingFatalExit || IsFaulted)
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
        ResourceHealthCheckResult? fatalFailure = null;
        CancellationToken shutdownToken = _shutdownCts.Token;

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

            bool drained = await _coordinator.StopAndWaitAsync(_reloadStopTimeout, shutdownToken);
            if (!drained)
            {
                _logger.Warn(
                    _isExiting
                        ? "Configuration reload aborted because Exit was requested."
                        : $"Configuration reload aborted because active playback did not stop within {_reloadStopTimeout.TotalSeconds:0.#}s.");
                return;
            }

            if (_isExiting || _disposed || IsFaulted)
            {
                return;
            }

            _isCheckingResources = true;
            _checkingResourceName = newConfig.AzureSpeech.Resources[0].Name;
            UpdateTrayStatusOnUiThread();

            // Playback is drained and admission is paused; dispose the obsolete engine now so its
            // post-stop or idle-disconnect reconnects cannot run during the reload health check.
            ISpeechEngine? previousEngine = _activeEngine;
            UnsubscribeFaultSource(previousEngine);
            _activeConfig = null;
            _activeEngine = null;
            _coordinator.Configure(null, null);

            if (previousEngine is not null)
            {
                try
                {
                    previousEngine.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.Error("Failed to dispose previous Azure Speech engine before reload health check.", ex);
                }
            }

            ResourceHealthCheckResult healthResult = await ExecuteHealthCheckAsync(newConfig, shutdownToken);
            if (_isExiting || _disposed || IsFaulted)
            {
                return;
            }

            if (!healthResult.IsHealthy)
            {
                _isCheckingResources = false;
                _checkingResourceName = null;
                _healthCheckFailure = healthResult;
                _pendingFatalExit = true;
                fatalFailure = healthResult;
                _registeredRehookWindowClasses = null;
                _hotkeyWindow.Unregister();
                UpdateTrayStatusOnUiThread();
            }
            else
            {
                _isCheckingResources = false;
                _checkingResourceName = null;
                _healthCheckFailure = null;

                // Re-register the hotkey hook on every committed reload to apply chord/rehook updates
                // and restore top hook-chain priority; restore previous binding on failure.
                HotkeyChord? previousChord = _hotkeyWindow.CurrentChord;
                IReadOnlyList<string>? previousRehookClasses = _registeredRehookWindowClasses;
                bool wasRegistered = _hotkeyWindow.IsRegistered;

                if (_hotkeyWindow.Register(newConfig.Hotkey, out int win32Error, newConfig.HotkeyRehookWindowClasses))
                {
                    _registeredRehookWindowClasses = newConfig.HotkeyRehookWindowClasses;
                }
                else
                {
                    _registeredRehookWindowClasses = null;
                    _logger.Error(
                        $"Failed to register reloaded hotkey '{newConfig.Hotkey.DisplayText}' (Win32 error {win32Error}).");

                    if (wasRegistered && previousChord.HasValue)
                    {
                        if (_hotkeyWindow.Register(previousChord.Value, out int restoreError, previousRehookClasses))
                        {
                            _registeredRehookWindowClasses = previousRehookClasses;
                            _logger.Warn($"Restored previous hotkey '{previousChord.Value.DisplayText}'.");
                        }
                        else
                        {
                            _logger.Error(
                                $"Failed to restore previous hotkey '{previousChord.Value.DisplayText}' (Win32 error {restoreError}).");
                        }
                    }
                }

                _activeConfig = newConfig;
                _activeEngine = replacementEngine;
                replacementEngine = null; // Ownership transferred.
                SubscribeFaultSource(_activeEngine);

                _coordinator.Configure(_activeConfig, _activeEngine);
                _activeEngine.Preconnect();

                _logger.Info(
                    $"Configuration reloaded. Voice='{_activeConfig.AzureSpeech.VoiceName}', ResourceCount={_activeConfig.AzureSpeech.Resources.Count}, Hotkey='{_activeConfig.Hotkey.DisplayText}', RehookClasses={_activeConfig.HotkeyRehookWindowClasses.Count}.");
            }
        }
        catch (OperationCanceledException) when (_isExiting || _disposed || shutdownToken.IsCancellationRequested)
        {
            _logger.Info("Configuration reload resource health check cancelled due to shutdown.");
        }
        catch (Exception ex)
        {
            const string message = "Unhandled exception during configuration reload.";
            LogErrorSafe(message, ex);
            ReportFatalException(message, ex);
        }
        finally
        {
            _isCheckingResources = false;
            _checkingResourceName = null;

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

            if (admissionPaused && !_isExiting && !_pendingFatalExit && !IsFaulted)
            {
                _coordinator.ResumeAdmission();
            }

            if (!_isExiting && !_disposed && !_pendingFatalExit && !IsFaulted)
            {
                SetReloadMenuEnabledOnUiThread(true);
                UpdateTrayStatusOnUiThread();
            }

            try
            {
                _lifecycleGate.Release();
            }
            catch (ObjectDisposedException) when (_disposed)
            {
            }
        }

        if (fatalFailure.HasValue && !_isExiting && !_disposed && !IsFaulted)
        {
            await HandleFatalHealthCheckFailureAsync(fatalFailure.Value);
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

    internal async Task ExitApplicationAsync(bool requestRestart = false)
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        _restartRequested = requestRestart;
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
                    UnsubscribeFaultSource(engineToDispose);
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
            _coordinator.UnexpectedExceptionOccurred -= OnComponentUnexpectedException;
            UnsubscribeFaultSource(_clipboardReader);
            UnsubscribeFaultSource(_hotkeyWindow);
            UnsubscribeFaultSource(_activeEngine);
            _hotkeyWindow.HotkeyPressed -= OnHotkeyPressed;
            _hotkeyWindow.Dispose();

            _notifyIcon.MouseClick -= OnTrayIconMouseClick;
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _contextMenu.Dispose();
            _trayIcon.Dispose();
            _speakingTrayIcon.Dispose();
            _checkingTrayIcon.Dispose();
            _errorTrayIcon.Dispose();

            if (_ownsResourceHealthChecker && _resourceHealthChecker is IDisposable disposableChecker)
            {
                disposableChecker.Dispose();
            }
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
                _coordinator.UnexpectedExceptionOccurred -= OnComponentUnexpectedException;
            }

            UnsubscribeFaultSource(_clipboardReader);
            UnsubscribeFaultSource(_hotkeyWindow);
            UnsubscribeFaultSource(_activeEngine);

            if (_hotkeyWindow is not null)
            {
                _hotkeyWindow.HotkeyPressed -= OnHotkeyPressed;
                _hotkeyWindow.Dispose();
            }

            if (_notifyIcon is not null)
            {
                _notifyIcon.MouseClick -= OnTrayIconMouseClick;
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
            }

            _contextMenu?.Dispose();
            _reloadMenuItem?.Dispose();
            _exitMenuItem?.Dispose();
            _trayIcon?.Dispose();
            _speakingTrayIcon?.Dispose();
            _checkingTrayIcon?.Dispose();
            _errorTrayIcon?.Dispose();

            if (_ownsResourceHealthChecker && _resourceHealthChecker is IDisposable disposableChecker)
            {
                disposableChecker.Dispose();
            }

            _disposed = true;
        }

        if (disposing)
        {
            _shutdownCts.Dispose();
            _lifecycleGate.Dispose();
        }

        base.Dispose(disposing);
    }

    private Task<ResourceHealthCheckResult> ExecuteHealthCheckAsync(
        AppConfig config,
        CancellationToken shutdownToken)
    {
        // Let unexpected exceptions propagate to startup/reload handlers so they enter red fault
        // lockdown (with Restart/Exit/Cancel dialog) rather than masquerading as resource unavailability.
        return _resourceHealthChecker.CheckAllAsync(
            config.AzureSpeech,
            config.Ssml.Lang,
            UpdateCheckingResource,
            shutdownToken);
    }

    private void UpdateCheckingResource(AzureSpeechResourceConfig resource)
    {
        PostToUiThread(() =>
        {
            if (_isCheckingResources && !_isExiting && !_pendingFatalExit)
            {
                _checkingResourceName = resource.Name;
                UpdateTrayStatusOnUiThread();
            }
        });
    }

    private Task YieldToUiContextAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiContext.Post(_ => tcs.TrySetResult(), null);
        return tcs.Task;
    }

    private async Task HandleFatalHealthCheckFailureAsync(ResourceHealthCheckResult failure)
    {
        if (_isExiting || _disposed)
        {
            return;
        }

        string resourceName = failure.FailedResourceName ?? "Unknown";
        string region = failure.FailedResourceRegion ?? "unknown";
        string reason = failure.FailureReason ?? "Resource is unavailable.";
        string message =
            $"Azure Speech resource \"{resourceName}\" (region: {region}) is unavailable.\n\n"
            + $"Reason: {reason}\n\n"
            + "Narrator will exit after you click OK.";

        try
        {
            _showErrorDialog("Narrator - Resource Check Failed", message);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to display resource health check error dialog.", ex);
        }

        await ExitApplicationAsync();
    }

    private static void ShowDefaultErrorDialog(string title, string message)
    {
        MessageBox.Show(message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    internal void ReportFatalException(string context, Exception exception)
    {
        if (_isExiting || _disposed || exception is null)
        {
            return;
        }

        AppFaultInfo fault = AppFaultInfo.FromException(context, exception);
        if (Interlocked.CompareExchange(ref _faultInfo, fault, null) is not null)
        {
            return;
        }

        // Immediately block any new playback admission regardless of calling thread.
        _coordinator.PauseAdmission();

        if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            ApplyFaultedStateOnUiThread();
        }
        else
        {
            PostToUiThread(ApplyFaultedStateOnUiThread);
        }
    }

    private void OnComponentUnexpectedException(string context, Exception exception)
    {
        ReportFatalException(context, exception);
    }

    private void ApplyFaultedStateOnUiThread()
    {
        if (_disposed || _isExiting)
        {
            return;
        }

        _isCheckingResources = false;
        _checkingResourceName = null;
        _reloadMenuItem.Enabled = false;
        _registeredRehookWindowClasses = null;
        _hotkeyWindow.Unregister();
        UpdateTrayStatusOnUiThread();

        // Stop any active playback asynchronously without acquiring _lifecycleGate.
        _ = StopActivePlaybackAfterFaultAsync();
    }

    private async Task StopActivePlaybackAfterFaultAsync()
    {
        try
        {
            await _coordinator.StopAndWaitAsync(TimeSpan.FromSeconds(1), _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to stop active playback after entering faulted state.", ex);
        }
    }

    private async Task HandleFaultDialogOnUiThreadAsync(AppFaultInfo fault)
    {
        if (_disposed || _isExiting || _isFaultDialogOpen)
        {
            return;
        }

        _isFaultDialogOpen = true;
        FaultDialogAction action;
        try
        {
            action = _showFaultDialog(fault);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to display unexpected error dialog.", ex);
            return;
        }
        finally
        {
            _isFaultDialogOpen = false;
        }

        if (_disposed || _isExiting)
        {
            return;
        }

        if (action == FaultDialogAction.Restart)
        {
            await ExitApplicationAsync(requestRestart: true);
        }
        else if (action == FaultDialogAction.Exit)
        {
            await ExitApplicationAsync(requestRestart: false);
        }
    }

    private void SubscribeFaultSource(object? component)
    {
        if (component is IUnexpectedExceptionSource source)
        {
            source.UnexpectedExceptionOccurred += OnComponentUnexpectedException;
        }
    }

    private void UnsubscribeFaultSource(object? component)
    {
        if (component is IUnexpectedExceptionSource source)
        {
            source.UnexpectedExceptionOccurred -= OnComponentUnexpectedException;
        }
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
                const string message = "UI callback failed.";
                LogErrorSafe(message, ex);
                ReportFatalException(message, ex);
            }
        }, null);
    }

    private void LogErrorSafe(string message, Exception ex)
    {
        try
        {
            _logger.Error(message, ex);
        }
        catch
        {
            // Logging failure must never prevent entering faulted lockdown.
        }
    }

    private void SetReloadMenuEnabledOnUiThread(bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        _reloadMenuItem.Enabled = enabled && !IsFaulted;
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

        if (Volatile.Read(ref _faultInfo) is { } fault)
        {
            targetIcon = _errorTrayIcon;
            statusText = $"Narrator - Restart ({fault.ExceptionTypeName})";
        }
        else if (_isCheckingResources)
        {
            targetIcon = _checkingTrayIcon;
            statusText = string.IsNullOrWhiteSpace(_checkingResourceName)
                ? "Narrator - Checking resources"
                : $"Narrator - Checking ({_checkingResourceName})";
        }
        else if (_healthCheckFailure is { } failure)
        {
            targetIcon = _errorTrayIcon;
            string name = string.IsNullOrWhiteSpace(failure.FailedResourceName)
                ? "Resource"
                : failure.FailedResourceName;
            string shortStatus = string.IsNullOrWhiteSpace(failure.ShortStatus)
                ? "Unavailable"
                : failure.ShortStatus;
            statusText = $"Narrator - {name}: {shortStatus}";
        }
        else if (_activeConfig is null)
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
        else if (alert != SpeechAlertKind.None || (_activeEngine is not null && _activeEngine.AvailableResourceCount == 0))
        {
            targetIcon = _errorTrayIcon;
            string poolSuffix = FormatResourcePoolSuffix(_activeEngine);
            string alertReason = alert switch
            {
                SpeechAlertKind.QuotaExceeded => "Quota exceeded",
                SpeechAlertKind.QuotaOrAccessDenied => "Quota or access error",
                SpeechAlertKind.AuthenticationError => "Auth error",
                SpeechAlertKind.RateOrQuotaLimited => "Rate or quota limit",
                _ => "No resources available",
            };
            statusText = $"Narrator{poolSuffix} - {alertReason}";
        }
        else
        {
            targetIcon = _trayIcon;
            string poolSuffix = FormatResourcePoolSuffix(_activeEngine);
            statusText = $"Narrator{poolSuffix}";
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

    private static string FormatResourcePoolSuffix(ISpeechEngine? engine)
    {
        return engine is not null && engine.TotalResourceCount > 0
            ? $" ({engine.AvailableResourceCount}/{engine.TotalResourceCount})"
            : string.Empty;
    }

    private static string TruncateTooltip(string text)
    {
        return text.Length <= MaxNotifyIconTextLength
            ? text
            : text[..MaxNotifyIconTextLength];
    }

    private sealed class AlwaysHealthyResourceHealthChecker : IResourceHealthChecker
    {
        public static AlwaysHealthyResourceHealthChecker Instance { get; } = new();

        public Task<ResourceHealthCheckResult> CheckAllAsync(
            AzureSpeechConfig config,
            string ssmlLang,
            Action<AzureSpeechResourceConfig>? onCheckingResource,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new ResourceHealthCheckResult(IsHealthy: true));
        }
    }
}
