using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Narrator.Core.TextProcessing;

namespace Narrator.Core.Playback;

public sealed class PlaybackCoordinator : IUnexpectedExceptionSource
{
    public const long DefaultMaxCachedUtteranceBytes = 32L * 1024 * 1024;

    private readonly IClipboardReader _clipboardReader;
    private readonly IAppLogger _logger;
    private readonly IAudioPlayer? _audioPlayer;
    private readonly Action? _beforePrepareHook;
    private readonly long _maxCachedUtteranceBytes;
    private readonly object _gate = new();

    private AppConfig? _config;
    private ISpeechEngine? _engine;
    private PlaybackState _state = PlaybackState.Idle;
    private SpeechAlertKind _activeAlert = SpeechAlertKind.None;
    private CachedUtterance? _lastCachedUtterance;
    private bool _admissionPaused;
    private long _configGeneration;
    private long _generation;
    private CancellationTokenSource? _activeCts;
    private ISpeechEngine? _activeEngine;
    private bool _activeSessionUsesEngine;
    private Task? _activeSessionTask;
    private Task? _stopTask;

    public PlaybackCoordinator(
        IClipboardReader clipboardReader,
        IAppLogger? logger = null,
        IAudioPlayer? audioPlayer = null)
        : this(clipboardReader, logger, audioPlayer, beforePrepareHook: null, DefaultMaxCachedUtteranceBytes)
    {
    }

    internal PlaybackCoordinator(
        IClipboardReader clipboardReader,
        IAppLogger? logger,
        IAudioPlayer? audioPlayer,
        Action? beforePrepareHook,
        long maxCachedUtteranceBytes = DefaultMaxCachedUtteranceBytes)
    {
        _clipboardReader = clipboardReader ?? throw new ArgumentNullException(nameof(clipboardReader));
        _logger = logger ?? NullAppLogger.Instance;
        _audioPlayer = audioPlayer;
        _beforePrepareHook = beforePrepareHook;
        _maxCachedUtteranceBytes = maxCachedUtteranceBytes;
    }

    public event Action<PlaybackState>? StateChanged;
    public event Action<string, Exception>? UnexpectedExceptionOccurred;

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

    public SpeechAlertKind ActiveAlert
    {
        get
        {
            lock (_gate)
            {
                return _activeAlert;
            }
        }
    }

    public void Configure(AppConfig? config, ISpeechEngine? engine)
    {
        lock (_gate)
        {
            _config = config;
            _engine = engine;
            _configGeneration++;
            _activeAlert = SpeechAlertKind.None;
            _lastCachedUtterance = null;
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
            else if (!_admissionPaused
                && _config is not null
                && _engine is not null
                && _engine.AvailableResourceCount > 0)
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
        long sessionConfigGeneration;
        var preparingPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate)
        {
            if (_state != PlaybackState.Idle
                || _admissionPaused
                || _config is null
                || _engine is null
                || _engine.AvailableResourceCount <= 0)
            {
                return;
            }

            configSnapshot = _config;
            engineSnapshot = _engine;
            cts = new CancellationTokenSource();
            sessionGeneration = ++_generation;
            sessionConfigGeneration = _configGeneration;

            _state = PlaybackState.Preparing;
            _activeCts = cts;
            _activeEngine = engineSnapshot;
            _activeSessionUsesEngine = false;
            _stopTask = null;
            _activeSessionTask = Task.Run(() => RunSessionAsync(
                sessionGeneration,
                sessionConfigGeneration,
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

        if (_stopTask is null && (_activeCts is not null || (_activeSessionUsesEngine && _activeEngine is not null)))
        {
            CancellationTokenSource? ctsToCancel = _activeCts;
            ISpeechEngine? engineToStop = _activeSessionUsesEngine ? _activeEngine : null;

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
                const string message = "Cancellation callback failed while stopping playback.";
                _logger.Error(message, ex);
                RaiseUnexpectedException(message, ex);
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
                const string message = "Speech engine StopAsync failed.";
                _logger.Error(message, ex);
                RaiseUnexpectedException(message, ex);
            }
        }
    }

    private async Task RunSessionAsync(
        long sessionGeneration,
        long sessionConfigGeneration,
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

            if (TextChunker.ExceedsUtteranceLimit(processed, config.Ssml, ct))
            {
                processed = "Text too long";
            }

            IReadOnlyList<SsmlChunk> chunks = TextChunker.ChunkToSsml(processed, config, ct);
            if (chunks.Count == 0)
            {
                return;
            }

            CachedUtterance? cachedHit = null;
            bool enteredSpeaking = false;
            lock (_gate)
            {
                if (_generation == sessionGeneration
                    && _state == PlaybackState.Preparing
                    && !ct.IsCancellationRequested)
                {
                    if (_audioPlayer is not null
                        && _configGeneration == sessionConfigGeneration
                        && _lastCachedUtterance is not null
                        && _lastCachedUtterance.Matches(chunks))
                    {
                        cachedHit = _lastCachedUtterance;
                    }

                    _state = PlaybackState.Speaking;
                    _activeSessionUsesEngine = cachedHit is null;
                    enteredSpeaking = true;
                }
            }

            if (!enteredSpeaking)
            {
                return;
            }

            RaiseStateChanged(PlaybackState.Speaking);

            bool shouldSynthesizeLive = true;
            if (cachedHit is not null && _audioPlayer is not null)
            {
                shouldSynthesizeLive = false;
                for (int i = 0; i < cachedHit.ChunkAudio.Count; i++)
                {
                    if (ct.IsCancellationRequested || IsStoppingLocked(sessionGeneration))
                    {
                        break;
                    }

                    try
                    {
                        bool played = await _audioPlayer.PlayWavAsync(cachedHit.ChunkAudio[i], ct).ConfigureAwait(false);
                        if (!played)
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn($"Cached audio playback failed on chunk {i + 1} of {cachedHit.ChunkAudio.Count}: {ex.Message}");
                        InvalidateCachedUtteranceIfSame(cachedHit);

                        if (i == 0 && TryEnableLiveEngineForSession(sessionGeneration, ct))
                        {
                            shouldSynthesizeLive = true;
                        }

                        break;
                    }
                }
            }

            if (!shouldSynthesizeLive)
            {
                return;
            }

            if (engine.AvailableResourceCount <= 0)
            {
                return;
            }

            engine.BeginUtterance();

            bool completedAllChunks = true;
            bool canCache = _audioPlayer is not null;
            long totalCachedBytes = 0;
            List<byte[]>? capturedAudio = canCache ? new List<byte[]>(chunks.Count) : null;

            for (int i = 0; i < chunks.Count; i++)
            {
                if (ct.IsCancellationRequested || IsStoppingLocked(sessionGeneration))
                {
                    completedAllChunks = false;
                    break;
                }

                SpeechChunkResult chunkResult = await engine.SpeakSsmlAsync(chunks[i].Ssml, ct).ConfigureAwait(false);
                SpeechSynthesisOutcome outcome = chunkResult.Outcome;
                if (outcome == SpeechSynthesisOutcome.Completed)
                {
                    UpdateAlertIfCurrentConfig(sessionConfigGeneration, SpeechAlertKind.None);

                    if (canCache)
                    {
                        byte[]? audio = chunkResult.AudioData;
                        if (audio is { Length: > 0 }
                            && totalCachedBytes + audio.Length <= _maxCachedUtteranceBytes
                            && _audioPlayer!.CanPlayWav(audio))
                        {
                            capturedAudio!.Add(audio);
                            totalCachedBytes += audio.Length;
                        }
                        else
                        {
                            canCache = false;
                            capturedAudio = null;
                        }
                    }

                    continue;
                }

                completedAllChunks = false;

                if (outcome == SpeechSynthesisOutcome.CanceledByUser)
                {
                    break;
                }

                SpeechAlertKind alert = MapAlertKind(outcome);
                if (alert != SpeechAlertKind.None)
                {
                    UpdateAlertIfCurrentConfig(sessionConfigGeneration, alert);
                    _logger.Warn($"Speech synthesis stopped on chunk {i + 1} of {chunks.Count} ({outcome}); aborting remaining chunks.");
                    break;
                }

                _logger.Warn($"Speech synthesis failed on chunk {i + 1} of {chunks.Count}; aborting remaining chunks.");
                break;
            }

            if (completedAllChunks && _audioPlayer is not null && !ct.IsCancellationRequested)
            {
                CachedUtterance? nextCache = canCache && capturedAudio is not null && capturedAudio.Count == chunks.Count
                    ? new CachedUtterance(chunks.Select(static c => c.Ssml).ToArray(), capturedAudio)
                    : null;
                UpdateCachedUtteranceIfStillActive(sessionGeneration, sessionConfigGeneration, ct, nextCache);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected user or lifecycle cancellation.
        }
        catch (Exception ex)
        {
            const string message = "Playback session encountered an unhandled error.";
            _logger.Error(message, ex);
            RaiseUnexpectedException(message, ex);
        }
        finally
        {
            await preparingPublishedTask.ConfigureAwait(false);
            await FinishSessionAsync(sessionGeneration, cts).ConfigureAwait(false);
        }
    }

    private bool TryEnableLiveEngineForSession(long sessionGeneration, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_generation != sessionGeneration || _state != PlaybackState.Speaking || ct.IsCancellationRequested)
            {
                return false;
            }

            _activeSessionUsesEngine = true;
            return true;
        }
    }

    private void InvalidateCachedUtteranceIfSame(CachedUtterance expected)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_lastCachedUtterance, expected))
            {
                _lastCachedUtterance = null;
            }
        }
    }

    private void UpdateCachedUtteranceIfStillActive(
        long sessionGeneration,
        long sessionConfigGeneration,
        CancellationToken ct,
        CachedUtterance? utterance)
    {
        lock (_gate)
        {
            if (_generation == sessionGeneration
                && _state == PlaybackState.Speaking
                && !ct.IsCancellationRequested
                && _configGeneration == sessionConfigGeneration)
            {
                _lastCachedUtterance = utterance;
            }
        }
    }

    private void UpdateAlertIfCurrentConfig(long sessionConfigGeneration, SpeechAlertKind alert)
    {
        lock (_gate)
        {
            if (_configGeneration == sessionConfigGeneration)
            {
                _activeAlert = alert;
            }
        }
    }

    private static SpeechAlertKind MapAlertKind(SpeechSynthesisOutcome outcome)
    {
        return outcome switch
        {
            SpeechSynthesisOutcome.QuotaExceeded => SpeechAlertKind.QuotaExceeded,
            SpeechSynthesisOutcome.QuotaOrAccessDenied => SpeechAlertKind.QuotaOrAccessDenied,
            SpeechSynthesisOutcome.AuthenticationError => SpeechAlertKind.AuthenticationError,
            SpeechSynthesisOutcome.RateOrQuotaLimited => SpeechAlertKind.RateOrQuotaLimited,
            _ => SpeechAlertKind.None,
        };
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
                    _activeSessionUsesEngine = false;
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
                    const string message = "Pending stop task failed.";
                    _logger.Error(message, ex);
                    RaiseUnexpectedException(message, ex);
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
            const string message = "Playback StateChanged subscriber threw an exception.";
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

    private sealed class CachedUtterance(IReadOnlyList<string> chunkSsmls, IReadOnlyList<byte[]> chunkAudio)
    {
        public IReadOnlyList<string> ChunkSsmls { get; } = chunkSsmls;
        public IReadOnlyList<byte[]> ChunkAudio { get; } = chunkAudio;

        public bool Matches(IReadOnlyList<SsmlChunk> chunks)
        {
            if (ChunkSsmls.Count != chunks.Count)
            {
                return false;
            }

            for (int i = 0; i < chunks.Count; i++)
            {
                if (!string.Equals(ChunkSsmls[i], chunks[i].Ssml, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
