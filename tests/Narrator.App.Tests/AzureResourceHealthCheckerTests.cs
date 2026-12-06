using System.Net;
using System.Xml.Linq;
using Narrator.App.Speech;
using Narrator.Core.Config;
using Narrator.Core.Diagnostics;
using Xunit;

namespace Narrator.App.Tests;

public sealed class AzureResourceHealthCheckerTests
{
    private static AzureSpeechConfig CreateConfig(
        params (string Name, string Key, string Region)[] resources)
    {
        return new AzureSpeechConfig
        {
            Resources = resources
                .Select(r => new AzureSpeechResourceConfig
                {
                    Name = r.Name,
                    Key = r.Key,
                    Region = r.Region,
                })
                .ToList(),
            VoiceName = "zh-CN-Xiaoxiao2:DragonHDFlashLatestNeural",
        };
    }

    [Fact]
    public async Task CheckAllAsync_AllResourcesReturn200_ProbesSequentiallyWithEmptyVoiceSsml()
    {
        var seenRequests = new List<(Uri Uri, string? Key, string? Format, string? UserAgent, string? MediaType, string Body)>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            seenRequests.Add((
                req.RequestUri!,
                req.Headers.TryGetValues("Ocp-Apim-Subscription-Key", out var keys) ? keys.SingleOrDefault() : null,
                req.Headers.TryGetValues("X-Microsoft-OutputFormat", out var fmts) ? fmts.SingleOrDefault() : null,
                req.Headers.TryGetValues("User-Agent", out var uas) ? uas.SingleOrDefault() : null,
                req.Content.Headers.ContentType?.MediaType,
                body));
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var checker = new AzureResourceHealthChecker(
            handler,
            NullAppLogger.Instance,
            perAttemptTimeout: TimeSpan.FromSeconds(5),
            retryDelays: [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
            delayAsync: (_, _) => Task.CompletedTask);

        var config = CreateConfig(
            ("Primary", "key-primary", "southeastasia"),
            ("Backup", "key-backup", "eastasia"));

        var checkedOrder = new List<string>();
        ResourceHealthCheckResult result = await checker.CheckAllAsync(
            config,
            "zh-CN",
            r => checkedOrder.Add(r.Name),
            CancellationToken.None);

        Assert.True(result.IsHealthy);
        Assert.Equal(["Primary", "Backup"], checkedOrder);
        Assert.Equal(2, seenRequests.Count);

        Assert.Equal("https://southeastasia.tts.speech.microsoft.com/cognitiveservices/v1", seenRequests[0].Uri.AbsoluteUri);
        Assert.Equal("key-primary", seenRequests[0].Key);
        Assert.Equal("riff-16khz-16bit-mono-pcm", seenRequests[0].Format);
        Assert.Equal("Narrator", seenRequests[0].UserAgent);
        Assert.Equal("application/ssml+xml", seenRequests[0].MediaType);

        Assert.Equal("https://eastasia.tts.speech.microsoft.com/cognitiveservices/v1", seenRequests[1].Uri.AbsoluteUri);
        Assert.Equal("key-backup", seenRequests[1].Key);

        // Verify valid XML SSML with empty <voice> body (zero billable characters).
        XDocument doc = XDocument.Parse(seenRequests[0].Body);
        XElement voice = Assert.Single(doc.Root!.Elements());
        Assert.Equal("voice", voice.Name.LocalName);
        Assert.Equal("zh-CN-Xiaoxiao2:DragonHDFlashLatestNeural", voice.Attribute("name")?.Value);
        Assert.Equal(string.Empty, voice.Value);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Auth error")]
    [InlineData(HttpStatusCode.Forbidden, "Access/quota error")]
    [InlineData(HttpStatusCode.TooManyRequests, "Quota/rate limit")]
    [InlineData(HttpStatusCode.BadRequest, "Voice error")]
    public async Task CheckAllAsync_DeterministicFailure_StopsAtFirstBrokenResourceWithoutRetrying(
        HttpStatusCode failureStatus,
        string expectedShortStatus)
    {
        var probedHosts = new List<string>();
        var recordedDelays = new List<TimeSpan>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            probedHosts.Add(req.RequestUri!.Host);
            HttpStatusCode status = req.RequestUri.Host.StartsWith("eastasia.", StringComparison.Ordinal)
                ? failureStatus
                : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status));
        });

        using var checker = new AzureResourceHealthChecker(
            handler,
            NullAppLogger.Instance,
            perAttemptTimeout: TimeSpan.FromSeconds(5),
            retryDelays: [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
            delayAsync: (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            });

        var config = CreateConfig(
            ("Primary", "key-1", "southeastasia"),
            ("Backup", "key-2", "eastasia"),
            ("Tertiary", "key-3", "japaneast"));

        var checkedOrder = new List<string>();
        ResourceHealthCheckResult result = await checker.CheckAllAsync(
            config,
            "zh-CN",
            r => checkedOrder.Add(r.Name),
            CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Equal("Backup", result.FailedResourceName);
        Assert.Equal("eastasia", result.FailedResourceRegion);
        Assert.Equal((int)failureStatus, result.HttpStatusCode);
        Assert.Equal(expectedShortStatus, result.ShortStatus);
        Assert.Equal(["Primary", "Backup"], checkedOrder);
        Assert.Equal(2, probedHosts.Count);
        Assert.Empty(recordedDelays);
    }

    [Theory]
    [InlineData("http503")]
    [InlineData("http408")]
    [InlineData("network")]
    [InlineData("timeout")]
    public async Task CheckAllAsync_TransientFailures_RetriesWithBackoffAndSucceedsOnFinalAttempt(string mode)
    {
        int attempts = 0;
        var recordedDelays = new List<TimeSpan>();
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            attempts++;
            if (attempts <= 2)
            {
                switch (mode)
                {
                    case "http503":
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    case "http408":
                        return new HttpResponseMessage(HttpStatusCode.RequestTimeout);
                    case "network":
                        throw new HttpRequestException("Simulated DNS failure");
                    case "timeout":
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                        return new HttpResponseMessage(HttpStatusCode.OK);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var checker = new AzureResourceHealthChecker(
            handler,
            NullAppLogger.Instance,
            perAttemptTimeout: TimeSpan.FromMilliseconds(40),
            retryDelays: [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
            delayAsync: (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            });

        var config = CreateConfig(("Primary", "key-1", "southeastasia"));
        ResourceHealthCheckResult result = await checker.CheckAllAsync(
            config,
            "zh-CN",
            onCheckingResource: null,
            CancellationToken.None);

        Assert.True(result.IsHealthy);
        Assert.Equal(3, attempts);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], recordedDelays);
    }

    [Fact]
    public async Task CheckAllAsync_TransientFailuresExhaustAllRetries_FailsAndDoesNotProbeRemainingResources()
    {
        int attempts = 0;
        var recordedDelays = new List<TimeSpan>();
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        using var checker = new AzureResourceHealthChecker(
            handler,
            NullAppLogger.Instance,
            perAttemptTimeout: TimeSpan.FromSeconds(5),
            retryDelays: [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
            delayAsync: (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            });

        var config = CreateConfig(
            ("Primary", "key-1", "southeastasia"),
            ("Backup", "key-2", "eastasia"));

        var checkedOrder = new List<string>();
        ResourceHealthCheckResult result = await checker.CheckAllAsync(
            config,
            "zh-CN",
            r => checkedOrder.Add(r.Name),
            CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Equal("Primary", result.FailedResourceName);
        Assert.Equal("southeastasia", result.FailedResourceRegion);
        Assert.Equal(503, result.HttpStatusCode);
        Assert.Equal("Unavailable", result.ShortStatus);
        Assert.Contains("3 attempts", result.FailureReason, StringComparison.Ordinal);
        Assert.Equal(["Primary"], checkedOrder);
        Assert.Equal(3, attempts);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], recordedDelays);
    }

    [Fact]
    public async Task CheckAllAsync_CallerCancellation_PropagatesOperationCanceledWithoutRetrying()
    {
        int attempts = 0;
        using var cts = new CancellationTokenSource();
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            attempts++;
            cts.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var checker = new AzureResourceHealthChecker(
            handler,
            NullAppLogger.Instance,
            perAttemptTimeout: TimeSpan.FromSeconds(5),
            retryDelays: [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
            delayAsync: (_, _) => Task.CompletedTask);

        var config = CreateConfig(("Primary", "key-1", "southeastasia"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => checker.CheckAllAsync(config, "zh-CN", onCheckingResource: null, cts.Token));
        Assert.Equal(1, attempts);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => onSend(request, cancellationToken);
    }
}
