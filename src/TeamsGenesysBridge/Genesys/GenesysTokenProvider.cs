using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Diagnostics;
using TeamsGenesysBridge.Security;

namespace TeamsGenesysBridge.Genesys;

public sealed class GenesysTokenProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<BridgeOptions> options,
    TimeProvider timeProvider,
    ILogger<GenesysTokenProvider> logger) : IDisposable
{
    public const string AuthHttpClientName = "GenesysAuth";
    private const string CorrelationHeader = "ININ-Correlation-Id";
    private static readonly TimeSpan RefreshSkew = TimeSpan.FromSeconds(60);

    private readonly GenesysOptions _genesysOptions = options.Value.Genesys;
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    private string? _cachedToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        string? snapshot = Volatile.Read(ref _cachedToken);
        if (IsTokenValid(snapshot))
        {
            return snapshot!;
        }

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            if (IsTokenValid(_cachedToken))
            {
                return _cachedToken!;
            }

            HttpClient client = httpClientFactory.CreateClient(AuthHttpClientName);

            using var request = new HttpRequestMessage(HttpMethod.Post, "oauth/token");
            string credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{_genesysOptions.ClientId}:{_genesysOptions.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            ]);

            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string correlationId = LogSanitizer.Sanitize(
                    response.Headers.TryGetValues(CorrelationHeader, out IEnumerable<string>? values)
                        ? values.FirstOrDefault()
                        : null);
                logger.GenesysOAuthFailed((int)response.StatusCode, correlationId);
                response.EnsureSuccessStatusCode();
            }

            GenesysTokenResponse? tokenResponse =
                await response.Content.ReadFromJsonAsync<GenesysTokenResponse>(cancellationToken);

            if (tokenResponse is null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
            {
                throw new InvalidOperationException("Genesys OAuth response did not include an access token.");
            }

            int lifetimeSeconds = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 300;
            _expiresAt = timeProvider.GetUtcNow().AddSeconds(lifetimeSeconds);
            Volatile.Write(ref _cachedToken, tokenResponse.AccessToken);

            return tokenResponse.AccessToken;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task InvalidateTokenAsync(string failedToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(failedToken))
        {
            return;
        }

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            if (string.Equals(_cachedToken, failedToken, StringComparison.Ordinal))
            {
                Volatile.Write(ref _cachedToken, null);
                _expiresAt = DateTimeOffset.MinValue;
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private bool IsTokenValid(string? token)
    {
        return !string.IsNullOrEmpty(token)
            && timeProvider.GetUtcNow() < _expiresAt - RefreshSkew;
    }

    public void Dispose()
    {
        _semaphore.Dispose();
    }

    private sealed record GenesysTokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
