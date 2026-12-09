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

public sealed class AzureSpeechEngine : ISpeechEngine, IUnexpectedExceptionSource
{
    private static readonly TimeSpan DefaultPreconnectJoinTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultIdleReconnectBaseDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultStableConnectionThreshold = TimeSpan.FromSeconds(15);
    private const int DefaultMaxConsecutiveRapidDisconnects = 3;
    private const int DefaultMaxIdleReconnectsWithoutSpeech = 12;

    private readonly IReadOnlyList<AzureSpeechResourceConfig> _resources;
    private readonly Func<int, ISpeechSynthesizerAdapter> _synthesizerFactory;
    private readonly Func<int, int> _nextRandomIndex;
    private readonly IAppLogger _logger;
    private readonly Action? _beforeStartHook;
    private readonly Action? _beforeOpenConnectionHook;
    private readonly TimeSpan _preconnectJoinTimeout;
    private readonly TimeSpan _idleReconnectBaseDelay;
    private readonly TimeSpan _stableConnectionThreshold;
    private readonly int _maxConsecutiveRapidDisconnects;
    private readonly int _maxIdleReconnectsWithoutSpeech;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<int> _candidateResourceIndices;
    private readonly Dictionary<int, ResourceSlot> _slots = new(2);
    private readonly HashSet<Task> _pendingSlotDisposals = [];

    private int _currentResourceIndex = -1;
    private int _nextResourceIndex = -1;
    private bool _backgroundPreconnectEnabled;
    private SpeechSynthesisOutcome? _lastExhaustedOutcome;
    private bool _disposed;
    private bool _inSpeakCall;
    private bool _speakCallStopRequested;
    private bool _stopDispatchedInGeneration;
    private long _activeGeneration;
    private bool _speakStarted;
    private bool _stopRequested;
    private ResourceSlot? _activeSpeakSlot;
    private ISpeechSynthesizerAdapter? _activeSpeakAdapter;
    private TaskCompletionSource? _generationStopSignal;
    private Task? _inFlightStopTask;

    public AzureSpeechEngine(AzureSpeechConfig config, IAppLogger logger)
        : this(
            ValidateResources(config),
            CreateFactory(config),
            logger,
            nextRandomIndex: null,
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
            nextRandomIndex: null,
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
        Func<int, int>? nextRandomIndex = null,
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
        _nextRandomIndex = nextRandomIndex ?? (static count => Random.Shared.Next(count));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _beforeStartHook = beforeStartHook;
        _beforeOpenConnectionHook = beforeOpenConnectionHook;
        _preconnectJoinTimeout = preconnectJoinTimeout ?? DefaultPreconnectJoinTimeout;
        _idleReconnectBaseDelay = idleReconnectBaseDelay ?? DefaultIdleReconnectBaseDelay;
        _stableConnectionThreshold = stableConnectionThreshold ?? DefaultStableConnectionThreshold;
        _maxConsecutiveRapidDisconnects = maxConsecutiveRapidDisconnects;
        _maxIdleReconnectsWithoutSpeech = maxIdleReconnectsWithoutSpeech;

        _candidateResourceIndices = new List<int>(resources.Count);
        for (int i = 0; i < resources.Count; i++)
        {
            _candidateResourceIndices.Add(i);
        }

        _nextResourceIndex = PickRandomCandidateLocked();
    }

    public event Action<string, Exception>? UnexpectedExceptionOccurred;

    public int TotalResourceCount => _resources.Count;

    public int AvailableResourceCount
    {
        get
        {
            lock (_sync)
            {
                return _candidateResourceIndices.Count;
            }
        }
    }

    internal int ActiveSlotCount
    {
        get
        {
            lock (_sync)
            {
                return _slots.Count;
            }
        }
    }

    internal int PendingSlotDisposalCount
    {
        get
        {
            lock (_sync)
            {
                return _pendingSlotDisposals.Count;
            }
        }
    }

    public void Preconnect()
    {
        var cleanups = new List<DetachedSlotCleanup>();
        int currentToPreconnect = -1;
        int nextToPreconnect = -1;

        lock (_sync)
        {
            if (_disposed || _candidateResourceIndices.Count == 0)
            {
                return;
            }

            _backgroundPreconnectEnabled = true;

            if (_nextResourceIndex < 0 || !_candidateResourceIndices.Contains(_nextResourceIndex))
            {
                _nextResourceIndex = PickRandomCandidateLocked();
            }

            ReconcileDesiredSlotsLocked(cleanups, excludedSlot: _activeSpeakSlot);

            if (_currentResourceIndex >= 0 && _candidateResourceIndices.Contains(_currentResourceIndex))
            {
                currentToPreconnect = _currentResourceIndex;
            }

            nextToPreconnect = _nextResourceIndex;
        }

        // Complete synchronous evictions and register any async disposals BEFORE scheduling
        // replacement preconnects so live adapters never exceed 2.
        ExecuteSlotCleanups(cleanups, allowAsyncWaitForSdkStart: true);
        SchedulePreconnectForDesiredResources(currentToPreconnect, nextToPreconnect);
    }

    public void BeginUtterance()
    {
        var cleanups = new List<DetachedSlotCleanup>();
        int nextToPreconnect = -1;

        lock (_sync)
        {
            if (_disposed || _inSpeakCall || _candidateResourceIndices.Count == 0)
            {
                return;
            }

            nextToPreconnect = AdvanceSelectionForNewUtteranceLocked(cleanups);
        }

        ExecuteSlotCleanups(cleanups, allowAsyncWaitForSdkStart: true);
        if (nextToPreconnect >= 0)
        {
            SchedulePreconnectForDesiredResources(currentResourceIndex: -1, nextResourceIndex: nextToPreconnect);
        }
    }

    public async Task<SpeechChunkResult> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken)
    {
        var cleanups = new List<DetachedSlotCleanup>();
        int nextToPreconnect = -1;
        SpeechSynthesisOutcome? immediateExhaustedOutcome = null;

        lock (_sync)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                return new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser);
            }

            if (_candidateResourceIndices.Count == 0)
            {
                immediateExhaustedOutcome = _lastExhaustedOutcome ?? SpeechSynthesisOutcome.Failed;
            }
            else
            {
                if (_currentResourceIndex < 0 || !_candidateResourceIndices.Contains(_currentResourceIndex))
                {
                    nextToPreconnect = AdvanceSelectionForNewUtteranceLocked(cleanups);
                }

                _inSpeakCall = true;
                _speakCallStopRequested = false;
            }
        }

        ExecuteSlotCleanups(cleanups, allowAsyncWaitForSdkStart: true);
        if (nextToPreconnect >= 0)
        {
            SchedulePreconnectForDesiredResources(currentResourceIndex: -1, nextResourceIndex: nextToPreconnect);
        }

        if (immediateExhaustedOutcome.HasValue)
        {
            return new SpeechChunkResult(immediateExhaustedOutcome.Value);
        }

        long lastGeneration = 0;
        ResourceSlot? lastSlot = null;

        try
        {
            while (true)
            {
                (SpeechChunkResult result, bool shouldFailover, int failoverNextToPreconnect, long generation, ResourceSlot? slot) =
                    await SpeakAttemptAsync(ssml, cancellationToken).ConfigureAwait(false);
                lastGeneration = generation;
                lastSlot = slot;

                if (!shouldFailover)
                {
                    return result;
                }

                // Drain and dispose the failed slot BEFORE opening the replacement next slot.
                await DrainStopAndCleanupAsync(generation, slot, keepInSpeakCall: true).ConfigureAwait(false);
                if (failoverNextToPreconnect >= 0)
                {
                    SchedulePreconnectForDesiredResources(currentResourceIndex: -1, nextResourceIndex: failoverNextToPreconnect);
                }
            }
        }
        finally
        {
            await DrainStopAndCleanupAsync(lastGeneration, lastSlot, keepInSpeakCall: false).ConfigureAwait(false);
        }
    }

    private async Task<(SpeechChunkResult Result, bool ShouldFailover, int FailoverNextToPreconnect, long Generation, ResourceSlot? Slot)> SpeakAttemptAsync(
        string ssml,
        CancellationToken cancellationToken)
    {
        DetachedSlotCleanup? resetCleanup = null;
        CancellationTokenSource? slotDelayCts = null;
        Task<ISpeechSynthesizerAdapter?>? createTask;
        ISpeechSynthesizerAdapter? existingSynthesizer;
        ResourceSlot slot;
        int resourceIndex;
        string resourceName;
        long generation;
        TaskCompletionSource generationStopSignal;

        lock (_sync)
        {
            if (_disposed || cancellationToken.IsCancellationRequested || _speakCallStopRequested)
            {
                return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, -1, 0, null);
            }

            if (_candidateResourceIndices.Count == 0
                || _currentResourceIndex < 0
                || !_candidateResourceIndices.Contains(_currentResourceIndex))
            {
                return (new SpeechChunkResult(_lastExhaustedOutcome ?? SpeechSynthesisOutcome.Failed), false, -1, 0, null);
            }

            resourceIndex = _currentResourceIndex;
            resourceName = _resources[resourceIndex].Name;

            slot = GetOrCreateSlotLocked(resourceIndex);
            if (slot.NeedsReset)
            {
                _slots.Remove(resourceIndex);
                resetCleanup = DetachSlotLocked(slot);
                slot = GetOrCreateSlotLocked(resourceIndex);
            }

            slotDelayCts = DetachSlotReconnectDelayCtsLocked(slot);
            slot.IsInSpeakCall = true;
            slot.DisconnectedDuringSpeak = false;
            slot.ConsecutiveRapidDisconnects = 0;
            slot.ConsecutiveFailedPreconnects = 0;
            slot.IdleReconnectsWithoutSpeech = 0;

            _activeSpeakSlot = slot;
            _activeSpeakAdapter = null;
            _stopDispatchedInGeneration = false;
            generation = ++_activeGeneration;
            _speakStarted = false;
            _stopRequested = false;
            _inFlightStopTask = null;
            generationStopSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _generationStopSignal = generationStopSignal;

            existingSynthesizer = slot.Adapter;
            createTask = existingSynthesizer is null ? GetOrStartCreateSynthesizerTaskLocked(slot) : null;
        }

        CancelDelayCts(slotDelayCts);
        if (resetCleanup.HasValue)
        {
            ExecuteSlotCleanup(resetCleanup.Value, allowAsyncWaitForSdkStart: true);
        }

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
                        canceled = _disposed
                            || cancellationToken.IsCancellationRequested
                            || _speakCallStopRequested
                            || (_stopRequested && generation == _activeGeneration);
                    }

                    return (new SpeechChunkResult(canceled ? SpeechSynthesisOutcome.CanceledByUser : SpeechSynthesisOutcome.Failed), false, -1, generation, slot);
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
                    && !slot.IsDetached
                    && generation == _activeGeneration
                    && ReferenceEquals(synthesizer, slot.Adapter)
                    && slot.ConnectionState == ConnectionState.Connecting
                    && slot.ConnectingTcs is not null)
                {
                    TimeSpan elapsed = Stopwatch.GetElapsedTime(slot.ConnectingStartedTimestamp);
                    if (elapsed < _preconnectJoinTimeout)
                    {
                        connectingWaitTask = slot.ConnectingTcs.Task;
                        remainingJoinBudget = _preconnectJoinTimeout - elapsed;
                    }
                    else
                    {
                        staleConnectingTcs = slot.ConnectingTcs;
                        slot.ConnectingTcs = null;
                        slot.ConnectionState = ConnectionState.Disconnected;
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
                        if (!slot.IsDetached
                            && ReferenceEquals(synthesizer, slot.Adapter)
                            && slot.ConnectionState == ConnectionState.Connecting
                            && slot.ConnectingTcs is not null
                            && ReferenceEquals(slot.ConnectingTcs.Task, connectingWaitTask))
                        {
                            timedOutTcs = slot.ConnectingTcs;
                            slot.ConnectingTcs = null;
                            slot.ConnectionState = ConnectionState.Disconnected;
                        }
                    }

                    timedOutTcs?.TrySetResult();
                }
            }

            _beforeStartHook?.Invoke();

            Task<SynthesizerCallResult> speakTask;
            lock (slot.SdkStartLock)
            {
                lock (_sync)
                {
                    if (_disposed
                        || slot.IsDetached
                        || generation != _activeGeneration
                        || cancellationToken.IsCancellationRequested
                        || _speakCallStopRequested
                        || _stopRequested)
                    {
                        return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, -1, generation, slot);
                    }

                    // Initiate SDK synthesis under slot.SdkStartLock -> _sync so neither a delayed
                    // background OpenConnection nor RequestStop can interleave before start.
                    speakTask = synthesizer.SpeakSsmlAsync(ssml);
                    _activeSpeakAdapter = synthesizer;
                    _speakStarted = true;
                }
            }

            SynthesizerCallResult result = await speakTask.ConfigureAwait(false);
            if (result.Completed)
            {
                return (new SpeechChunkResult(SpeechSynthesisOutcome.Completed, result.AudioData), false, -1, generation, slot);
            }

            bool stopWasRequested;
            lock (_sync)
            {
                stopWasRequested = _speakCallStopRequested || (_stopRequested && generation == _activeGeneration);
            }

            if (result.Canceled && (cancellationToken.IsCancellationRequested || stopWasRequested))
            {
                return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, -1, generation, slot);
            }

            SpeechSynthesisOutcome outcome = ClassifyFailure(result);
            bool isNonTransient = IsNonTransientAlert(outcome);
            bool canceledDuringFailure = false;
            bool failoverToNext = false;
            int failoverNextToPreconnect = -1;
            string? nextResourceName = null;
            int remainingAfterFailure = 0;
            var failoverCleanups = new List<DetachedSlotCleanup>();

            lock (_sync)
            {
                if (generation == _activeGeneration)
                {
                    slot.NeedsReset = true;

                    if (_disposed || cancellationToken.IsCancellationRequested || _speakCallStopRequested)
                    {
                        canceledDuringFailure = true;
                    }
                    else if (isNonTransient)
                    {
                        _candidateResourceIndices.Remove(resourceIndex);
                        remainingAfterFailure = _candidateResourceIndices.Count;

                        if (_slots.TryGetValue(resourceIndex, out ResourceSlot? mapped) && ReferenceEquals(mapped, slot))
                        {
                            _slots.Remove(resourceIndex);
                        }

                        slot.IsDetached = true;

                        if (_candidateResourceIndices.Count > 0)
                        {
                            failoverNextToPreconnect = AdvanceSelectionForNewUtteranceLocked(failoverCleanups, excludedSlot: slot);
                            nextResourceName = _resources[_currentResourceIndex].Name;
                            failoverToNext = true;
                        }
                        else
                        {
                            _currentResourceIndex = -1;
                            _nextResourceIndex = -1;
                            _lastExhaustedOutcome = outcome;
                            ReconcileDesiredSlotsLocked(failoverCleanups, excludedSlot: slot);
                        }
                    }
                }
            }

            ExecuteSlotCleanups(failoverCleanups, allowAsyncWaitForSdkStart: true);

            if (canceledDuringFailure)
            {
                return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, -1, generation, slot);
            }

            if (failoverToNext)
            {
                _logger.Warn(
                    $"Azure Speech resource '{resourceName}' failed ({outcome}) and was removed from the candidate pool ({remainingAfterFailure}/{_resources.Count} remaining); retrying with '{nextResourceName}'. {result.CancellationSummary ?? string.Empty}".TrimEnd());
                return (new SpeechChunkResult(outcome), true, failoverNextToPreconnect, generation, slot);
            }

            if (isNonTransient)
            {
                _logger.Error(
                    $"Azure Speech resource '{resourceName}' failed ({outcome}) and was removed; candidate pool is now empty (0/{_resources.Count}): {result.CancellationSummary ?? "Unknown error"}");
            }
            else
            {
                _logger.Error($"Azure Speech resource '{resourceName}' synthesis failed ({outcome}): {result.CancellationSummary ?? "Unknown error"}");
            }

            return (new SpeechChunkResult(outcome), false, -1, generation, slot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, -1, generation, slot);
        }
        catch (Exception ex)
        {
            bool stopWasRequested;
            lock (_sync)
            {
                stopWasRequested = _speakCallStopRequested || (_stopRequested && generation == _activeGeneration);
                if (!cancellationToken.IsCancellationRequested && !stopWasRequested && generation == _activeGeneration)
                {
                    slot.NeedsReset = true;
                }
            }

            if (cancellationToken.IsCancellationRequested || stopWasRequested)
            {
                return (new SpeechChunkResult(SpeechSynthesisOutcome.CanceledByUser), false, -1, generation, slot);
            }

            string message = $"Azure Speech resource '{resourceName}' synthesis threw an exception.";
            _logger.Error(message, ex);
            RaiseUnexpectedException(message, ex);
            return (new SpeechChunkResult(SpeechSynthesisOutcome.Failed), false, -1, generation, slot);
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
        List<DetachedSlotCleanup> cleanups;
        Task[] pendingDisposals;
        TaskCompletionSource? stopSignal;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cleanups = new List<DetachedSlotCleanup>(_slots.Count);
            foreach (ResourceSlot slot in _slots.Values)
            {
                cleanups.Add(DetachSlotLocked(slot));
            }

            _slots.Clear();
            pendingDisposals = _pendingSlotDisposals.ToArray();
            stopSignal = _generationStopSignal;
            _generationStopSignal = null;
        }

        stopSignal?.TrySetResult();

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        // Wait for any in-flight OpenConnection() call on each slot to finish before disposing its adapter.
        // Never start a fire-and-forget StopSpeakingAsync here; callers must drain before Dispose.
        ExecuteSlotCleanups(cleanups, allowAsyncWaitForSdkStart: false);

        if (pendingDisposals.Length > 0)
        {
            try
            {
                Task.WaitAll(pendingDisposals);
            }
            catch (AggregateException)
            {
            }
        }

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

    private int PickRandomCandidateLocked()
    {
        int count = _candidateResourceIndices.Count;
        if (count == 0)
        {
            return -1;
        }

        int choice = count == 1 ? 0 : _nextRandomIndex(count);
        if ((uint)choice >= (uint)count)
        {
            choice = ((choice % count) + count) % count;
        }

        return _candidateResourceIndices[choice];
    }

    private int AdvanceSelectionForNewUtteranceLocked(
        List<DetachedSlotCleanup> cleanups,
        ResourceSlot? excludedSlot = null)
    {
        if (_candidateResourceIndices.Count == 0)
        {
            _currentResourceIndex = -1;
            _nextResourceIndex = -1;
            ReconcileDesiredSlotsLocked(cleanups, excludedSlot);
            return -1;
        }

        _currentResourceIndex = _nextResourceIndex >= 0 && _candidateResourceIndices.Contains(_nextResourceIndex)
            ? _nextResourceIndex
            : PickRandomCandidateLocked();

        _nextResourceIndex = PickRandomCandidateLocked();

        ReconcileDesiredSlotsLocked(cleanups, excludedSlot);

        // Keep an existing slot for current untouched so warm/connecting sockets are reused seamlessly.
        _ = GetOrCreateSlotLocked(_currentResourceIndex);

        if (_nextResourceIndex != _currentResourceIndex)
        {
            _ = GetOrCreateSlotLocked(_nextResourceIndex);
            if (_backgroundPreconnectEnabled)
            {
                return _nextResourceIndex;
            }
        }

        return -1;
    }

    private void SchedulePreconnectForDesiredResources(int currentResourceIndex, int nextResourceIndex)
    {
        var delayCtsToCancel = new List<CancellationTokenSource>();
        var staleTcsToComplete = new List<TaskCompletionSource>();

        lock (_sync)
        {
            if (_disposed || _candidateResourceIndices.Count == 0)
            {
                return;
            }

            if (currentResourceIndex >= 0
                && currentResourceIndex == _currentResourceIndex
                && _candidateResourceIndices.Contains(currentResourceIndex))
            {
                EnsureSlotPreconnectedLocked(currentResourceIndex, resetCounters: true, delayCtsToCancel, staleTcsToComplete);
            }

            if (nextResourceIndex >= 0
                && nextResourceIndex == _nextResourceIndex
                && nextResourceIndex != currentResourceIndex
                && _candidateResourceIndices.Contains(nextResourceIndex))
            {
                EnsureSlotPreconnectedLocked(nextResourceIndex, resetCounters: true, delayCtsToCancel, staleTcsToComplete);
            }
        }

        CompleteTcsList(staleTcsToComplete);
        CancelDelayCtsList(delayCtsToCancel);
    }

    private void ReconcileDesiredSlotsLocked(
        List<DetachedSlotCleanup> cleanups,
        ResourceSlot? excludedSlot = null)
    {
        int desiredCurrent = _currentResourceIndex >= 0 && _candidateResourceIndices.Contains(_currentResourceIndex)
            ? _currentResourceIndex
            : -1;
        int desiredNext = _nextResourceIndex >= 0 && _candidateResourceIndices.Contains(_nextResourceIndex)
            ? _nextResourceIndex
            : -1;

        List<int>? indicesToRemove = null;
        foreach (KeyValuePair<int, ResourceSlot> entry in _slots)
        {
            if (ReferenceEquals(entry.Value, excludedSlot))
            {
                continue;
            }

            if (entry.Key != desiredCurrent && entry.Key != desiredNext)
            {
                indicesToRemove ??= [];
                indicesToRemove.Add(entry.Key);
            }
        }

        if (indicesToRemove is null)
        {
            return;
        }

        foreach (int index in indicesToRemove)
        {
            ResourceSlot evicted = _slots[index];
            _slots.Remove(index);
            cleanups.Add(DetachSlotLocked(evicted));
        }
    }

    private ResourceSlot GetOrCreateSlotLocked(int resourceIndex)
    {
        if (_slots.TryGetValue(resourceIndex, out ResourceSlot? existing))
        {
            return existing;
        }

        var created = new ResourceSlot(resourceIndex);
        _slots[resourceIndex] = created;
        return created;
    }

    private void EnsureSlotPreconnectedLocked(
        int resourceIndex,
        bool resetCounters,
        List<CancellationTokenSource> delayCtsToCancel,
        List<TaskCompletionSource> staleTcsToComplete)
    {
        if (_disposed || resourceIndex < 0 || !_candidateResourceIndices.Contains(resourceIndex))
        {
            return;
        }

        ResourceSlot slot = GetOrCreateSlotLocked(resourceIndex);
        if (slot.IsInSpeakCall)
        {
            return;
        }

        if (resetCounters)
        {
            slot.ConsecutiveRapidDisconnects = 0;
            slot.ConsecutiveFailedPreconnects = 0;
            slot.IdleReconnectsWithoutSpeech = 0;
        }

        if (slot.ConnectionState == ConnectionState.Connected)
        {
            return;
        }

        if (slot.ConnectionState == ConnectionState.Connecting
            && Stopwatch.GetElapsedTime(slot.ConnectingStartedTimestamp) < _preconnectJoinTimeout)
        {
            return;
        }

        if (slot.ConnectionState == ConnectionState.Connecting)
        {
            // Previous pre-connect attempt went stale without firing Connected; allow a fresh attempt.
            slot.ConnectionState = ConnectionState.Disconnected;
            if (slot.ConnectingTcs is not null)
            {
                staleTcsToComplete.Add(slot.ConnectingTcs);
                slot.ConnectingTcs = null;
            }
        }

        CancellationTokenSource? previousDelay = SchedulePreconnectForSlotLocked(slot, TimeSpan.Zero, isIdleReconnect: false);
        if (previousDelay is not null)
        {
            delayCtsToCancel.Add(previousDelay);
        }
    }

    private Task<ISpeechSynthesizerAdapter?> GetOrStartCreateSynthesizerTaskLocked(ResourceSlot slot)
    {
        if (slot.Adapter is not null)
        {
            return Task.FromResult<ISpeechSynthesizerAdapter?>(slot.Adapter);
        }

        if (slot.CreateTask is not null && !slot.CreateTask.IsCompleted)
        {
            return slot.CreateTask;
        }

        slot.CreateTask = Task.Run(() => CreateAndInstallSynthesizer(slot));
        return slot.CreateTask;
    }

    private ISpeechSynthesizerAdapter? CreateAndInstallSynthesizer(ResourceSlot slot)
    {
        ISpeechSynthesizerAdapter created;
        try
        {
            created = _synthesizerFactory(slot.ResourceIndex);
        }
        catch (Exception ex)
        {
            string message = $"Failed to create Azure Speech synthesizer for resource '{_resources[slot.ResourceIndex].Name}'.";
            _logger.Error(message, ex);
            RaiseUnexpectedException(message, ex);
            lock (_sync)
            {
                slot.CreateTask = null;
            }

            return null;
        }

        bool installed = false;
        lock (_sync)
        {
            slot.CreateTask = null;

            if (!_disposed && !slot.IsDetached && slot.Adapter is null)
            {
                AttachAdapterToSlotLocked(slot, created);
                installed = true;
            }
        }

        if (!installed)
        {
            DisposeAdapterSafe(created);
            lock (_sync)
            {
                return !_disposed && !slot.IsDetached ? slot.Adapter : null;
            }
        }

        return created;
    }

    private void AttachAdapterToSlotLocked(ResourceSlot slot, ISpeechSynthesizerAdapter adapter)
    {
        slot.Adapter = adapter;
        slot.ConnectionState = ConnectionState.Disconnected;
        slot.HasConnectedBefore = false;
        slot.ConnectingTcs = null;

        Action connectedHandler = () => OnAdapterConnected(slot, adapter);
        Action disconnectedHandler = () => OnAdapterDisconnected(slot, adapter);
        slot.ConnectedHandler = connectedHandler;
        slot.DisconnectedHandler = disconnectedHandler;

        adapter.Connected += connectedHandler;
        adapter.Disconnected += disconnectedHandler;
    }

    private DetachedSlotCleanup DetachSlotLocked(ResourceSlot slot)
    {
        slot.IsDetached = true;

        ISpeechSynthesizerAdapter? current = slot.Adapter;
        if (current is not null)
        {
            if (slot.ConnectedHandler is not null)
            {
                current.Connected -= slot.ConnectedHandler;
            }

            if (slot.DisconnectedHandler is not null)
            {
                current.Disconnected -= slot.DisconnectedHandler;
            }
        }

        slot.Adapter = null;
        slot.ConnectedHandler = null;
        slot.DisconnectedHandler = null;
        slot.ConnectionState = ConnectionState.Disconnected;
        slot.HasConnectedBefore = false;

        TaskCompletionSource? connectingTcs = slot.ConnectingTcs;
        slot.ConnectingTcs = null;

        CancellationTokenSource? delayCts = DetachSlotReconnectDelayCtsLocked(slot);

        return new DetachedSlotCleanup(slot, current, delayCts, connectingTcs);
    }

    private void ExecuteSlotCleanups(List<DetachedSlotCleanup> cleanups, bool allowAsyncWaitForSdkStart)
    {
        for (int i = 0; i < cleanups.Count; i++)
        {
            ExecuteSlotCleanup(cleanups[i], allowAsyncWaitForSdkStart);
        }
    }

    private void ExecuteSlotCleanup(DetachedSlotCleanup cleanup, bool allowAsyncWaitForSdkStart)
    {
        cleanup.ConnectingTcs?.TrySetResult();
        CancelDelayCts(cleanup.DelayCts);

        if (cleanup.Adapter is null)
        {
            return;
        }

        if (allowAsyncWaitForSdkStart)
        {
            if (Monitor.TryEnter(cleanup.Slot.SdkStartLock))
            {
                Monitor.Exit(cleanup.Slot.SdkStartLock);
                DisposeAdapterSafe(cleanup.Adapter);
                return;
            }

            // Slot is currently inside OpenConnection(); register completion atomically BEFORE
            // starting the worker so the worker can never finish and remove itself prior to Add().
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                _pendingSlotDisposals.Add(completion.Task);
            }

            _ = Task.Run(() =>
            {
                try
                {
                    lock (cleanup.Slot.SdkStartLock)
                    {
                    }

                    DisposeAdapterSafe(cleanup.Adapter);
                }
                finally
                {
                    lock (_sync)
                    {
                        _pendingSlotDisposals.Remove(completion.Task);
                    }

                    completion.TrySetResult();
                }
            });

            return;
        }

        lock (cleanup.Slot.SdkStartLock)
        {
        }

        DisposeAdapterSafe(cleanup.Adapter);
    }

    private void OnAdapterConnected(ResourceSlot slot, ISpeechSynthesizerAdapter adapter)
    {
        TaskCompletionSource? connectingTcs = null;

        lock (_sync)
        {
            if (_disposed || slot.IsDetached || !ReferenceEquals(adapter, slot.Adapter))
            {
                return;
            }

            slot.ConnectionState = ConnectionState.Connected;
            slot.HasConnectedBefore = true;
            slot.ConsecutiveFailedPreconnects = 0;
            slot.LastConnectedTimestamp = Stopwatch.GetTimestamp();
            connectingTcs = slot.ConnectingTcs;
            slot.ConnectingTcs = null;
        }

        connectingTcs?.TrySetResult();
    }

    private void OnAdapterDisconnected(ResourceSlot slot, ISpeechSynthesizerAdapter adapter)
    {
        CancellationTokenSource? previousDelayCts = null;
        TaskCompletionSource? connectingTcs = null;

        lock (_sync)
        {
            if (_disposed || slot.IsDetached || !ReferenceEquals(adapter, slot.Adapter))
            {
                return;
            }

            bool wasConnected = slot.ConnectionState == ConnectionState.Connected;
            slot.ConnectionState = ConnectionState.Disconnected;
            connectingTcs = slot.ConnectingTcs;
            slot.ConnectingTcs = null;

            // Do not start reconnecting this slot while synthesis or StopSpeakingAsync is active on it;
            // record the disconnect so DrainStopAndCleanupAsync re-warms once drained.
            if (slot.IsInSpeakCall)
            {
                if (wasConnected || slot.HasConnectedBefore)
                {
                    slot.DisconnectedDuringSpeak = true;
                }

                goto Finish;
            }

            if (!slot.HasConnectedBefore || _candidateResourceIndices.Count == 0)
            {
                goto Finish;
            }

            if (slot.IdleReconnectsWithoutSpeech >= _maxIdleReconnectsWithoutSpeech)
            {
                _logger.Info(
                    $"Idle WebSocket for '{_resources[slot.ResourceIndex].Name}' closed after maximum background reconnects without speech; deferring reconnect until next utterance.");
                goto Finish;
            }

            TimeSpan delay;
            if (wasConnected && Stopwatch.GetElapsedTime(slot.LastConnectedTimestamp) < _stableConnectionThreshold)
            {
                slot.ConsecutiveRapidDisconnects++;
                if (slot.ConsecutiveRapidDisconnects > _maxConsecutiveRapidDisconnects)
                {
                    _logger.Warn(
                        $"Suppressing background auto-reconnect for '{_resources[slot.ResourceIndex].Name}' after consecutive rapid disconnects; will reconnect on next utterance.");
                    goto Finish;
                }

                int multiplier = 1 << (slot.ConsecutiveRapidDisconnects - 1);
                delay = TimeSpan.FromMilliseconds(_idleReconnectBaseDelay.TotalMilliseconds * multiplier);
            }
            else
            {
                slot.ConsecutiveRapidDisconnects = 0;
                delay = _idleReconnectBaseDelay;
            }

            slot.IdleReconnectsWithoutSpeech++;
            previousDelayCts = SchedulePreconnectForSlotLocked(slot, delay, isIdleReconnect: true);
        }

    Finish:
        connectingTcs?.TrySetResult();
        CancelDelayCts(previousDelayCts);
    }

    private CancellationTokenSource? SchedulePreconnectForSlotLocked(ResourceSlot slot, TimeSpan delay, bool isIdleReconnect)
    {
        if (_disposed || slot.IsDetached || slot.IsInSpeakCall || _candidateResourceIndices.Count == 0)
        {
            return null;
        }

        if (!_slots.TryGetValue(slot.ResourceIndex, out ResourceSlot? mapped) || !ReferenceEquals(mapped, slot))
        {
            return null;
        }

        CancellationTokenSource? previousDelayCts = DetachSlotReconnectDelayCtsLocked(slot);

        CancellationTokenSource delayCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        slot.ReconnectDelayCts = delayCts;

        _ = Task.Run(() => RunPreconnectAsync(slot, delay, delayCts, isIdleReconnect));
        return previousDelayCts;
    }

    private async Task RunPreconnectAsync(ResourceSlot slot, TimeSpan delay, CancellationTokenSource delayCts, bool isIdleReconnect)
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

            // Wait for any evicted slot disposals to complete before creating/opening a replacement
            // adapter so total live adapters/connections never exceed 2.
            while (true)
            {
                Task[]? pendingDisposals;
                lock (_sync)
                {
                    if (_disposed
                        || slot.IsDetached
                        || slot.IsInSpeakCall
                        || _candidateResourceIndices.Count == 0
                        || delayCts.IsCancellationRequested)
                    {
                        return;
                    }

                    pendingDisposals = _pendingSlotDisposals.Count > 0
                        ? _pendingSlotDisposals.ToArray()
                        : null;
                }

                if (pendingDisposals is null)
                {
                    break;
                }

                await Task.WhenAll(pendingDisposals).WaitAsync(delayCts.Token).ConfigureAwait(false);
            }

            Task<ISpeechSynthesizerAdapter?>? createTask = null;
            ISpeechSynthesizerAdapter? existingSynthesizer;

            lock (_sync)
            {
                if (_disposed
                    || slot.IsDetached
                    || slot.IsInSpeakCall
                    || _candidateResourceIndices.Count == 0
                    || delayCts.IsCancellationRequested)
                {
                    return;
                }

                if (slot.ConnectionState != ConnectionState.Disconnected)
                {
                    return;
                }

                existingSynthesizer = slot.Adapter;
                if (existingSynthesizer is null)
                {
                    createTask = GetOrStartCreateSynthesizerTaskLocked(slot);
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

            lock (slot.SdkStartLock)
            {
                lock (_sync)
                {
                    if (_disposed
                        || slot.IsDetached
                        || slot.IsInSpeakCall
                        || _candidateResourceIndices.Count == 0
                        || delayCts.IsCancellationRequested
                        || !ReferenceEquals(adapter, slot.Adapter)
                        || slot.ConnectionState != ConnectionState.Disconnected)
                    {
                        return;
                    }

                    connectingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    slot.ConnectingTcs = connectingTcs;
                    slot.ConnectingStartedTimestamp = Stopwatch.GetTimestamp();
                    slot.ConnectionState = ConnectionState.Connecting;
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
                _logger.Warn(
                    $"Background Azure Speech {(isIdleReconnect ? "reconnect" : "pre-connect")} failed for '{_resources[slot.ResourceIndex].Name}': {openException.Message}");
                HandleFailedPreconnectAttempt(slot, adapter, connectingTcs!, delayCts);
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
                    _logger.Warn(
                        $"Background Azure Speech {(isIdleReconnect ? "reconnect" : "pre-connect")} timed out waiting for WebSocket connection on '{_resources[slot.ResourceIndex].Name}'.");
                    HandleFailedPreconnectAttempt(slot, adapter, connectingTcs, delayCts);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on dispose or when superseded by speech, slot eviction, or another reconnect.
        }
        catch (Exception ex)
        {
            _logger.Warn($"Background Azure Speech pre-connect task failed: {ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(slot.ReconnectDelayCts, delayCts))
                {
                    slot.ReconnectDelayCts = null;
                }
            }

            delayCts.Dispose();
        }
    }

    private void HandleFailedPreconnectAttempt(
        ResourceSlot slot,
        ISpeechSynthesizerAdapter adapter,
        TaskCompletionSource attemptTcs,
        CancellationTokenSource currentDelayCts)
    {
        CancellationTokenSource? previousDelayCts = null;
        bool shouldCompleteTcs = false;

        lock (_sync)
        {
            if (ReferenceEquals(adapter, slot.Adapter) && ReferenceEquals(slot.ConnectingTcs, attemptTcs))
            {
                slot.ConnectionState = ConnectionState.Disconnected;
                slot.ConnectingTcs = null;
                shouldCompleteTcs = true;
            }

            if (_disposed
                || slot.IsDetached
                || slot.IsInSpeakCall
                || _candidateResourceIndices.Count == 0
                || currentDelayCts.IsCancellationRequested
                || !ReferenceEquals(adapter, slot.Adapter))
            {
                goto Finish;
            }

            if (slot.IdleReconnectsWithoutSpeech >= _maxIdleReconnectsWithoutSpeech)
            {
                goto Finish;
            }

            slot.ConsecutiveFailedPreconnects++;
            if (slot.ConsecutiveFailedPreconnects > _maxConsecutiveRapidDisconnects)
            {
                _logger.Warn(
                    $"Suppressing background pre-connect for '{_resources[slot.ResourceIndex].Name}' after consecutive failed attempts; will connect on next utterance.");
                goto Finish;
            }

            int multiplier = 1 << (slot.ConsecutiveFailedPreconnects - 1);
            TimeSpan backoff = TimeSpan.FromMilliseconds(_idleReconnectBaseDelay.TotalMilliseconds * multiplier);
            slot.IdleReconnectsWithoutSpeech++;
            previousDelayCts = SchedulePreconnectForSlotLocked(slot, backoff, isIdleReconnect: true);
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

    private static CancellationTokenSource? DetachSlotReconnectDelayCtsLocked(ResourceSlot slot)
    {
        CancellationTokenSource? current = slot.ReconnectDelayCts;
        slot.ReconnectDelayCts = null;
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

    private static void CancelDelayCtsList(List<CancellationTokenSource> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            CancelDelayCts(list[i]);
        }
    }

    private static void CompleteTcsList(List<TaskCompletionSource> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            list[i].TrySetResult();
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

        if (!_speakStarted || _activeSpeakAdapter is null)
        {
            return Task.CompletedTask;
        }

        if (_inFlightStopTask is null)
        {
            _stopDispatchedInGeneration = true;
            ISpeechSynthesizerAdapter synthesizer = _activeSpeakAdapter;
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
            const string message = "Azure Speech StopSpeakingAsync failed.";
            _logger.Error(message, ex);
            RaiseUnexpectedException(message, ex);
        }
    }

    private async Task DrainStopAndCleanupAsync(long generation, ResourceSlot? slot, bool keepInSpeakCall)
    {
        DetachedSlotCleanup? faultedCleanup = null;
        CancellationTokenSource? previousDelayCts = null;

        while (true)
        {
            Task? pendingStop = null;

            lock (_sync)
            {
                if (generation == 0 || generation != _activeGeneration)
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
                    bool shouldRewarm = _stopDispatchedInGeneration || (slot?.DisconnectedDuringSpeak ?? false);
                    _speakStarted = false;
                    _inFlightStopTask = null;
                    _generationStopSignal = null;
                    _stopDispatchedInGeneration = false;
                    _activeSpeakSlot = null;
                    _activeSpeakAdapter = null;

                    if (slot is not null)
                    {
                        slot.IsInSpeakCall = false;
                        slot.DisconnectedDuringSpeak = false;
                    }

                    if (!keepInSpeakCall)
                    {
                        _inSpeakCall = false;
                        _speakCallStopRequested = false;
                    }

                    if (slot is not null && (slot.NeedsReset || slot.IsDetached))
                    {
                        if (_slots.TryGetValue(slot.ResourceIndex, out ResourceSlot? mapped) && ReferenceEquals(mapped, slot))
                        {
                            _slots.Remove(slot.ResourceIndex);
                        }

                        faultedCleanup = DetachSlotLocked(slot);
                        slot.NeedsReset = false;
                    }
                    else if (!keepInSpeakCall
                        && !_disposed
                        && _candidateResourceIndices.Count > 0
                        && shouldRewarm
                        && slot is not null
                        && !slot.IsDetached
                        && slot.Adapter is not null
                        && slot.ConnectionState == ConnectionState.Disconnected)
                    {
                        // Re-warm immediately when an SDK stop or mid-speak disconnect left the socket closed.
                        previousDelayCts = SchedulePreconnectForSlotLocked(slot, TimeSpan.Zero, isIdleReconnect: false);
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
        if (faultedCleanup.HasValue)
        {
            ExecuteSlotCleanup(faultedCleanup.Value, allowAsyncWaitForSdkStart: false);
        }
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
            const string message = "Disposing Azure Speech synthesizer failed.";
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

    private enum ConnectionState
    {
        Disconnected = 0,
        Connecting = 1,
        Connected = 2,
    }

    private sealed class ResourceSlot(int resourceIndex)
    {
        public int ResourceIndex { get; } = resourceIndex;
        public object SdkStartLock { get; } = new();
        public ISpeechSynthesizerAdapter? Adapter;
        public Action? ConnectedHandler;
        public Action? DisconnectedHandler;
        public Task<ISpeechSynthesizerAdapter?>? CreateTask;
        public ConnectionState ConnectionState = ConnectionState.Disconnected;
        public bool HasConnectedBefore;
        public long ConnectingStartedTimestamp;
        public long LastConnectedTimestamp;
        public TaskCompletionSource? ConnectingTcs;
        public CancellationTokenSource? ReconnectDelayCts;
        public int ConsecutiveRapidDisconnects;
        public int ConsecutiveFailedPreconnects;
        public int IdleReconnectsWithoutSpeech;
        public bool IsInSpeakCall;
        public bool DisconnectedDuringSpeak;
        public bool NeedsReset;
        public bool IsDetached;
    }

    private readonly record struct DetachedSlotCleanup(
        ResourceSlot Slot,
        ISpeechSynthesizerAdapter? Adapter,
        CancellationTokenSource? DelayCts,
        TaskCompletionSource? ConnectingTcs);
}
