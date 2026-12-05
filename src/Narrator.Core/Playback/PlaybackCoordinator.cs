using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Narrator.Core.TextProcessing;

namespace Narrator.Core.Playback;

public sealed class PlaybackCoordinator
{
    private readonly IClipboardReader _clipboardReader;
    private readonly IAppLogger _logger;
    private readonly Action? _beforePrepareHook;
    private readonly object _gate = new();

    private AppConfig? _config;
    private ISpeechEngine? _engine;
    private PlaybackState _state = PlaybackState.Idle;
    private bool _admissionPaused;
    private long _generation;
    private CancellationTokenSource? _activeCts;
    private ISpeechEngine? _activeEngine;
    private Task? _activeSessionTask;
    private Task? _stopTask;

    public PlaybackCoordinator(IClipboardReader clipboardReader, IAppLogger? logger = null)
        : this(clipboardReader, logger, beforePrepareHook: null)
    {
    }

    internal PlaybackCoordinator(IClipboardReader clipboardReader, IAppLogger? logger, Action? beforePrepareHook)
    {
        _clipboardReader = clipboardReader ?? throw new ArgumentNullException(nameof(clipboardReader));
        _logger = logger ?? NullAppLogger.Instance;
        _beforePrepareHook = beforePrepareHook;
    }

    public event Action<PlaybackState>? StateChanged;

    public PlaybackState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public void Configure(AppConfig? config, ISpeechEngine? engine)
    {
        lock (_gate)
        {
            _config = config;
            _engine = engine;
        }
    }

    public void PauseAdmission()
    {
        lock (_gate)
        {
            _admissionPaused = true;
        }
    }

    public void ResumeAdmission()
    {
        lock (_gate)
        {
            _admissionPaused = false;
        }
    }

    public void OnHotkeyPressed()
    {
        bool shouldReadClipboard = false;
        PlaybackState? stateToNotify = null;

        lock (_gate)
        {
            if (_state == PlaybackState.Stopping)
            {
                return;
            }

            if (_state is PlaybackState.Preparing or PlaybackState.Speaking)
            {
                InitiateStopLocked();
                stateToNotify = PlaybackState.Stopping;
            }
            else if (!_admissionPaused && _config is not null && _engine is not null)
            {
                shouldReadClipboard = true;
            }
        }

        if (stateToNotify.HasValue)
        {
            RaiseStateChanged(stateToNotify.Value);
            return;
        }

        if (!shouldReadClipboard)
        {
            return;
        }

        // Read clipboard on the caller's UI STA thread without holding _gate.
        string? rawText = _clipboardReader.TryReadText();
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return;
        }

        AppConfig? configSnapshot;
        ISpeechEngine? engineSnapshot;
        CancellationTokenSource cts;
        long sessionGeneration;
        var preparingPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate)
        {
            if (_state != PlaybackState.Idle || _admissionPaused || _config is null || _engine is null)
            {
                return;
            }

            configSnapshot = _config;
            engineSnapshot = _engine;
            cts = new CancellationTokenSource();
            sessionGeneration = ++_generation;

            _state = PlaybackState.Preparing;
            _activeCts = cts;
            _activeEngine = engineSnapshot;
            _stopTask = null;
            _activeSessionTask = Task.Run(() => RunSessionAsync(
                sessionGeneration,
                rawText,
                configSnapshot,
                engineSnapshot,
                cts,
                preparingPublished.Task));
        }

        try
        {
            RaiseStateChanged(PlaybackState.Preparing);
        }
        finally
        {
            preparingPublished.TrySetResult();
        }
    }

    public async Task<bool> StopAndWaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Task? sessionTask;
        bool transitionedToStopping = false;

        lock (_gate)
        {
            if (_state is PlaybackState.Preparing or PlaybackState.Speaking)
            {
                InitiateStopLocked();
                transitionedToStopping = true;
            }

            sessionTask = _activeSessionTask;
        }

        if (transitionedToStopping)
        {
            RaiseStateChanged(PlaybackState.Stopping);
        }

        if (sessionTask is null || sessionTask.IsCompleted)
        {
            return true;
        }

        try
        {
            await sessionTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void InitiateStopLocked()
    {
        _state = PlaybackState.Stopping;

        if (_stopTask is null && (_activeCts is not null || _activeEngine is not null))
        {
            CancellationTokenSource? ctsToCancel = _activeCts;
            ISpeechEngine? engineToStop = _activeEngine;

            // Cancel CTS and invoke engine StopAsync on a background thread so synchronous
            // cancellation callbacks never block the UI thread or overrun StopAndWaitAsync deadlines.
            _stopTask = Task.Run(() => CancelAndStopSafeAsync(ctsToCancel, engineToStop));
        }
    }

    private async Task CancelAndStopSafeAsync(CancellationTokenSource? cts, ISpeechEngine? engine)
    {
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _logger.Error("Cancellation callback failed while stopping playback.", ex);
            }
        }

        if (engine is not null)
        {
            try
            {
                await engine.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error("Speech engine StopAsync failed.", ex);
            }
        }
    }

    private async Task RunSessionAsync(
        long sessionGeneration,
        string rawText,
        AppConfig config,
        ISpeechEngine engine,
        CancellationTokenSource cts,
        Task preparingPublishedTask)
    {
        CancellationToken ct = cts.Token;

        try
        {
            await preparingPublishedTask.ConfigureAwait(false);
            _beforePrepareHook?.Invoke();

            string? processed = TextProcessingPipeline.Process(rawText, config.TextRules, _logger, ct);
            if (string.IsNullOrWhiteSpace(processed))
            {
                return;
            }

            IReadOnlyList<SsmlChunk> chunks = TextChunker.ChunkToSsml(processed, config, ct);
            if (chunks.Count == 0)
            {
                return;
            }

            bool enteredSpeaking = false;
            lock (_gate)
            {
                if (_generation == sessionGeneration
                    && _state == PlaybackState.Preparing
                    && !ct.IsCancellationRequested)
                {
                    _state = PlaybackState.Speaking;
                    enteredSpeaking = true;
                }
            }

            if (!enteredSpeaking)
            {
                return;
            }

            RaiseStateChanged(PlaybackState.Speaking);

            for (int i = 0; i < chunks.Count; i++)
            {
                if (ct.IsCancellationRequested || IsStoppingLocked(sessionGeneration))
                {
                    break;
                }

                SpeechSynthesisOutcome outcome = await engine.SpeakSsmlAsync(chunks[i].Ssml, ct).ConfigureAwait(false);
                if (outcome == SpeechSynthesisOutcome.CanceledByUser)
                {
                    break;
                }

                if (outcome == SpeechSynthesisOutcome.Failed)
                {
                    _logger.Warn($"Speech synthesis failed on chunk {i + 1} of {chunks.Count}; aborting remaining chunks.");
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected user or lifecycle cancellation.
        }
        catch (Exception ex)
        {
            _logger.Error("Playback session encountered an unhandled error.", ex);
        }
        finally
        {
            await preparingPublishedTask.ConfigureAwait(false);
            await FinishSessionAsync(sessionGeneration, cts).ConfigureAwait(false);
        }
    }

    private bool IsStoppingLocked(long sessionGeneration)
    {
        lock (_gate)
        {
            return _generation != sessionGeneration || _state != PlaybackState.Speaking;
        }
    }

    private async Task FinishSessionAsync(long sessionGeneration, CancellationTokenSource cts)
    {
        bool transitionedToIdle = false;

        while (true)
        {
            Task? pendingStop = null;

            lock (_gate)
            {
                if (_generation != sessionGeneration)
                {
                    break;
                }

                if (_stopTask is not null && !_stopTask.IsCompleted)
                {
                    pendingStop = _stopTask;
                }
                else
                {
                    _activeCts = null;
                    _activeEngine = null;
                    _stopTask = null;
                    _activeSessionTask = null;
                    _state = PlaybackState.Idle;
                    transitionedToIdle = true;
                    break;
                }
            }

            if (pendingStop is not null)
            {
                try
                {
                    await pendingStop.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error("Pending stop task failed.", ex);
                }
            }
        }

        cts.Dispose();

        if (transitionedToIdle)
        {
            RaiseStateChanged(PlaybackState.Idle);
        }
    }

    private void RaiseStateChanged(PlaybackState state)
    {
        try
        {
            StateChanged?.Invoke(state);
        }
        catch (Exception ex)
        {
            _logger.Error("Playback StateChanged subscriber threw an exception.", ex);
        }
    }
}
