using System.Net;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Diagnostics;

namespace TeamsGenesysBridge.Genesys;

public sealed class GenesysTransientRetryHandler(
    IOptions<BridgeOptions> options,
    TimeProvider timeProvider,
    ILogger<GenesysTransientRetryHandler> logger) : DelegatingHandler
{
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);
    private readonly int _maxRetries = options.Value.Genesys.MaxRetryAttempts;
    private readonly TimeSpan _attemptTimeout = TimeSpan.FromSeconds(options.Value.Genesys.RequestTimeoutSeconds);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        byte[]? bufferedContent = request.Content is not null
            ? await request.Content.ReadAsByteArrayAsync(cancellationToken)
            : null;

        for (int attempt = 0; ; attempt++)
        {
            using HttpRequestMessage attemptRequest = CloneRequest(request, bufferedContent);
            using var attemptTimeoutCts = new CancellationTokenSource(_attemptTimeout, timeProvider);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, attemptTimeoutCts.Token);

            HttpResponseMessage? response = null;
            try
            {
                response = await base.SendAsync(attemptRequest, linkedCts.Token);
                if (!IsTransientStatusCode(response.StatusCode) || attempt >= _maxRetries)
                {
                    return response;
                }

                TimeSpan delay = ComputeDelay(attempt, response);
                logger.GenesysTransientHttpRetry(
                    (int)response.StatusCode,
                    attempt + 1,
                    _maxRetries,
                    (int)delay.TotalMilliseconds);

                response.Dispose();
                await Task.Delay(delay, timeProvider, cancellationToken);
            }
            catch (HttpRequestException ex) when (attempt < _maxRetries && !cancellationToken.IsCancellationRequested)
            {
                response?.Dispose();
                TimeSpan delay = ComputeBackoffDelay(attempt);
                logger.GenesysTransientNetworkRetry(
                    ex,
                    attempt + 1,
                    _maxRetries,
                    (int)delay.TotalMilliseconds);

                await Task.Delay(delay, timeProvider, cancellationToken);
            }
            catch (OperationCanceledException) when (attemptTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                response?.Dispose();
                if (attempt >= _maxRetries)
                {
                    throw new TaskCanceledException(
                        $"Genesys HTTP attempt timed out after {_attemptTimeout.TotalSeconds:0.#} seconds.",
                        new TimeoutException());
                }

                TimeSpan delay = ComputeBackoffDelay(attempt);
                logger.GenesysTransientTimeoutRetry(
                    (int)_attemptTimeout.TotalSeconds,
                    attempt + 1,
                    _maxRetries,
                    (int)delay.TotalMilliseconds);

                await Task.Delay(delay, timeProvider, cancellationToken);
            }
        }
    }

    internal static HttpRequestMessage CloneRequest(HttpRequestMessage original, byte[]? bufferedContent)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy
        };

        foreach (KeyValuePair<string, IEnumerable<string>> header in original.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (KeyValuePair<string, object?> option in original.Options)
        {
            clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        }

        if (bufferedContent is not null && original.Content is not null)
        {
            var contentClone = new ByteArrayContent(bufferedContent);
            foreach (KeyValuePair<string, IEnumerable<string>> header in original.Content.Headers)
            {
                contentClone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            clone.Content = contentClone;
        }

        return clone;
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;
    }

    private TimeSpan ComputeDelay(int attempt, HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
            {
                return delta <= MaxRetryDelay ? delta : MaxRetryDelay;
            }

            if (retryAfter.Date is { } date)
            {
                TimeSpan until = date - timeProvider.GetUtcNow();
                if (until > TimeSpan.Zero)
                {
                    return until <= MaxRetryDelay ? until : MaxRetryDelay;
                }
            }
        }

        return ComputeBackoffDelay(attempt);
    }

    private static TimeSpan ComputeBackoffDelay(int attempt)
    {
        int baseMs = 200 * (1 << Math.Min(attempt, 4));
        int jitterMs = Random.Shared.Next(0, 100);
        TimeSpan candidate = TimeSpan.FromMilliseconds(baseMs + jitterMs);
        return candidate <= MaxRetryDelay ? candidate : MaxRetryDelay;
    }
}
