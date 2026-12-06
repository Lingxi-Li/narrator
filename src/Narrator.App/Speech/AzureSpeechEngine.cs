using System.Diagnostics;
using Microsoft.CognitiveServices.Speech;
using Microsoft.CognitiveServices.Speech.Audio;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Narrator.Core.Playback;

namespace Narrator.App.Speech;

internal readonly record struct SynthesizerCallResult(
    bool Completed,
    bool Canceled,
    string? CancellationSummary,
    CancellationReason? CancellationReason = null,
    CancellationErrorCode? ErrorCode = null,
    string? ErrorDetails = null,
    byte[]? AudioData = null);

internal interface ISpeechSynthesizerAdapter : IDisposable
{
    event Action? Connected;
    event Action? Disconnected;

    void OpenConnection();
    Task<SynthesizerCallResult> SpeakSsmlAsync(string ssml);
    Task StopSpeakingAsync();
}

internal sealed class AzureSpeechSynthesizerAdapter : ISpeechSynthesizerAdapter
{
    private readonly AudioConfig _audioConfig;
    private readonly SpeechSynthesizer _synthesizer;
    private readonly Connection _connection;
    private readonly object _lifecycleLock = new();
    private volatile bool _disposed;

    public AzureSpeechSynthesizerAdapter(SpeechConfig speechConfig)
    {
        _audioConfig = AudioConfig.FromDefaultSpeakerOutput();
        try
        {
            _synthesizer = new SpeechSynthesizer(speechConfig, _audioConfig);
            try
            {
                _connection = Connection.FromSpeechSynthesizer(_synthesizer);
                _connection.Connected += OnConnectionConnected;
                _connection.Disconnected += OnConnectionDisconnected;
            }
            catch
            {
                _synthesizer.Dispose();
                throw;
            }
        }
        catch
        {
            _audioConfig.Dispose();
            throw;
        }
    }

    public event Action? Connected;
    public event Action? Disconnected;

    public void OpenConnection()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _connection.Open(forContinuousRecognition: true);
        }
    }

    public async Task<SynthesizerCallResult> SpeakSsmlAsync(string ssml)
    {
        using SpeechSynthesisResult result = await _synthesizer.SpeakSsmlAsync(ssml).ConfigureAwait(false);
        if (result.Reason == ResultReason.SynthesizingAudioCompleted)
        {
            byte[] audioData = result.AudioData;
            byte[]? captured = audioData.Length > 0 && audioData.LongLength <= PlaybackCoordinator.DefaultMaxCachedUtteranceBytes
                ? audioData
                : null;
            return new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null, AudioData: captured);
        }

        if (result.Reason == ResultReason.Canceled)
        {
            SpeechSynthesisCancellationDetails details = SpeechSynthesisCancellationDetails.FromResult(result);
            string summary = $"Reason={details.Reason}, ErrorCode={details.ErrorCode}, Details={details.ErrorDetails}";
            return new SynthesizerCallResult(
                Completed: false,
                Canceled: true,
                CancellationSummary: summary,
                CancellationReason: details.Reason,
                ErrorCode: details.ErrorCode,
                ErrorDetails: details.ErrorDetails);
        }

        return new SynthesizerCallResult(
            Completed: false,
            Canceled: false,
            CancellationSummary: $"Unexpected synthesis result reason: {result.Reason}");
    }

    public Task StopSpeakingAsync()
    {
        return _synthesizer.StopSpeakingAsync();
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
            _connection.Connected -= OnConnectionConnected;
            _connection.Disconnected -= OnConnectionDisconnected;
            _connection.Dispose();
            _synthesizer.Dispose();
            _audioConfig.Dispose();
        }
    }

    private void OnConnectionConnected(object? sender, ConnectionEventArgs e)
    {
        if (!_disposed)
        {
            Connected?.Invoke();
        }
    }

    private void OnConnectionDisconnected(object? sender, ConnectionEventArgs e)
    {
        if (!_disposed)
        {
            Disconnected?.Invoke();
        }
    }
}

public sealed class AzureSpeechEngine : ISpeechEngine
{
    private static readonly TimeSpan DefaultPreconnectJoinTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultIdleReconnectBaseDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultStableConnectionThreshold = TimeSpan.FromSeconds(15);
    private const int DefaultMaxConsecutiveRapidDisconnects = 3;
    private const int DefaultMaxIdleReconnectsWithoutSpeech = 12;

    private readonly IReadOnlyList<AzureSpeechResourceConfig> _resources;
    private readonly Func<int, ISpeechSynthesizerAdapter> _synthesizerFactory;
    private readonly IAppLogger _logger;
    private readonly Action? _beforeStartHook;
    private readonly Action? _beforeOpenConnectionHook;
    private readonly TimeSpan _preconnectJoinTimeout;
    private readonly TimeSpan _idleReconnectBaseDelay;
    private readonly TimeSpan _stableConnectionThreshold;
    private readonly int _maxConsecutiveRapidDisconnects;
    private readonly int _maxIdleReconnectsWithoutSpeech;
    private readonly object _sdkStartLock = new();
    private readonly object _sync = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private int _activeResourceIndex;
    private int _synthesizerResourceIndex = -1;
    private ISpeechSynthesizerAdapter? _synthesizer;
    private Action? _connectedHandler;
    private Action? _disconnectedHandler;
    private int _createSynthesizerResourceIndex = -1;
    private Task<ISpeechSynthesizerAdapter?>? _createSynthesizerTask;
    private ConnectionState _connectionState = ConnectionState.Disconnected;
    private bool _hasConnectedBefore;
    private long _connectingStartedTimestamp;
    private long _lastConnectedTimestamp;
    private TaskCompletionSource? _connectingTcs;
    private CancellationTokenSource? _reconnectDelayCts;
    private int _consecutiveRapidDisconnects;
    private int _consecutiveFailedPreconnects;
    private int _idleReconnectsWithoutSpeech;
    private bool _disposed;
    private bool _synthesizerNeedsReset;
    private bool _backgroundReconnectSuppressed;
    private bool _inSpeakCall;
    private bool _speakCallStopRequested;
    private bool _stopDispatchedInGeneration;
    private bool _disconnectedDuringSpeak;
    private long _activeGeneration;
    private bool _speakStarted;
    private bool _stopRequested;
    private TaskCompletionSource? _generationStopSignal;
    private Task? _inFlightStopTask;

    public AzureSpeechEngine(AzureSpeechConfig config, IAppLogger logger)
        : this(
            ValidateResources(config),
            CreateFactory(config),
            logger,
            beforeStartHook: null,
            beforeOpenConnectionHook: null,
            DefaultPreconnectJoinTimeout,
            DefaultIdleReconnectBaseDelay,
            DefaultStableConnectionThreshold,
            DefaultMaxConsecutiveRapidDisconnects,
            DefaultMaxIdleReconnectsWithoutSpeech)
    {
    }

    internal AzureSpeechEngine(
        Func<ISpeechSynthesizerAdapter> synthesizerFactory,
        IAppLogger logger,
        Action? beforeStartHook = null,
        Action? beforeOpenConnectionHook = null,
        TimeSpan? preconnectJoinTimeout = null,
        TimeSpan? idleReconnectBaseDelay = null,
        TimeSpan? stableConnectionThreshold = null,
        int maxConsecutiveRapidDisconnects = DefaultMaxConsecutiveRapidDisconnects,
        int maxIdleReconnectsWithoutSpeech = DefaultMaxIdleReconnectsWithoutSpeech)
        : this(
            [new AzureSpeechResourceConfig { Name = "Primary", Key = "test-key", Region = "southeastasia" }],
            _ => (synthesizerFactory ?? throw new ArgumentNullException(nameof(synthesizerFactory)))(),
            logger,
            beforeStartHook,
            beforeOpenConnectionHook,
            preconnectJoinTimeout,
            idleReconnectBaseDelay,
            stableConnectionThreshold,
            maxConsecutiveRapidDisconnects,
            maxIdleReconnectsWithoutSpeech)
    {
    }

    internal AzureSpeechEngine(
        IReadOnlyList<AzureSpeechResourceConfig> resources,
        Func<int, ISpeechSynthesizerAdapter> synthesizerFactory,
        IAppLogger logger,
        Action? beforeStartHook = null,
        Action? beforeOpenConnectionHook = null,
        TimeSpan? preconnectJoinTimeout = null,
        TimeSpan? idleReconnectBaseDelay = null,
        TimeSpan? stableConnectionThreshold = null,
        int maxConsecutiveRapidDisconnects = DefaultMaxConsecutiveRapidDisconnects,
        int maxIdleReconnectsWithoutSpeech = DefaultMaxIdleReconnectsWithoutSpeech)
    {
        if (resources is null || resources.Count == 0)
        {
            throw new ArgumentException("At least one Azure Speech resource is required.", nameof(resources));
        }

        _resources = resources;
        _synthesizerFactory = synthesizerFactory ?? throw new ArgumentNullException(nameof(synthesizerFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _beforeStartHook = beforeStartHook;
        _beforeOpenConnectionHook = beforeOpenConnectionHook;
        _preconnectJoinTimeout = preconnectJoinTimeout ?? DefaultPreconnectJoinTimeout;
        _idleReconnectBaseDelay = idleReconnectBaseDelay ?? DefaultIdleReconnectBaseDelay;
        _stableConnectionThreshold = stableConnectionThreshold ?? DefaultStableConnectionThreshold;
        _maxConsecutiveRapidDisconnects = maxConsecutiveRapidDisconnects;
        _maxIdleReconnectsWithoutSpeech = maxIdleReconnectsWithoutSpeech;
    }

    public string? ActiveFallbackResourceName
    {
        get
        {
            lock (_sync)
            {
                return _activeResourceIndex > 0 && _activeResourceIndex < _resources.Count
                    ? _resources[_activeResourceIndex].Name
                    : null;
            }
        }
    }

    public void Preconnect()
    {
        CancellationTokenSource? previousDelayCts = null;
        TaskCompletionSource? staleConnectingTcs = null;

        lock (_sync)
        {
            if (_disposed || _inSpeakCall || _backgroundReconnectSuppressed)
            {
                return;
            }

            _consecutiveRapidDisconnects = 0;
            _consecutiveFailedPreconnects = 0;
            _idleReconnectsWithoutSpeech = 0;

            if (_connectionState == ConnectionState.Connected && _synthesizerResourceIndex == _activeResourceIndex)
            {
                return;
            }

            if (_connectionState == ConnectionState.Connecting
                && _synthesizerResourceIndex == _activeResourceIndex
                && Stopwatch.GetElapsedTime(_connectingStartedTimestamp) < _preconnectJoinTimeout)
            {
                return;
            }

            if (_connectionState == ConnectionState.Connecting)
            {
                // Previous pre-connect attempt went stale without firing Connected; allow a fresh attempt.
                _connectionState = ConnectionState.Disconnected;
                staleConnectingTcs = _connectingTcs;
                _connectingTcs = null;
            }

            previousDelayCts = SchedulePreconnectLocked(TimeSpan.Zero, isIdleReconnect: false);
        }

        staleConnectingTcs?.TrySetResult();
        CancelDelayCts(previousDelayCts);
    }

    public async Task<SpeechChunkResult> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken)
    {
        CancellationTokenSource? delayCtsToCancel;

        lock (_sync)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                return new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser);
            }

            delayCtsToCancel = DetachReconnectDelayCtsLocked();
            _inSpeakCall = true;
            _speakCallStopRequested = false;
            _consecutiveRapidDisconnects = 0;
            _consecutiveFailedPreconnects = 0;
            _idleReconnectsWithoutSpeech = 0;
        }

        CancelDelayCts(delayCtsToCancel);

        long lastGeneration = 0;

        try
        {
            while (true)
            {
                (SpeechChunkResult result, bool shouldFailover, long generation) =
                    await SpeakAttemptAsync(ssml, cancellationToken).ConfigureAwait(false);
                lastGeneration = generation;

                if (!shouldFailover)
                {
                    return result;
                }

                await DrainStopAndCleanupAsync(generation, keepInSpeakCall: true).ConfigureAwait(false);
            }
        }
        finally
        {
            await DrainStopAndCleanupAsync(lastGeneration, keepInSpeakCall: false).ConfigureAwait(false);
        }
    }

    private async Task<(SpeechChunkResult Result, bool ShouldFailover, long Generation)> SpeakAttemptAsync(
        string ssml,
        CancellationToken cancellationToken)
    {
        ISpeechSynthesizerAdapter? adapterToDisposeBeforeStart = null;
        Task<ISpeechSynthesizerAdapter?>? createTask;
        ISpeechSynthesizerAdapter? existingSynthesizer;
        int resourceIndex;
        string resourceName;
        long generation;
        TaskCompletionSource generationStopSignal;

        lock (_sync)
        {
            if (_disposed || cancellationToken.IsCancellationRequested || _speakCallStopRequested)
            {
                return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, 0);
            }

            resourceIndex = _activeResourceIndex;
            resourceName = _resources[resourceIndex].Name;

            if (_synthesizer is not null && (_synthesizerNeedsReset || _synthesizerResourceIndex != resourceIndex))
            {
                adapterToDisposeBeforeStart = DetachSynthesizerLocked();
                _synthesizerNeedsReset = false;
            }

            _stopDispatchedInGeneration = false;
            _disconnectedDuringSpeak = false;
            generation = ++_activeGeneration;
            _speakStarted = false;
            _stopRequested = false;
            _inFlightStopTask = null;
            generationStopSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _generationStopSignal = generationStopSignal;

            existingSynthesizer = _synthesizer;
            createTask = existingSynthesizer is null ? GetOrStartCreateSynthesizerTaskLocked(resourceIndex) : null;
        }

        DisposeAdapterSafe(adapterToDisposeBeforeStart);

        try
        {
            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            {
                _ = RequestStopForGeneration(generation);
            });

            ISpeechSynthesizerAdapter? synthesizer = existingSynthesizer;
            if (synthesizer is null)
            {
                synthesizer = await createTask!.ConfigureAwait(false);
                if (synthesizer is null)
                {
                    bool canceled;
                    lock (_sync)
                    {
                        canceled = _disposed || cancellationToken.IsCancellationRequested || (_stopRequested && generation == _activeGeneration);
                    }

                    return (new SpeechChunkResult(canceled ? SpeechSynthesisOutcome.CanceledByUser : SpeechSynthesisOutcome.Failed), false, generation);
                }
            }

            // If a background pre-connect handshake is currently in flight for this resource, wait briefly for it
            // because calling SpeakSsmlAsync mid-handshake causes the Speech SDK to discard and restart it.
            Task? connectingWaitTask = null;
            TaskCompletionSource? staleConnectingTcs = null;
            TimeSpan remainingJoinBudget = TimeSpan.Zero;
            lock (_sync)
            {
                if (!_disposed
                    && generation == _activeGeneration
                    && ReferenceEquals(synthesizer, _synthesizer)
                    && _connectionState == ConnectionState.Connecting
                    && _connectingTcs is not null)
                {
                    TimeSpan elapsed = Stopwatch.GetElapsedTime(_connectingStartedTimestamp);
                    if (elapsed < _preconnectJoinTimeout)
                    {
                        connectingWaitTask = _connectingTcs.Task;
                        remainingJoinBudget = _preconnectJoinTimeout - elapsed;
                    }
                    else
                    {
                        staleConnectingTcs = _connectingTcs;
                        _connectingTcs = null;
                        _connectionState = ConnectionState.Disconnected;
                    }
                }
            }

            staleConnectingTcs?.TrySetResult();

            if (connectingWaitTask is not null && remainingJoinBudget > TimeSpan.Zero)
            {
                bool timedOut = await WaitForPreconnectJoinAsync(
                    connectingWaitTask,
                    generationStopSignal.Task,
                    remainingJoinBudget,
                    cancellationToken).ConfigureAwait(false);

                if (timedOut)
                {
                    TaskCompletionSource? timedOutTcs = null;
                    lock (_sync)
                    {
                        if (ReferenceEquals(synthesizer, _synthesizer)
                            && _connectionState == ConnectionState.Connecting
                            && _connectingTcs is not null
                            && ReferenceEquals(_connectingTcs.Task, connectingWaitTask))
                        {
                            timedOutTcs = _connectingTcs;
                            _connectingTcs = null;
                            _connectionState = ConnectionState.Disconnected;
                        }
                    }

                    timedOutTcs?.TrySetResult();
                }
            }

            _beforeStartHook?.Invoke();

            Task<SynthesizerCallResult> speakTask;
            lock (_sdkStartLock)
            {
                lock (_sync)
                {
                    if (_disposed
                        || generation != _activeGeneration
                        || cancellationToken.IsCancellationRequested
                        || _speakCallStopRequested
                        || _stopRequested)
                    {
                        return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, generation);
                    }

                    // Initiate SDK synthesis under _sdkStartLock -> _sync so neither a delayed
                    // background OpenConnection nor RequestStop can interleave before start.
                    speakTask = synthesizer.SpeakSsmlAsync(ssml);
                    _speakStarted = true;
                }
            }

            SynthesizerCallResult result = await speakTask.ConfigureAwait(false);
            if (result.Completed)
            {
                lock (_sync)
                {
                    if (generation == _activeGeneration)
                    {
                        _backgroundReconnectSuppressed = false;
                    }
                }

                return (new SpeechChunkResult(SpeechSynthesisOutcome.Completed, result.AudioData), false, generation);
            }

            bool stopWasRequested;
            lock (_sync)
            {
                stopWasRequested = _speakCallStopRequested || (_stopRequested && generation == _activeGeneration);
            }

            if (result.Canceled && (cancellationToken.IsCancellationRequested || stopWasRequested))
            {
                return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, generation);
            }

            SpeechSynthesisOutcome outcome = ClassifyFailure(result);
            bool isNonTransient = IsNonTransientAlert(outcome);
            bool canceledDuringFailure = false;
            bool failoverToNext = false;
            string? nextResourceName = null;
            CancellationTokenSource? delayCtsToCancelOnLatch = null;

            lock (_sync)
            {
                if (generation == _activeGeneration)
                {
                    _synthesizerNeedsReset = true;

                    if (_disposed || cancellationToken.IsCancellationRequested || _speakCallStopRequested)
                    {
                        canceledDuringFailure = true;
                    }
                    else if (isNonTransient)
                    {
                        if (resourceIndex == _activeResourceIndex
                            && _activeResourceIndex + 1 < _resources.Count)
                        {
                            _activeResourceIndex++;
                            nextResourceName = _resources[_activeResourceIndex].Name;
                            failoverToNext = true;
                        }
                        else if (resourceIndex == _activeResourceIndex)
                        {
                            _backgroundReconnectSuppressed = true;
                            delayCtsToCancelOnLatch = DetachReconnectDelayCtsLocked();
                        }
                    }
                }
            }

            CancelDelayCts(delayCtsToCancelOnLatch);

            if (canceledDuringFailure)
            {
                return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, generation);
            }

            if (failoverToNext)
            {
                _logger.Warn(
                    $"Azure Speech resource '{resourceName}' failed ({outcome}); failing over to '{nextResourceName}'. {result.CancellationSummary ?? string.Empty}".TrimEnd());
                return (new SpeechChunkResult(outcome), true, generation);
            }

            _logger.Error($"Azure Speech resource '{resourceName}' synthesis failed ({outcome}): {result.CancellationSummary ?? "Unknown error"}");
            return (new SpeechChunkResult(outcome), false, generation);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, generation);
        }
        catch (Exception ex)
        {
            bool stopWasRequested;
            lock (_sync)
            {
                stopWasRequested = _stopRequested && generation == _activeGeneration;
                if (!cancellationToken.IsCancellationRequested && !stopWasRequested && generation == _activeGeneration)
                {
                    _synthesizerNeedsReset = true;
                }
            }

            if (cancellationToken.IsCancellationRequested || stopWasRequested)
            {
                return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, generation);
            }

            _logger.Error($"Azure Speech resource '{resourceName}' synthesis threw an exception.", ex);
            return (new SpeechChunkResult(SpeechSynthesisOutcome.Failed), false, generation);
        }
    }

    public Task StopAsync()
    {
        lock (_sync)
        {
            if (_disposed || _activeGeneration == 0)
            {
                return Task.CompletedTask;
            }

            return RequestStopLocked(_activeGeneration);
        }
    }

    public void Dispose()
    {
        ISpeechSynthesizerAdapter? toDispose;
        CancellationTokenSource? delayCtsToCancel;
        TaskCompletionSource? stopSignal;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            delayCtsToCancel = DetachReconnectDelayCtsLocked();
            toDispose = DetachSynthesizerLocked();
            _synthesizerNeedsReset = false;
            stopSignal = _generationStopSignal;
            _generationStopSignal = null;
        }

        stopSignal?.TrySetResult();
        CancelDelayCts(delayCtsToCancel);

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        // Wait for any in-flight OpenConnection() call to finish before disposing the adapter.
        lock (_sdkStartLock)
        {
        }

        // Never start a fire-and-forget StopSpeakingAsync here; callers must drain before Dispose.
        DisposeAdapterSafe(toDispose);
        _disposeCts.Dispose();
    }

    private static IReadOnlyList<AzureSpeechResourceConfig> ValidateResources(AzureSpeechConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Resources is null || config.Resources.Count == 0)
        {
            throw new ArgumentException("AzureSpeechConfig must contain at least one resource.", nameof(config));
        }

        return config.Resources;
    }

    private static Func<int, ISpeechSynthesizerAdapter> CreateFactory(AzureSpeechConfig config)
    {
        IReadOnlyList<AzureSpeechResourceConfig> resources = ValidateResources(config);

        // Eagerly validate SDK configuration creation for all resources so reload fails cleanly before mutating live state.
        var speechConfigs = new SpeechConfig[resources.Count];
        for (int i = 0; i < resources.Count; i++)
        {
            speechConfigs[i] = SpeechConfig.FromSubscription(resources[i].Key, resources[i].Region);
        }

        return index => new AzureSpeechSynthesizerAdapter(speechConfigs[index]);
    }

    private Task<ISpeechSynthesizerAdapter?> GetOrStartCreateSynthesizerTaskLocked(int resourceIndex)
    {
        if (_synthesizer is not null && _synthesizerResourceIndex == resourceIndex)
        {
            return Task.FromResult<ISpeechSynthesizerAdapter?>(_synthesizer);
        }

        if (_createSynthesizerTask is not null
            && !_createSynthesizerTask.IsCompleted
            && _createSynthesizerResourceIndex == resourceIndex)
        {
            return _createSynthesizerTask;
        }

        _createSynthesizerResourceIndex = resourceIndex;
        _createSynthesizerTask = Task.Run(() => CreateAndInstallSynthesizer(resourceIndex));
        return _createSynthesizerTask;
    }

    private ISpeechSynthesizerAdapter? CreateAndInstallSynthesizer(int resourceIndex)
    {
        ISpeechSynthesizerAdapter created;
        try
        {
            created = _synthesizerFactory(resourceIndex);
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed to create Azure Speech synthesizer for resource '{_resources[resourceIndex].Name}'.", ex);
            lock (_sync)
            {
                if (_createSynthesizerResourceIndex == resourceIndex)
                {
                    _createSynthesizerTask = null;
                }
            }

            return null;
        }

        bool installed = false;
        lock (_sync)
        {
            if (_createSynthesizerResourceIndex == resourceIndex)
            {
                _createSynthesizerTask = null;
            }

            if (!_disposed && _synthesizer is null && _activeResourceIndex == resourceIndex)
            {
                AttachSynthesizerLocked(created, resourceIndex);
                installed = true;
            }
        }

        if (!installed)
        {
            DisposeAdapterSafe(created);
            lock (_sync)
            {
                return !_disposed && _synthesizerResourceIndex == resourceIndex ? _synthesizer : null;
            }
        }

        return created;
    }

    private void AttachSynthesizerLocked(ISpeechSynthesizerAdapter adapter, int resourceIndex)
    {
        _synthesizer = adapter;
        _synthesizerResourceIndex = resourceIndex;
        _connectionState = ConnectionState.Disconnected;
        _hasConnectedBefore = false;
        _connectingTcs = null;

        Action connectedHandler = () => OnAdapterConnected(adapter);
        Action disconnectedHandler = () => OnAdapterDisconnected(adapter);
        _connectedHandler = connectedHandler;
        _disconnectedHandler = disconnectedHandler;

        adapter.Connected += connectedHandler;
        adapter.Disconnected += disconnectedHandler;
    }

    private ISpeechSynthesizerAdapter? DetachSynthesizerLocked()
    {
        ISpeechSynthesizerAdapter? current = _synthesizer;
        if (current is not null)
        {
            if (_connectedHandler is not null)
            {
                current.Connected -= _connectedHandler;
            }

            if (_disconnectedHandler is not null)
            {
                current.Disconnected -= _disconnectedHandler;
            }
        }

        _synthesizer = null;
        _synthesizerResourceIndex = -1;
        _connectedHandler = null;
        _disconnectedHandler = null;
        _connectionState = ConnectionState.Disconnected;
        _hasConnectedBefore = false;
        _connectingTcs?.TrySetResult();
        _connectingTcs = null;

        return current;
    }

    private void OnAdapterConnected(ISpeechSynthesizerAdapter adapter)
    {
        TaskCompletionSource? connectingTcs = null;

        lock (_sync)
        {
            if (_disposed || !ReferenceEquals(adapter, _synthesizer))
            {
                return;
            }

            _connectionState = ConnectionState.Connected;
            _hasConnectedBefore = true;
            _consecutiveFailedPreconnects = 0;
            _lastConnectedTimestamp = Stopwatch.GetTimestamp();
            connectingTcs = _connectingTcs;
            _connectingTcs = null;
        }

        connectingTcs?.TrySetResult();
    }

    private void OnAdapterDisconnected(ISpeechSynthesizerAdapter adapter)
    {
        CancellationTokenSource? previousDelayCts = null;
        TaskCompletionSource? connectingTcs = null;

        lock (_sync)
        {
            if (_disposed || !ReferenceEquals(adapter, _synthesizer))
            {
                return;
            }

            bool wasConnected = _connectionState == ConnectionState.Connected;
            _connectionState = ConnectionState.Disconnected;
            connectingTcs = _connectingTcs;
            _connectingTcs = null;

            // Do not start reconnecting while synthesis or StopSpeakingAsync is active;
            // record the disconnect so DrainStopAndCleanupAsync re-warms once drained.
            if (_inSpeakCall)
            {
                if (wasConnected || _hasConnectedBefore)
                {
                    _disconnectedDuringSpeak = true;
                }

                goto Finish;
            }

            if (!_hasConnectedBefore || _backgroundReconnectSuppressed)
            {
                goto Finish;
            }

            if (_idleReconnectsWithoutSpeech >= _maxIdleReconnectsWithoutSpeech)
            {
                _logger.Info("Idle WebSocket closed after maximum background reconnects without speech; deferring reconnect until next utterance.");
                goto Finish;
            }

            TimeSpan delay;
            if (wasConnected && Stopwatch.GetElapsedTime(_lastConnectedTimestamp) < _stableConnectionThreshold)
            {
                _consecutiveRapidDisconnects++;
                if (_consecutiveRapidDisconnects > _maxConsecutiveRapidDisconnects)
                {
                    _logger.Warn("Suppressing background auto-reconnect after consecutive rapid disconnects; will reconnect on next utterance.");
                    goto Finish;
                }

                int multiplier = 1 << (_consecutiveRapidDisconnects - 1);
                delay = TimeSpan.FromMilliseconds(_idleReconnectBaseDelay.TotalMilliseconds * multiplier);
            }
            else
            {
                _consecutiveRapidDisconnects = 0;
                delay = _idleReconnectBaseDelay;
            }

            _idleReconnectsWithoutSpeech++;
            previousDelayCts = SchedulePreconnectLocked(delay, isIdleReconnect: true);
        }

    Finish:
        connectingTcs?.TrySetResult();
        CancelDelayCts(previousDelayCts);
    }

    private CancellationTokenSource? SchedulePreconnectLocked(TimeSpan delay, bool isIdleReconnect)
    {
        if (_disposed || _inSpeakCall || _backgroundReconnectSuppressed)
        {
            return null;
        }

        CancellationTokenSource? previousDelayCts = DetachReconnectDelayCtsLocked();

        CancellationTokenSource delayCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        _reconnectDelayCts = delayCts;

        _ = Task.Run(() => RunPreconnectAsync(delay, delayCts, isIdleReconnect));
        return previousDelayCts;
    }

    private async Task RunPreconnectAsync(TimeSpan delay, CancellationTokenSource delayCts, bool isIdleReconnect)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, delayCts.Token).ConfigureAwait(false);
            }

            if (delayCts.IsCancellationRequested)
            {
                return;
            }

            Task<ISpeechSynthesizerAdapter?>? createTask = null;
            ISpeechSynthesizerAdapter? existingSynthesizer;
            int resourceIndex;

            lock (_sync)
            {
                if (_disposed || _inSpeakCall || _backgroundReconnectSuppressed || delayCts.IsCancellationRequested)
                {
                    return;
                }

                if (_connectionState != ConnectionState.Disconnected)
                {
                    return;
                }

                resourceIndex = _activeResourceIndex;
                existingSynthesizer = _synthesizerResourceIndex == resourceIndex ? _synthesizer : null;
                if (existingSynthesizer is null)
                {
                    createTask = GetOrStartCreateSynthesizerTaskLocked(resourceIndex);
                }
            }

            ISpeechSynthesizerAdapter? adapter = existingSynthesizer;
            if (adapter is null)
            {
                adapter = await createTask!.ConfigureAwait(false);
                if (adapter is null)
                {
                    return;
                }
            }

            _beforeOpenConnectionHook?.Invoke();

            TaskCompletionSource? connectingTcs = null;
            Exception? openException = null;

            lock (_sdkStartLock)
            {
                lock (_sync)
                {
                    if (_disposed
                        || _inSpeakCall
                        || _backgroundReconnectSuppressed
                        || delayCts.IsCancellationRequested
                        || resourceIndex != _activeResourceIndex
                        || !ReferenceEquals(adapter, _synthesizer)
                        || _connectionState != ConnectionState.Disconnected)
                    {
                        return;
                    }

                    connectingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _connectingTcs = connectingTcs;
                    _connectingStartedTimestamp = Stopwatch.GetTimestamp();
                    _connectionState = ConnectionState.Connecting;
                }

                try
                {
                    adapter.OpenConnection();
                }
                catch (Exception ex)
                {
                    openException = ex;
                }
            }

            if (openException is not null)
            {
                _logger.Warn($"Background Azure Speech {(isIdleReconnect ? "reconnect" : "pre-connect")} failed: {openException.Message}");
                HandleFailedPreconnectAttempt(adapter, connectingTcs!, delayCts);
                return;
            }

            // Watchdog: if OpenConnection produces neither Connected nor Disconnected within the attempt window,
            // clear stale Connecting state and schedule bounded retry with backoff.
            if (!connectingTcs!.Task.IsCompleted)
            {
                try
                {
                    await connectingTcs.Task.WaitAsync(_preconnectJoinTimeout, delayCts.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _logger.Warn($"Background Azure Speech {(isIdleReconnect ? "reconnect" : "pre-connect")} timed out waiting for WebSocket connection.");
                    HandleFailedPreconnectAttempt(adapter, connectingTcs, delayCts);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on dispose or when superseded by speech or another reconnect.
        }
        catch (Exception ex)
        {
            _logger.Warn($"Background Azure Speech pre-connect task failed: {ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_reconnectDelayCts, delayCts))
                {
                    _reconnectDelayCts = null;
                }
            }

            delayCts.Dispose();
        }
    }

    private void HandleFailedPreconnectAttempt(
        ISpeechSynthesizerAdapter adapter,
        TaskCompletionSource attemptTcs,
        CancellationTokenSource currentDelayCts)
    {
        CancellationTokenSource? previousDelayCts = null;
        bool shouldCompleteTcs = false;

        lock (_sync)
        {
            if (ReferenceEquals(adapter, _synthesizer) && ReferenceEquals(_connectingTcs, attemptTcs))
            {
                _connectionState = ConnectionState.Disconnected;
                _connectingTcs = null;
                shouldCompleteTcs = true;
            }

            if (_disposed
                || _inSpeakCall
                || _backgroundReconnectSuppressed
                || currentDelayCts.IsCancellationRequested
                || !ReferenceEquals(adapter, _synthesizer))
            {
                goto Finish;
            }

            if (_idleReconnectsWithoutSpeech >= _maxIdleReconnectsWithoutSpeech)
            {
                goto Finish;
            }

            _consecutiveFailedPreconnects++;
            if (_consecutiveFailedPreconnects > _maxConsecutiveRapidDisconnects)
            {
                _logger.Warn("Suppressing background pre-connect after consecutive failed attempts; will connect on next utterance.");
                goto Finish;
            }

            int multiplier = 1 << (_consecutiveFailedPreconnects - 1);
            TimeSpan backoff = TimeSpan.FromMilliseconds(_idleReconnectBaseDelay.TotalMilliseconds * multiplier);
            _idleReconnectsWithoutSpeech++;
            previousDelayCts = SchedulePreconnectLocked(backoff, isIdleReconnect: true);
        }

    Finish:
        if (shouldCompleteTcs)
        {
            attemptTcs.TrySetResult();
        }

        if (!ReferenceEquals(previousDelayCts, currentDelayCts))
        {
            CancelDelayCts(previousDelayCts);
        }
    }

    private static async Task<bool> WaitForPreconnectJoinAsync(
        Task connectingTask,
        Task stopSignalTask,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (connectingTask.IsCompleted || stopSignalTask.IsCompleted || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            Task completed = await Task.WhenAny(connectingTask, stopSignalTask)
                .WaitAsync(timeout, cancellationToken)
                .ConfigureAwait(false);
            _ = completed;
            return false;
        }
        catch (TimeoutException)
        {
            // Pre-connect did not finish within the join window; proceed directly to synthesis.
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller canceled; SpeakSsmlAsync will observe cancellation and return CanceledByUser.
            return false;
        }
    }

    private CancellationTokenSource? DetachReconnectDelayCtsLocked()
    {
        CancellationTokenSource? current = _reconnectDelayCts;
        _reconnectDelayCts = null;
        return current;
    }

    private static void CancelDelayCts(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private Task RequestStopForGeneration(long targetGeneration)
    {
        lock (_sync)
        {
            return RequestStopLocked(targetGeneration);
        }
    }

    private Task RequestStopLocked(long targetGeneration)
    {
        if (_disposed || targetGeneration != _activeGeneration)
        {
            return Task.CompletedTask;
        }

        _stopRequested = true;
        if (_inSpeakCall)
        {
            _speakCallStopRequested = true;
        }

        _generationStopSignal?.TrySetResult();

        if (!_speakStarted || _synthesizer is null)
        {
            return Task.CompletedTask;
        }

        if (_inFlightStopTask is null)
        {
            _stopDispatchedInGeneration = true;
            ISpeechSynthesizerAdapter synthesizer = _synthesizer;
            _inFlightStopTask = InvokeStopSafeAsync(synthesizer);
        }

        return _inFlightStopTask;
    }

    private async Task InvokeStopSafeAsync(ISpeechSynthesizerAdapter synthesizer)
    {
        try
        {
            await synthesizer.StopSpeakingAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error("Azure Speech StopSpeakingAsync failed.", ex);
        }
    }

    private async Task DrainStopAndCleanupAsync(long generation, bool keepInSpeakCall)
    {
        ISpeechSynthesizerAdapter? faultedToDispose = null;
        CancellationTokenSource? previousDelayCts = null;

        while (true)
        {
            Task? pendingStop = null;

            lock (_sync)
            {
                if (generation == 0)
                {
                    if (!keepInSpeakCall)
                    {
                        _inSpeakCall = false;
                        _speakCallStopRequested = false;
                    }

                    break;
                }

                if (generation != _activeGeneration)
                {
                    if (!keepInSpeakCall)
                    {
                        _inSpeakCall = false;
                        _speakCallStopRequested = false;
                    }

                    break;
                }

                if (_inFlightStopTask is not null && !_inFlightStopTask.IsCompleted)
                {
                    pendingStop = _inFlightStopTask;
                }
                else
                {
                    bool shouldRewarm = _stopDispatchedInGeneration || _disconnectedDuringSpeak;
                    _speakStarted = false;
                    _inFlightStopTask = null;
                    _generationStopSignal = null;
                    _stopDispatchedInGeneration = false;
                    _disconnectedDuringSpeak = false;

                    if (!keepInSpeakCall)
                    {
                        _inSpeakCall = false;
                        _speakCallStopRequested = false;
                    }

                    if (_synthesizerNeedsReset && _synthesizer is not null)
                    {
                        faultedToDispose = DetachSynthesizerLocked();
                        _synthesizerNeedsReset = false;
                    }
                    else if (!keepInSpeakCall
                        && !_disposed
                        && !_backgroundReconnectSuppressed
                        && shouldRewarm
                        && _synthesizer is not null
                        && _connectionState == ConnectionState.Disconnected)
                    {
                        // Re-warm immediately when an SDK stop or mid-speak disconnect left the socket closed.
                        previousDelayCts = SchedulePreconnectLocked(TimeSpan.Zero, isIdleReconnect: false);
                    }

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
                    _logger.Error("Awaiting Azure Speech stop task failed.", ex);
                }
            }
        }

        CancelDelayCts(previousDelayCts);
        DisposeAdapterSafe(faultedToDispose);
    }

    internal static SpeechSynthesisOutcome ClassifyFailure(SynthesizerCallResult result)
    {
        if (result.CancellationReason != CancellationReason.Error)
        {
            return SpeechSynthesisOutcome.Failed;
        }

        if (result.ErrorCode == CancellationErrorCode.Forbidden)
        {
            return SpeechSynthesisOutcome.QuotaExceeded;
        }

        if (IsExplicitQuotaExhaustionDetails(result.ErrorDetails))
        {
            return SpeechSynthesisOutcome.QuotaExceeded;
        }

        if (result.ErrorCode == CancellationErrorCode.AuthenticationFailure)
        {
            if (result.ErrorDetails is not null
                && result.ErrorDetails.Contains("(403)", StringComparison.Ordinal))
            {
                return SpeechSynthesisOutcome.QuotaOrAccessDenied;
            }

            return SpeechSynthesisOutcome.AuthenticationError;
        }

        if (result.ErrorCode == CancellationErrorCode.TooManyRequests)
        {
            return SpeechSynthesisOutcome.RateOrQuotaLimited;
        }

        return SpeechSynthesisOutcome.Failed;
    }

    private static bool IsExplicitQuotaExhaustionDetails(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return false;
        }

        // Exclude concurrency-limit messages so they map to RateOrQuotaLimited/Failed rather than monthly quota exhaustion.
        if (details.Contains("concurrent", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return details.Contains("out of call volume quota", StringComparison.OrdinalIgnoreCase)
            || details.Contains("ran out of quota", StringComparison.OrdinalIgnoreCase)
            || details.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNonTransientAlert(SpeechSynthesisOutcome outcome)
    {
        return outcome is SpeechSynthesisOutcome.QuotaExceeded
            or SpeechSynthesisOutcome.QuotaOrAccessDenied
            or SpeechSynthesisOutcome.AuthenticationError
            or SpeechSynthesisOutcome.RateOrQuotaLimited;
    }

    private void DisposeAdapterSafe(ISpeechSynthesizerAdapter? adapter)
    {
        if (adapter is null)
        {
            return;
        }

        try
        {
            adapter.Dispose();
        }
        catch (Exception ex)
        {
            _logger.Error("Disposing Azure Speech synthesizer failed.", ex);
        }
    }

    private enum ConnectionState
    {
        Disconnected = 0,
        Connecting = 1,
        Connected = 2,
    }
}
