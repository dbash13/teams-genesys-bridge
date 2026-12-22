using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Genesys;

namespace TeamsGenesysBridge.Tests;

public sealed class GenesysTokenProviderTests
{
    [Fact]
    public async Task GetAccessTokenAsync_CachesRefreshesAndEvictsOnInvalidation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int tokenRequestCount = 0;
        var fakeTime = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHttpMessageHandler(_ =>
        {
            int call = Interlocked.Increment(ref tokenRequestCount);
            string json = $"{{\"access_token\":\"token-{call}\",\"expires_in\":300}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://login.mypurecloud.ie/")
        };

        using var provider = new GenesysTokenProvider(
            new SingleClientFactory(httpClient),
            Options.Create(new BridgeOptions
            {
                Genesys = new GenesysOptions
                {
                    ClientId = "client-id",
                    ClientSecret = "client-secret"
                }
            }),
            fakeTime,
            NullLogger<GenesysTokenProvider>.Instance);

        string[] concurrentTokens = await Task.WhenAll(
            provider.GetAccessTokenAsync(ct),
            provider.GetAccessTokenAsync(ct),
            provider.GetAccessTokenAsync(ct));

        Assert.All(concurrentTokens, t => Assert.Equal("token-1", t));
        Assert.Equal(1, tokenRequestCount);

        // Advance past the 60-second refresh skew (300 - 60 = 240s).
        fakeTime.Advance(TimeSpan.FromSeconds(241));
        string refreshedToken = await provider.GetAccessTokenAsync(ct);

        Assert.Equal("token-2", refreshedToken);
        Assert.Equal(2, tokenRequestCount);

        // Explicit invalidation forces an immediate refresh even when unexpired.
        await provider.InvalidateTokenAsync("token-2", ct);
        string afterInvalidation = await provider.GetAccessTokenAsync(ct);

        Assert.Equal("token-3", afterInvalidation);
        Assert.Equal(3, tokenRequestCount);
    }

    internal sealed class AdjustableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    internal sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    internal sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
