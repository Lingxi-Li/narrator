using Microsoft.CognitiveServices.Speech;
using Microsoft.CognitiveServices.Speech.Audio;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Narrator.Core.Playback;

namespace Narrator.App.Speech;

internal readonly record struct SynthesizerCallResult(
    bool Completed,
    bool Canceled,
    string? CancellationSummary);

internal interface ISpeechSynthesizerAdapter : IDisposable
{
    Task<SynthesizerCallResult> SpeakSsmlAsync(string ssml);
    Task StopSpeakingAsync();
}

internal sealed class AzureSpeechSynthesizerAdapter : ISpeechSynthesizerAdapter
{
    private readonly AudioConfig _audioConfig;
    private readonly SpeechSynthesizer _synthesizer;
    private bool _disposed;

    public AzureSpeechSynthesizerAdapter(SpeechConfig speechConfig)
    {
        _audioConfig = AudioConfig.FromDefaultSpeakerOutput();
        try
        {
            _synthesizer = new SpeechSynthesizer(speechConfig, _audioConfig);
        }
        catch
        {
            _audioConfig.Dispose();
            throw;
        }
    }

    public async Task<SynthesizerCallResult> SpeakSsmlAsync(string ssml)
    {
        using SpeechSynthesisResult result = await _synthesizer.SpeakSsmlAsync(ssml).ConfigureAwait(false);
        if (result.Reason == ResultReason.SynthesizingAudioCompleted)
        {
            return new SynthesizerCallResult(Completed: true, Canceled: false, CancellationSummary: null);
        }

        if (result.Reason == ResultReason.Canceled)
        {
            SpeechSynthesisCancellationDetails details = SpeechSynthesisCancellationDetails.FromResult(result);
            string summary = $"Reason={details.Reason}, ErrorCode={details.ErrorCode}, Details={details.ErrorDetails}";
            return new SynthesizerCallResult(Completed: false, Canceled: true, CancellationSummary: summary);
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _synthesizer.Dispose();
        _audioConfig.Dispose();
    }
}

public sealed class AzureSpeechEngine : ISpeechEngine
{
    private readonly Func<ISpeechSynthesizerAdapter> _synthesizerFactory;
    private readonly IAppLogger _logger;
    private readonly Action? _beforeStartHook;
    private readonly object _sync = new();

    private ISpeechSynthesizerAdapter? _synthesizer;
    private bool _disposed;
    private bool _synthesizerNeedsReset;
    private long _activeGeneration;
    private bool _speakStarted;
    private bool _stopRequested;
    private Task? _inFlightStopTask;

    public AzureSpeechEngine(AzureSpeechConfig config, IAppLogger logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Eagerly validate SDK configuration creation so reload fails cleanly before mutating live state.
        SpeechConfig speechConfig = SpeechConfig.FromSubscription(config.Key, config.Region);
        _synthesizerFactory = () => new AzureSpeechSynthesizerAdapter(speechConfig);
    }

    internal AzureSpeechEngine(
        Func<ISpeechSynthesizerAdapter> synthesizerFactory,
        IAppLogger logger,
        Action? beforeStartHook = null)
    {
        _synthesizerFactory = synthesizerFactory ?? throw new ArgumentNullException(nameof(synthesizerFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _beforeStartHook = beforeStartHook;
    }

    public async Task<SpeechSynthesisOutcome> SpeakSsmlAsync(string ssml, CancellationToken cancellationToken)
    {
        ISpeechSynthesizerAdapter? adapterToDisposeBeforeStart = null;
        ISpeechSynthesizerAdapter? existingSynthesizer;
        long generation;

        lock (_sync)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                return SpeechSynthesisOutcome.CanceledByUser;
            }

            if (_synthesizerNeedsReset && _synthesizer is not null)
            {
                adapterToDisposeBeforeStart = _synthesizer;
                _synthesizer = null;
                _synthesizerNeedsReset = false;
            }

            existingSynthesizer = _synthesizer;
            generation = ++_activeGeneration;
            _speakStarted = false;
            _stopRequested = false;
            _inFlightStopTask = null;
        }

        DisposeAdapterSafe(adapterToDisposeBeforeStart);

        ISpeechSynthesizerAdapter synthesizer;
        if (existingSynthesizer is not null)
        {
            synthesizer = existingSynthesizer;
        }
        else
        {
            // Create the synthesizer outside _sync so native initialization never blocks stop callbacks.
            ISpeechSynthesizerAdapter created;
            try
            {
                created = _synthesizerFactory();
            }
            catch (Exception ex)
            {
                _logger.Error("Failed to create Azure Speech synthesizer.", ex);
                return SpeechSynthesisOutcome.Failed;
            }

            bool keepCreated = false;
            lock (_sync)
            {
                if (!_disposed && generation == _activeGeneration && !cancellationToken.IsCancellationRequested && !_stopRequested)
                {
                    _synthesizer = created;
                    keepCreated = true;
                }
            }

            if (!keepCreated)
            {
                DisposeAdapterSafe(created);
                return SpeechSynthesisOutcome.CanceledByUser;
            }

            synthesizer = created;
        }

        Task<SynthesizerCallResult>? speakTask = null;

        try
        {
            using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            {
                _ = RequestStopForGeneration(generation);
            });

            _beforeStartHook?.Invoke();

            lock (_sync)
            {
                if (_disposed
                    || generation != _activeGeneration
                    || cancellationToken.IsCancellationRequested
                    || _stopRequested)
                {
                    return SpeechSynthesisOutcome.CanceledByUser;
                }

                // Initiate SDK synthesis while holding _sync so RequestStop cannot interleave before start.
                speakTask = synthesizer.SpeakSsmlAsync(ssml);
                _speakStarted = true;
            }

            SynthesizerCallResult result = await speakTask.ConfigureAwait(false);
            if (result.Completed)
            {
                return SpeechSynthesisOutcome.Completed;
            }

            bool stopWasRequested;
            lock (_sync)
            {
                stopWasRequested = _stopRequested && generation == _activeGeneration;
            }

            if (result.Canceled && (cancellationToken.IsCancellationRequested || stopWasRequested))
            {
                return SpeechSynthesisOutcome.CanceledByUser;
            }

            _logger.Error($"Azure Speech synthesis failed: {result.CancellationSummary ?? "Unknown error"}");
            lock (_sync)
            {
                if (generation == _activeGeneration)
                {
                    _synthesizerNeedsReset = true;
                }
            }

            return SpeechSynthesisOutcome.Failed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SpeechSynthesisOutcome.CanceledByUser;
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
                return SpeechSynthesisOutcome.CanceledByUser;
            }

            _logger.Error("Azure Speech synthesis threw an exception.", ex);
            return SpeechSynthesisOutcome.Failed;
        }
        finally
        {
            await DrainStopAndCleanupAsync(generation).ConfigureAwait(false);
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

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            toDispose = _synthesizer;
            _synthesizer = null;
            _synthesizerNeedsReset = false;
        }

        // Never start a fire-and-forget StopSpeakingAsync here; callers must drain before Dispose.
        DisposeAdapterSafe(toDispose);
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

        if (!_speakStarted || _synthesizer is null)
        {
            return Task.CompletedTask;
        }

        if (_inFlightStopTask is null)
        {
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

    private async Task DrainStopAndCleanupAsync(long generation)
    {
        ISpeechSynthesizerAdapter? faultedToDispose = null;

        while (true)
        {
            Task? pendingStop = null;

            lock (_sync)
            {
                if (generation != _activeGeneration)
                {
                    break;
                }

                if (_inFlightStopTask is not null && !_inFlightStopTask.IsCompleted)
                {
                    pendingStop = _inFlightStopTask;
                }
                else
                {
                    _speakStarted = false;
                    _inFlightStopTask = null;

                    if (_synthesizerNeedsReset && _synthesizer is not null)
                    {
                        faultedToDispose = _synthesizer;
                        _synthesizer = null;
                        _synthesizerNeedsReset = false;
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

        DisposeAdapterSafe(faultedToDispose);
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
}
