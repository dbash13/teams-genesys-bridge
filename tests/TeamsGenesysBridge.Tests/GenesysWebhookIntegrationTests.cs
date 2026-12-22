using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TeamsGenesysBridge.Correlation;
using TeamsGenesysBridge.Genesys;
using TeamsGenesysBridge.Teams;

namespace TeamsGenesysBridge.Tests;

public sealed class GenesysWebhookIntegrationTests : IClassFixture<GenesysWebhookIntegrationTests.BridgeAppFactory>
{
    private const string AllowedTenantId = "11111111-1111-1111-1111-111111111111";
    private const string BotClientId = "22222222-2222-2222-2222-222222222222";
    private const string IntegrationId = "integration-client-a";
    private const string WebhookSecret = "integration-test-webhook-secret";
    private const int MaxPayloadBytes = 8_192;

    private readonly BridgeAppFactory _factory;
    private readonly RecipientIdCodec _codec;

    public GenesysWebhookIntegrationTests(BridgeAppFactory factory)
    {
        _factory = factory;
        _factory.SentMessages.Clear();
        _factory.NextSendException = null;
        _codec = RecipientIdCodecTests.CreateCodec(AllowedTenantId, IntegrationId, WebhookSecret);
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task HealthEndpoints_ReturnOkWithSecurityHeaders(string path)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(path, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task MetricsEndpoint_ExposesPrometheusBridgeCounters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using var invalidRequest = new HttpRequestMessage(HttpMethod.Post, "/api/genesys/webhook")
        {
            Content = new StringContent("{}", Encoding.UTF8, "text/plain")
        };
        using HttpResponseMessage _ = await client.SendAsync(invalidRequest, ct);

        using HttpResponseMessage metricsResponse = await client.GetAsync("/metrics", ct);
        string body = await metricsResponse.Content.ReadAsStringAsync(ct);

        Assert.Equal(HttpStatusCode.OK, metricsResponse.StatusCode);
        Assert.Contains("bridge_outbound_rejected", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-valid-jwt")]
    [InlineData("eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJhdHRhY2tlciJ9.invalid")]
    public async Task TeamsMessagesEndpoint_RejectsMissingOrForgedJwtWith401(string? bearerToken)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/messages")
        {
            Content = new StringContent("{\"type\":\"message\",\"text\":\"hello\"}", Encoding.UTF8, "application/json")
        };

        if (bearerToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_Returns415WhenContentTypeIsNotJson()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/genesys/webhook")
        {
            Content = new StringContent("{}", Encoding.UTF8, "text/plain")
        };

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_Returns413WhenPayloadExceedsConfiguredLimit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        byte[] oversized = Encoding.UTF8.GetBytes(new string('x', MaxPayloadBytes + 128));
        using HttpRequestMessage request = CreateSignedWebhookRequest(oversized);

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_ReturnsUnauthorizedWhenSignatureIsInvalid()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/genesys/webhook")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(GenesysWebhookEndpoint.SignatureHeaderName, "sha256=invalid");

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_ReturnsForbiddenWhenIntegrationIdDoesNotMatch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        string recipientId = _codec.Encode(new TeamsConversationTarget(
            "conv-user-1",
            new Uri("https://smba.trafficmanager.net/emea")));

        byte[] body = SerializeWebhook("other-client-integration", recipientId, "Hello");
        using HttpRequestMessage request = CreateSignedWebhookRequest(body);

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_factory.SentMessages);
    }

    [Fact]
    public async Task Webhook_ReturnsBadRequestWhenRecipientIdIsForgedEvenWithValidWebhookSignature()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        byte[] body = SerializeWebhook(IntegrationId, "v1.aHR0cHM6Ly9ldmlsLmV4YW1wbGUuY29tfGNvbnYtMQ.AAAAAAAAAAAAAAAAAAAAAA", "Hello");
        using HttpRequestMessage request = CreateSignedWebhookRequest(body);

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.SentMessages);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Webhook_ReturnsOkToStopGenesysRetriesOnPermanentTeams4xxErrors(HttpStatusCode permanentStatus)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        _factory.NextSendException = new HttpRequestException("Permanent Teams error", null, permanentStatus);

        string recipientId = _codec.Encode(new TeamsConversationTarget(
            "conv-blocked-user",
            new Uri("https://smba.trafficmanager.net/emea")));

        using HttpRequestMessage request = CreateSignedWebhookRequest(
            SerializeWebhook(IntegrationId, recipientId, "Agent reply"));

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_Returns500OnTransientTeamsErrorsSoGenesysCanRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        _factory.NextSendException = new HttpRequestException("Teams rate limited", null, HttpStatusCode.TooManyRequests);

        string recipientId = _codec.Encode(new TeamsConversationTarget(
            "conv-rate-limited",
            new Uri("https://smba.trafficmanager.net/emea")));

        using HttpRequestMessage request = CreateSignedWebhookRequest(
            SerializeWebhook(IntegrationId, recipientId, "Agent reply"));

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_RoutesConcurrentUsersWithoutCrossTalk()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        string user1Recipient = _codec.Encode(new TeamsConversationTarget(
            "conv-user-1",
            new Uri("https://smba.trafficmanager.net/emea")));
        string user2Recipient = _codec.Encode(new TeamsConversationTarget(
            "conv-user-2",
            new Uri("https://smba.trafficmanager.net/amer")));

        using HttpRequestMessage request1 = CreateSignedWebhookRequest(
            SerializeWebhook(IntegrationId, user1Recipient, "Reply for User 1"));
        using HttpRequestMessage request2 = CreateSignedWebhookRequest(
            SerializeWebhook(IntegrationId, user2Recipient, "Reply for User 2"));

        HttpResponseMessage[] responses = await Task.WhenAll(
            client.SendAsync(request1, ct),
            client.SendAsync(request2, ct));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(2, _factory.SentMessages.Count);
        Assert.Contains(_factory.SentMessages, m =>
            m.ConversationId == "conv-user-1"
            && m.ServiceUrl == new Uri("https://smba.trafficmanager.net/emea")
            && m.Text == "Reply for User 1");
        Assert.Contains(_factory.SentMessages, m =>
            m.ConversationId == "conv-user-2"
            && m.ServiceUrl == new Uri("https://smba.trafficmanager.net/amer")
            && m.Text == "Reply for User 2");
    }

    private static byte[] SerializeWebhook(string integrationId, string recipientId, string text)
    {
        var payload = new
        {
            id = Guid.NewGuid().ToString("N"),
            type = "Text",
            direction = "Outbound",
            text,
            channel = new
            {
                id = integrationId,
                to = new { id = recipientId }
            }
        };

        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    }

    private static HttpRequestMessage CreateSignedWebhookRequest(byte[] body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/genesys/webhook")
        {
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add(
            GenesysWebhookEndpoint.SignatureHeaderName,
            GenesysSignatureValidatorTests.ComputeSignature(WebhookSecret, body));
        return request;
    }

    public sealed record SentTeamsMessage(string ConversationId, Uri ServiceUrl, string Text);

    public sealed class BridgeAppFactory : WebApplicationFactory<Program>
    {
        public ConcurrentBag<SentTeamsMessage> SentMessages { get; } = [];
        public Exception? NextSendException { get; set; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("AzureAd:ClientId", BotClientId);
            builder.UseSetting("Bridge:AllowedTenantId", AllowedTenantId);
            builder.UseSetting("Bridge:MaxRequestBodyBytes", MaxPayloadBytes.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Bridge:Genesys:ApiBaseUrl", "https://api.mypurecloud.ie");
            builder.UseSetting("Bridge:Genesys:LoginBaseUrl", "https://login.mypurecloud.ie");
            builder.UseSetting("Bridge:Genesys:IntegrationId", IntegrationId);
            builder.UseSetting("Bridge:Genesys:ClientId", "test-client-id");
            builder.UseSetting("Bridge:Genesys:ClientSecret", "test-client-secret");
            builder.UseSetting("Bridge:Genesys:WebhookSecret", WebhookSecret);

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITeamsProactiveSender>();
                services.AddSingleton<ITeamsProactiveSender>(new RecordingTeamsSender(this));
            });
        }
    }

    private sealed class RecordingTeamsSender(BridgeAppFactory factory) : ITeamsProactiveSender
    {
        public Task SendTextAsync(
            string conversationId,
            Uri serviceUrl,
            string text,
            CancellationToken cancellationToken)
        {
            if (factory.NextSendException is { } ex)
            {
                return Task.FromException(ex);
            }

            factory.SentMessages.Add(new SentTeamsMessage(conversationId, serviceUrl, text));
            return Task.CompletedTask;
        }
    }
}
