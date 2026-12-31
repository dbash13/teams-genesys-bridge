using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Core.Schema;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Correlation;
using TeamsGenesysBridge.Diagnostics;
using TeamsGenesysBridge.Genesys;
using TeamsGenesysBridge.Security;
using TeamsGenesysBridge.Teams;

namespace TeamsGenesysBridge.Tests;

public sealed class GenesysInboundFlowTests : IDisposable
{
    private const string AllowedTenantId = "11111111-1111-1111-1111-111111111111";
    private const string IntegrationId = "integration-client-a";
    private const string WebhookSecret = "strong-webhook-secret-1234";

    private readonly BridgeMetrics _metrics = new();

    public void Dispose() => _metrics.Dispose();

    [Fact]
    public async Task GenesysClient_PostsExpectedOpenMessagingPayloadAndTruncatesSafely()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string? capturedPath = null;
        string? capturedBody = null;

        using var handler = new CaptureHttpMessageHandler((req, body) =>
        {
            capturedPath = req.RequestUri?.PathAndQuery;
            capturedBody = body;
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });

        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.mypurecloud.ie/")
        };

        var fakeTime = new GenesysTokenProviderTests.AdjustableTimeProvider(
            new DateTimeOffset(2026, 12, 22, 16, 0, 0, TimeSpan.Zero));

        var client = new GenesysClient(
            httpClient,
            Options.Create(new BridgeOptions
            {
                MaxMessageTextLength = 10,
                Genesys = new GenesysOptions { IntegrationId = IntegrationId }
            }),
            fakeTime,
            NullLogger<GenesysClient>.Instance);

        await client.SendInboundTextMessageAsync(
            correlationRecipientId: "v1.payload.tag",
            senderDisplayName: "Alice",
            text: "0123456789ABCDEF",
            externalMessageId: "msg-123",
            ct);

        Assert.Equal($"/api/v2/conversations/messages/{IntegrationId}/inbound/open/message", capturedPath);
        Assert.NotNull(capturedBody);

        using JsonDocument doc = JsonDocument.Parse(capturedBody);
        JsonElement root = doc.RootElement;
        Assert.Equal("0123456789", root.GetProperty("text").GetString());
        JsonElement channel = root.GetProperty("channel");
        Assert.Equal("msg-123", channel.GetProperty("messageId").GetString());
        Assert.Equal("v1.payload.tag", channel.GetProperty("from").GetProperty("id").GetString());
        Assert.Equal("Opaque", channel.GetProperty("from").GetProperty("idType").GetString());
        Assert.Equal("Alice", channel.GetProperty("from").GetProperty("nickname").GetString());
    }

    [Fact]
    public async Task TeamsInboundHandler_ForwardsAuthorizedMessageWithSignedCorrelationId()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var recordingGenesys = new RecordingGenesysClient();
        (TeamsInboundHandler handler, RecipientIdCodec codec) = CreateInboundHandler(recordingGenesys);
        List<string> replies = [];

        MessageActivity activity = CreateMessageActivity(
            tenantId: AllowedTenantId,
            conversationTenantId: AllowedTenantId,
            conversationId: "conv-123",
            serviceUrl: "https://smba.trafficmanager.net/emea/",
            text: "Hello agent");

        await handler.HandleActivityAsync(activity, RecordReply(replies), ct);

        Assert.Single(recordingGenesys.Sent);
        Assert.Empty(replies);
        SentGenesysMessage sent = recordingGenesys.Sent[0];
        Assert.Equal("Hello agent", sent.Text);
        Assert.Equal("Alice", sent.SenderDisplayName);
        Assert.True(codec.TryDecode(sent.CorrelationRecipientId, out TeamsConversationTarget? decoded));
        Assert.Equal("conv-123", decoded.ConversationId);
        Assert.Equal(new Uri("https://smba.trafficmanager.net/emea"), decoded.ServiceUrl);
    }

    [Fact]
    public async Task TeamsInboundHandler_IgnoresSyntheticTextHtmlAttachmentFromTeams()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var recordingGenesys = new RecordingGenesysClient();
        (TeamsInboundHandler handler, _) = CreateInboundHandler(recordingGenesys);
        List<string> replies = [];

        MessageActivity activity = CreateMessageActivity(
            AllowedTenantId,
            AllowedTenantId,
            "conv-123",
            "https://smba.trafficmanager.net/emea/",
            text: "Formatted message",
            attachmentContentType: "text/html");

        await handler.HandleActivityAsync(activity, RecordReply(replies), ct);

        Assert.Single(recordingGenesys.Sent);
        Assert.Equal("Formatted message", recordingGenesys.Sent[0].Text);
        Assert.Empty(replies);
    }

    [Fact]
    public async Task TeamsInboundHandler_ForwardsTextAndNotifiesUserWhenImageAttachmentIsIncluded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var recordingGenesys = new RecordingGenesysClient();
        (TeamsInboundHandler handler, _) = CreateInboundHandler(recordingGenesys);
        List<string> replies = [];

        MessageActivity activity = CreateMessageActivity(
            AllowedTenantId,
            AllowedTenantId,
            "conv-123",
            "https://smba.trafficmanager.net/emea/",
            text: "See attached screenshot",
            attachmentContentType: "image/png");

        await handler.HandleActivityAsync(activity, RecordReply(replies), ct);

        Assert.Single(recordingGenesys.Sent);
        Assert.Equal("See attached screenshot", recordingGenesys.Sent[0].Text);
        Assert.Single(replies);
        Assert.Contains("attachments are not currently supported", replies[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TeamsInboundHandler_NotifiesUserWhenAttachmentHasNoText()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var recordingGenesys = new RecordingGenesysClient();
        (TeamsInboundHandler handler, _) = CreateInboundHandler(recordingGenesys);
        List<string> replies = [];

        MessageActivity activity = CreateMessageActivity(
            AllowedTenantId,
            AllowedTenantId,
            "conv-123",
            "https://smba.trafficmanager.net/emea/",
            text: string.Empty,
            attachmentContentType: "image/png");

        await handler.HandleActivityAsync(activity, RecordReply(replies), ct);

        Assert.Empty(recordingGenesys.Sent);
        Assert.Single(replies);
        Assert.Contains("Attachments without text", replies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TeamsInboundHandler_NotifiesUserWhenMessageIsTruncated()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var recordingGenesys = new RecordingGenesysClient();
        (TeamsInboundHandler handler, _) = CreateInboundHandler(recordingGenesys, maxMessageTextLength: 10);
        List<string> replies = [];

        MessageActivity activity = CreateMessageActivity(
            AllowedTenantId,
            AllowedTenantId,
            "conv-123",
            "https://smba.trafficmanager.net/emea/",
            text: "0123456789ABCDEF");

        await handler.HandleActivityAsync(activity, RecordReply(replies), ct);

        Assert.Single(recordingGenesys.Sent);
        Assert.Equal("0123456789", recordingGenesys.Sent[0].Text);
        Assert.Single(replies);
        Assert.Contains("truncated", replies[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TeamsInboundHandler_NotifiesUserWhenGenesysDeliveryFails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var failingGenesys = new FailingGenesysClient();
        (TeamsInboundHandler handler, _) = CreateInboundHandler(failingGenesys);
        List<string> replies = [];

        MessageActivity activity = CreateMessageActivity(
            AllowedTenantId,
            AllowedTenantId,
            "conv-123",
            "https://smba.trafficmanager.net/emea/",
            text: "Hello agent");

        await handler.HandleActivityAsync(activity, RecordReply(replies), ct);

        Assert.Single(replies);
        Assert.Contains("could not be delivered", replies[0], StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("99999999-9999-9999-9999-999999999999", "99999999-9999-9999-9999-999999999999", "https://smba.trafficmanager.net/emea/", "Hi")]
    [InlineData(AllowedTenantId, "99999999-9999-9999-9999-999999999999", "https://smba.trafficmanager.net/emea/", "Hi")]
    [InlineData(AllowedTenantId, AllowedTenantId, "https://attacker.trafficmanager.net/emea/", "Hi")]
    [InlineData(AllowedTenantId, AllowedTenantId, "https://smba.trafficmanager.net/emea/", "   ")]
    public async Task TeamsInboundHandler_DropsUnauthorizedMismatchedUntrustedOrEmptyMessages(
        string tenantId,
        string conversationTenantId,
        string serviceUrl,
        string text)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var recordingGenesys = new RecordingGenesysClient();
        (TeamsInboundHandler handler, _) = CreateInboundHandler(recordingGenesys);
        List<string> replies = [];

        MessageActivity activity = CreateMessageActivity(
            tenantId,
            conversationTenantId,
            "conv-123",
            serviceUrl,
            text);

        await handler.HandleActivityAsync(activity, RecordReply(replies), ct);

        Assert.Empty(recordingGenesys.Sent);
        Assert.Empty(replies);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task TeamsInboundHandler_AcceptsPersonalConversationScope(bool? isGroup)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var recordingGenesys = new RecordingGenesysClient();
        (TeamsInboundHandler handler, _) = CreateInboundHandler(recordingGenesys);
        List<string> replies = [];

        MessageActivity activity = CreateMessageActivity(
            AllowedTenantId,
            AllowedTenantId,
            "conv-personal",
            "https://smba.trafficmanager.net/emea/",
            "Hello from personal chat",
            conversationType: "personal",
            isGroup: isGroup);

        await handler.HandleActivityAsync(activity, RecordReply(replies), ct);

        Assert.Single(recordingGenesys.Sent);
        Assert.Empty(replies);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("personal", true)]
    [InlineData("groupChat", false)]
    [InlineData("groupChat", null)]
    [InlineData("channel", false)]
    [InlineData("channel", null)]
    public async Task TeamsInboundHandler_RejectsGroupAndChannelConversationScopes(
        string? conversationType,
        bool? isGroup)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int ownerThreadId = Environment.CurrentManagedThreadId;
        List<string?> rejectedReasons = [];

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (Environment.CurrentManagedThreadId == ownerThreadId
                && instrument.Meter.Name == BridgeMetrics.MeterName
                && instrument.Name == "bridge.inbound.rejected")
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

        using var localMetrics = new BridgeMetrics();
        var recordingGenesys = new RecordingGenesysClient();
        (TeamsInboundHandler handler, _) = CreateInboundHandler(recordingGenesys, metricsOverride: localMetrics);
        List<string> replies = [];

        MessageActivity activity = CreateMessageActivity(
            AllowedTenantId,
            AllowedTenantId,
            "conv-group-or-channel",
            "https://smba.trafficmanager.net/emea/",
            "Message in unsupported scope",
            conversationType: conversationType,
            isGroup: isGroup);

        await handler.HandleActivityAsync(activity, RecordReply(replies), ct);

        Assert.Empty(recordingGenesys.Sent);
        Assert.Empty(replies);
        Assert.Equal(["unsupported_conversation_scope"], rejectedReasons);
    }

    private static Func<string, CancellationToken, Task> RecordReply(List<string> replies)
    {
        return (text, _) =>
        {
            replies.Add(text);
            return Task.CompletedTask;
        };
    }

    private (TeamsInboundHandler Handler, RecipientIdCodec Codec) CreateInboundHandler(
        IGenesysClient genesysClient,
        int maxMessageTextLength = 4_000,
        BridgeMetrics? metricsOverride = null)
    {
        IOptions<BridgeOptions> options = Options.Create(new BridgeOptions
        {
            AllowedTenantId = AllowedTenantId,
            MaxMessageTextLength = maxMessageTextLength,
            Genesys = new GenesysOptions
            {
                IntegrationId = IntegrationId,
                WebhookSecret = WebhookSecret
            }
        });

        var serviceUrlValidator = new ServiceUrlValidator(options);
        var isolationGuard = new TenantIsolationGuard(options);
        var codec = new RecipientIdCodec(options, serviceUrlValidator);

        var handler = new TeamsInboundHandler(
            isolationGuard,
            serviceUrlValidator,
            codec,
            genesysClient,
            options,
            metricsOverride ?? _metrics,
            NullLogger<TeamsInboundHandler>.Instance);

        return (handler, codec);
    }

    private static MessageActivity CreateMessageActivity(
        string tenantId,
        string conversationTenantId,
        string conversationId,
        string serviceUrl,
        string text,
        string? attachmentContentType = null,
        string? conversationType = null,
        bool? isGroup = null)
    {
        Dictionary<string, object?> conversation = new()
        {
            ["id"] = conversationId,
            ["tenantId"] = conversationTenantId
        };

        if (conversationType is not null)
        {
            conversation["conversationType"] = conversationType;
        }

        if (isGroup.HasValue)
        {
            conversation["isGroup"] = isGroup.Value;
        }

        object payload = attachmentContentType is not null
            ? new
            {
                type = "message",
                id = "teams-msg-1",
                text,
                serviceUrl,
                from = new { id = "user-1", name = "Alice" },
                conversation,
                channelData = new { tenant = new { id = tenantId } },
                attachments = new[] { new { contentType = attachmentContentType, name = "file" } }
            }
            : new
            {
                type = "message",
                id = "teams-msg-1",
                text,
                serviceUrl,
                from = new { id = "user-1", name = "Alice" },
                conversation,
                channelData = new { tenant = new { id = tenantId } }
            };

        string json = JsonSerializer.Serialize(payload);

        CoreActivity core = JsonSerializer.Deserialize<CoreActivity>(json, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("Failed to deserialize CoreActivity.");
        return MessageActivity.FromActivity(core);
    }

    private sealed record SentGenesysMessage(
        string CorrelationRecipientId,
        string? SenderDisplayName,
        string Text,
        string? ExternalMessageId);

    private sealed class RecordingGenesysClient : IGenesysClient
    {
        public List<SentGenesysMessage> Sent { get; } = [];

        public Task SendInboundTextMessageAsync(
            string correlationRecipientId,
            string? senderDisplayName,
            string text,
            string? externalMessageId,
            CancellationToken cancellationToken)
        {
            Sent.Add(new SentGenesysMessage(correlationRecipientId, senderDisplayName, text, externalMessageId));
            return Task.CompletedTask;
        }
    }

    private sealed class FailingGenesysClient : IGenesysClient
    {
        public Task SendInboundTextMessageAsync(
            string correlationRecipientId,
            string? senderDisplayName,
            string text,
            string? externalMessageId,
            CancellationToken cancellationToken)
        {
            return Task.FromException(new HttpRequestException("Genesys unavailable", null, HttpStatusCode.ServiceUnavailable));
        }
    }

    private sealed class CaptureHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string? body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return responder(request, body);
        }
    }
}
