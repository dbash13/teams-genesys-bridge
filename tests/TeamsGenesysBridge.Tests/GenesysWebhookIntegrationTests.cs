using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TeamsGenesysBridge.Correlation;
using TeamsGenesysBridge.Diagnostics;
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
    [InlineData("/metrics")]
    public async Task ManagementEndpoints_Return404OnPublicPort(string path)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(path, ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/health/live/")]
    [InlineData("/health/ready/")]
    [InlineData("/metrics/")]
    [InlineData("/HEALTH/READY/")]
    public async Task ManagementEndpointsWithTrailingSlash_Return404OnPublicPort(string path)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(path, ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task HealthEndpoints_ReturnOkWithSecurityHeadersOnManagementPort(string path)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        HttpContext context = await _factory.Server.SendAsync(ctx =>
        {
            ctx.Connection.LocalPort = 8081;
            ctx.Request.Method = HttpMethods.Get;
            ctx.Request.Scheme = Uri.UriSchemeHttp;
            ctx.Request.Host = new HostString("10.244.0.5", 8081);
            ctx.Request.Path = path;
        }, ct);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("nosniff", context.Response.Headers.XContentTypeOptions.ToString());
        Assert.Contains("no-store", context.Response.Headers.CacheControl.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST", "/api/messages")]
    [InlineData("POST", "/api/genesys/webhook")]
    public async Task ApiEndpoints_Return404OnManagementPort(string method, string path)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        HttpContext context = await _factory.Server.SendAsync(ctx =>
        {
            ctx.Connection.LocalPort = 8081;
            ctx.Request.Method = method;
            ctx.Request.Scheme = Uri.UriSchemeHttp;
            ctx.Request.Host = new HostString("10.244.0.5", 8081);
            ctx.Request.Path = path;
        }, ct);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Fact]
    public async Task PublicListener_RejectsDisallowedHostHeaderWith400()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/genesys/webhook")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Host = "evil.example.com";

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task MetricsEndpoint_ExposesPrometheusBridgeCountersOnManagementPort()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        using var invalidRequest = new HttpRequestMessage(HttpMethod.Post, "/api/genesys/webhook")
        {
            Content = new StringContent("{}", Encoding.UTF8, "text/plain")
        };
        using HttpResponseMessage _ = await client.SendAsync(invalidRequest, ct);

        HttpContext metricsContext = await _factory.Server.SendAsync(ctx =>
        {
            ctx.Connection.LocalPort = 8081;
            ctx.Request.Method = HttpMethods.Get;
            ctx.Request.Scheme = Uri.UriSchemeHttp;
            ctx.Request.Host = new HostString("10.244.0.5", 8081);
            ctx.Request.Path = "/metrics";
        }, ct);

        using var reader = new StreamReader(metricsContext.Response.Body);
        string body = await reader.ReadToEndAsync(ct);

        Assert.Equal(StatusCodes.Status200OK, metricsContext.Response.StatusCode);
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

    [Fact]
    public async Task Webhook_AcceptsMessageWhenChannelTimeIsWithinReplayWindow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        string recipientId = _codec.Encode(new TeamsConversationTarget(
            "conv-fresh-ts",
            new Uri("https://smba.trafficmanager.net/emea")));
        string channelTime = _factory.FakeTime.GetUtcNow().AddSeconds(-60).ToString("O", CultureInfo.InvariantCulture);

        using HttpRequestMessage request = CreateSignedWebhookRequest(
            SerializeWebhook(IntegrationId, recipientId, "Fresh reply", channelTime));

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(_factory.SentMessages);
    }

    [Theory]
    [InlineData(-301)]
    [InlineData(301)]
    public async Task Webhook_RejectsOutsideWindowTimestampWith401(int offsetSeconds)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        List<string?> rejectedReasons = [];
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == BridgeMetrics.MeterName
                && instrument.Name == "bridge.outbound.rejected")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "reason")
                {
                    rejectedReasons.Add(tag.Value?.ToString());
                }
            }
        });
        listener.Start();

        string recipientId = _codec.Encode(new TeamsConversationTarget(
            "conv-stale-ts",
            new Uri("https://smba.trafficmanager.net/emea")));
        string channelTime = _factory.FakeTime.GetUtcNow()
            .AddSeconds(offsetSeconds)
            .ToString("O", CultureInfo.InvariantCulture);

        using HttpRequestMessage request = CreateSignedWebhookRequest(
            SerializeWebhook(IntegrationId, recipientId, "Replayed reply", channelTime));

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_factory.SentMessages);
        Assert.Contains("timestamp_outside_window", rejectedReasons);
    }

    [Fact]
    public async Task Webhook_ReturnsBadRequestWhenChannelTimeIsMalformed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        string recipientId = _codec.Encode(new TeamsConversationTarget(
            "conv-bad-ts",
            new Uri("https://smba.trafficmanager.net/emea")));

        using HttpRequestMessage request = CreateSignedWebhookRequest(
            SerializeWebhook(IntegrationId, recipientId, "Bad timestamp", "not-a-timestamp"));

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.SentMessages);
    }

    [Fact]
    public async Task Webhook_AllowsMissingChannelTimeWhenNotRequired()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using HttpClient client = _factory.CreateClient();

        string recipientId = _codec.Encode(new TeamsConversationTarget(
            "conv-no-ts",
            new Uri("https://smba.trafficmanager.net/emea")));

        using HttpRequestMessage request = CreateSignedWebhookRequest(
            SerializeWebhook(IntegrationId, recipientId, "Missing timestamp allowed"));

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(_factory.SentMessages);
    }

    [Fact]
    public async Task Webhook_RejectsMissingChannelTimeWhenRequireWebhookTimestampIsEnabled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using WebApplicationFactory<Program> strictFactory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Bridge:Genesys:RequireWebhookTimestamp", "true"));
        using HttpClient client = strictFactory.CreateClient();

        string recipientId = _codec.Encode(new TeamsConversationTarget(
            "conv-require-ts",
            new Uri("https://smba.trafficmanager.net/emea")));

        using HttpRequestMessage request = CreateSignedWebhookRequest(
            SerializeWebhook(IntegrationId, recipientId, "Missing timestamp rejected"));

        using HttpResponseMessage response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.SentMessages);
    }

    private static byte[] SerializeWebhook(
        string integrationId,
        string recipientId,
        string text,
        string? channelTime = null)
    {
        object channel = channelTime is null
            ? new
            {
                id = integrationId,
                to = new { id = recipientId }
            }
            : new
            {
                id = integrationId,
                to = new { id = recipientId },
                time = channelTime
            };

        var payload = new
        {
            id = Guid.NewGuid().ToString("N"),
            type = "Text",
            direction = "Outbound",
            text,
            channel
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
        internal GenesysTokenProviderTests.AdjustableTimeProvider FakeTime { get; } =
            new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("AllowedHosts", "localhost;127.0.0.1;[::1]");
            builder.UseSetting("AzureAd:ClientId", BotClientId);
            builder.UseSetting("AzureAd:TenantId", AllowedTenantId);
            builder.UseSetting("AzureAd:ClientCredentials:0:SourceType", "ClientSecret");
            builder.UseSetting("AzureAd:ClientCredentials:0:ClientSecret", "integration-test-bot-client-secret");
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
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(FakeTime);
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
