using System.Net;
using System.Text;
using System.Xml.Linq;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Narrator.Core.TextProcessing;

namespace Narrator.App.Speech;

internal readonly record struct ResourceHealthCheckResult(
    bool IsHealthy,
    string? FailedResourceName = null,
    string? FailedResourceRegion = null,
    string? FailureReason = null,
    string? ShortStatus = null,
    int? HttpStatusCode = null);

internal interface IResourceHealthChecker
{
    Task<ResourceHealthCheckResult> CheckAllAsync(
        AzureSpeechConfig config,
        string ssmlLang,
        Action<AzureSpeechResourceConfig>? onCheckingResource,
        CancellationToken cancellationToken);
}

internal sealed class AzureResourceHealthChecker : IResourceHealthChecker, IDisposable
{
    internal static readonly TimeSpan DefaultPerAttemptTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan[] DefaultRetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
    ];

    private const string ProbeOutputFormat = "riff-16khz-16bit-mono-pcm";
    private const string ProbeUserAgent = "Narrator";

    private readonly HttpClient _httpClient;
    private readonly IAppLogger _logger;
    private readonly TimeSpan _perAttemptTimeout;
    private readonly TimeSpan[] _retryDelays;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private bool _disposed;

    public AzureResourceHealthChecker(IAppLogger logger)
        : this(
            new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            logger,
            DefaultPerAttemptTimeout,
            DefaultRetryDelays,
            static (delay, ct) => Task.Delay(delay, ct))
    {
    }

    internal AzureResourceHealthChecker(
        HttpMessageHandler handler,
        IAppLogger logger,
        TimeSpan? perAttemptTimeout = null,
        TimeSpan[]? retryDelays = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
        : this(
            new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler)), disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            },
            logger,
            perAttemptTimeout ?? DefaultPerAttemptTimeout,
            retryDelays ?? DefaultRetryDelays,
            delayAsync ?? (static (delay, ct) => Task.Delay(delay, ct)))
    {
    }

    private AzureResourceHealthChecker(
        HttpClient httpClient,
        IAppLogger logger,
        TimeSpan perAttemptTimeout,
        TimeSpan[] retryDelays,
        Func<TimeSpan, CancellationToken, Task> delayAsync)
    {
        _httpClient = httpClient;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _perAttemptTimeout = perAttemptTimeout;
        _retryDelays = retryDelays;
        _delayAsync = delayAsync;
    }

    internal static string BuildProbeSsml(string voiceName, string ssmlLang)
    {
        var voiceElement = new XElement(
            SsmlBuilder.SsmlNamespace + "voice",
            new XAttribute("name", voiceName),
            string.Empty);

        var speakElement = new XElement(
            SsmlBuilder.SsmlNamespace + "speak",
            new XAttribute("version", "1.0"),
            new XAttribute(XNamespace.Xml + "lang", ssmlLang),
            voiceElement);

        return speakElement.ToString(SaveOptions.DisableFormatting);
    }

    public async Task<ResourceHealthCheckResult> CheckAllAsync(
        AzureSpeechConfig config,
        string ssmlLang,
        Action<AzureSpeechResourceConfig>? onCheckingResource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(ssmlLang);

        string probeSsml = BuildProbeSsml(config.VoiceName, ssmlLang);

        for (int i = 0; i < config.Resources.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AzureSpeechResourceConfig resource = config.Resources[i];
            onCheckingResource?.Invoke(resource);

            ResourceHealthCheckResult result = await CheckSingleResourceAsync(
                resource,
                config.VoiceName,
                probeSsml,
                cancellationToken).ConfigureAwait(false);

            if (!result.IsHealthy)
            {
                return result;
            }
        }

        return new ResourceHealthCheckResult(IsHealthy: true);
    }

    private async Task<ResourceHealthCheckResult> CheckSingleResourceAsync(
        AzureSpeechResourceConfig resource,
        string voiceName,
        string probeSsml,
        CancellationToken cancellationToken)
    {
        int totalAttempts = 1 + _retryDelays.Length;
        string endpoint = $"https://{resource.Region}.tts.speech.microsoft.com/cognitiveservices/v1";

        for (int attempt = 1; attempt <= totalAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(_perAttemptTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", resource.Key);
            request.Headers.TryAddWithoutValidation("X-Microsoft-OutputFormat", ProbeOutputFormat);
            request.Headers.TryAddWithoutValidation("User-Agent", ProbeUserAgent);
            request.Content = new StringContent(probeSsml, Encoding.UTF8, "application/ssml+xml");

            bool isTransient;
            string failureReason;
            string shortStatus;
            int? statusCode = null;

            try
            {
                using HttpResponseMessage response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    attemptCts.Token).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    _logger.Info(
                        $"Health check passed for Azure Speech resource '{resource.Name}' (region='{resource.Region}', attempt={attempt}/{totalAttempts}).");
                    return new ResourceHealthCheckResult(IsHealthy: true);
                }

                statusCode = (int)response.StatusCode;
                (isTransient, shortStatus, failureReason) = ClassifyStatusCode(
                    response.StatusCode,
                    voiceName,
                    resource.Region,
                    totalAttempts);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                isTransient = true;
                shortStatus = "Unavailable";
                failureReason = $"Request timed out after {totalAttempts} attempts ({_perAttemptTimeout.TotalSeconds:0.#}s timeout).";
            }
            catch (HttpRequestException ex)
            {
                isTransient = true;
                shortStatus = "Unavailable";
                failureReason = $"Network error after {totalAttempts} attempts: {ex.Message}";
            }

            if (!isTransient || attempt >= totalAttempts)
            {
                _logger.Error(
                    $"Health check failed for Azure Speech resource '{resource.Name}' (region='{resource.Region}', attempt={attempt}/{totalAttempts}): {failureReason}");
                return new ResourceHealthCheckResult(
                    IsHealthy: false,
                    FailedResourceName: resource.Name,
                    FailedResourceRegion: resource.Region,
                    FailureReason: failureReason,
                    ShortStatus: shortStatus,
                    HttpStatusCode: statusCode);
            }

            TimeSpan retryDelay = _retryDelays[attempt - 1];
            _logger.Warn(
                $"Health check transient failure for Azure Speech resource '{resource.Name}' (region='{resource.Region}', attempt={attempt}/{totalAttempts}, status={statusCode?.ToString() ?? "network/timeout"}). Retrying in {retryDelay.TotalSeconds:0.#}s.");
            await _delayAsync(retryDelay, cancellationToken).ConfigureAwait(false);
        }

        // Unreachable because the loop always returns or throws on the final attempt.
        return new ResourceHealthCheckResult(
            IsHealthy: false,
            FailedResourceName: resource.Name,
            FailedResourceRegion: resource.Region,
            FailureReason: "Resource health check failed.",
            ShortStatus: "Unavailable");
    }

    private static (bool IsTransient, string ShortStatus, string FailureReason) ClassifyStatusCode(
        HttpStatusCode statusCode,
        string voiceName,
        string region,
        int totalAttempts)
    {
        int code = (int)statusCode;
        return statusCode switch
        {
            HttpStatusCode.Unauthorized => (
                false,
                "Auth error",
                "Authentication failed (HTTP 401). Check the subscription key and region."),
            HttpStatusCode.Forbidden => (
                false,
                "Access/quota error",
                "Access denied or quota exhausted (HTTP 403)."),
            HttpStatusCode.TooManyRequests => (
                false,
                "Quota/rate limit",
                "Quota or rate limit exceeded (HTTP 429)."),
            HttpStatusCode.BadRequest => (
                false,
                "Voice error",
                $"Voice '{voiceName}' is unavailable or the request was rejected in region '{region}' (HTTP 400)."),
            HttpStatusCode.RequestTimeout => (
                true,
                "Unavailable",
                $"Service returned HTTP {code} after {totalAttempts} attempts."),
            _ when code >= 500 && code <= 599 => (
                true,
                "Unavailable",
                $"Service returned HTTP {code} after {totalAttempts} attempts."),
            _ => (
                false,
                $"HTTP {code}",
                $"Request rejected (HTTP {code})."),
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }
}
