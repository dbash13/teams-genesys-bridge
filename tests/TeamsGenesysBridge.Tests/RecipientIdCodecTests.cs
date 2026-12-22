using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Correlation;
using TeamsGenesysBridge.Security;

namespace TeamsGenesysBridge.Tests;

public sealed class RecipientIdCodecTests
{
    private readonly RecipientIdCodec _clientACodec = CreateCodec(
        tenantId: "11111111-1111-1111-1111-111111111111",
        integrationId: "integration-client-a",
        webhookSecret: "shared-secret-at-least-16-chars");

    [Theory]
    [InlineData("https://smba.trafficmanager.net/emea/", "https://smba.trafficmanager.net/emea")]
    [InlineData("https://api.botframework.com/", "https://api.botframework.com")]
    [InlineData("https://amer.ng.msg.teams.microsoft.com", "https://amer.ng.msg.teams.microsoft.com")]
    public void EncodeAndTryDecode_RoundTripsAllowedServiceUrls(string rawServiceUrl, string expectedNormalized)
    {
        var original = new TeamsConversationTarget(
            ConversationId: "a:1xYzAbCdEfGhIjKlMnOpQrStUvWxYz0123456789",
            ServiceUrl: new Uri(rawServiceUrl));

        string encoded = _clientACodec.Encode(original);
        bool decoded = _clientACodec.TryDecode(encoded, out TeamsConversationTarget? result);

        Assert.True(decoded);
        Assert.NotNull(result);
        Assert.Equal(original.ConversationId, result.ConversationId);
        Assert.Equal(new Uri(expectedNormalized), result.ServiceUrl);
    }

    [Fact]
    public void TryDecode_AcceptsTokensFromPreviousKeyDuringZeroDowntimeRotation()
    {
        RecipientIdCodec beforeRotation = CreateCodec(
            tenantId: "11111111-1111-1111-1111-111111111111",
            integrationId: "integration-client-a",
            webhookSecret: "webhook-secret-12345678",
            correlationSecret: "old-correlation-secret-01");

        RecipientIdCodec duringRotation = CreateCodec(
            tenantId: "11111111-1111-1111-1111-111111111111",
            integrationId: "integration-client-a",
            webhookSecret: "webhook-secret-12345678",
            correlationSecret: "new-correlation-secret-02",
            previousCorrelationSecret: "old-correlation-secret-01");

        var target = new TeamsConversationTarget("conv-open-chat", new Uri("https://smba.trafficmanager.net/emea"));
        string legacyToken = beforeRotation.Encode(target);
        string freshToken = duringRotation.Encode(target);

        Assert.NotEqual(legacyToken, freshToken);
        Assert.True(duringRotation.TryDecode(legacyToken, out TeamsConversationTarget? decodedLegacy));
        Assert.True(duringRotation.TryDecode(freshToken, out TeamsConversationTarget? decodedFresh));
        Assert.Equal("conv-open-chat", decodedLegacy.ConversationId);
        Assert.Equal("conv-open-chat", decodedFresh.ConversationId);
    }

    [Fact]
    public void ServiceUrlValidator_ConfigurationReplacesDefaultHostsWithoutMerging()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bridge:AllowedServiceUrlHosts:0"] = "custom.teams.example.com"
            })
            .Build();

        var bound = new BridgeOptions();
        config.GetSection(BridgeOptions.SectionName).Bind(bound);
        var validator = new ServiceUrlValidator(Options.Create(bound));

        Assert.True(validator.IsAllowed(new Uri("https://custom.teams.example.com/emea")));
        Assert.False(validator.IsAllowed(new Uri("https://smba.trafficmanager.net/emea")));
        Assert.False(validator.IsAllowed(new Uri("https://api.botframework.com/")));
    }

    [Fact]
    public void TryDecode_RejectsTamperedPayloadOrSignature()
    {
        string valid = _clientACodec.Encode(new TeamsConversationTarget(
            "conv-1",
            new Uri("https://smba.trafficmanager.net/emea")));

        char flipped = valid[^1] == 'A' ? 'B' : 'A';
        string tamperedSignature = string.Concat(valid.AsSpan(0, valid.Length - 1), flipped.ToString());

        Assert.False(_clientACodec.TryDecode(tamperedSignature, out _));
    }

    [Fact]
    public void TryDecode_RejectsTokenMintedForDifferentClient()
    {
        RecipientIdCodec clientBCodec = CreateCodec(
            tenantId: "22222222-2222-2222-2222-222222222222",
            integrationId: "integration-client-b",
            webhookSecret: "shared-secret-at-least-16-chars");

        string clientAToken = _clientACodec.Encode(new TeamsConversationTarget(
            "conv-client-a",
            new Uri("https://smba.trafficmanager.net/emea")));

        Assert.False(clientBCodec.TryDecode(clientAToken, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid-prefix")]
    [InlineData("v1.")]
    [InlineData("v1.cGF5bG9hZA")]
    [InlineData("v1.!!!not-base64!!!.!!!not-base64!!!")]
    public void TryDecode_ReturnsFalseForMalformedTokens(string? invalidRecipientId)
    {
        bool decoded = _clientACodec.TryDecode(invalidRecipientId, out TeamsConversationTarget? result);

        Assert.False(decoded);
        Assert.Null(result);
    }

    [Theory]
    [InlineData("http://smba.trafficmanager.net/emea")]
    [InlineData("https://attacker.trafficmanager.net/emea")]
    [InlineData("https://evil.example.com/emea")]
    [InlineData("https://eviltrafficmanager.net/emea")]
    [InlineData("https://127.0.0.1/emea")]
    [InlineData("https://localhost/emea")]
    [InlineData("https://smba.trafficmanager.net:8443/emea")]
    [InlineData("https://user:pass@smba.trafficmanager.net/emea")]
    [InlineData("https://smba.trafficmanager.net/emea?token=leak")]
    public void Encode_RejectsUntrustedOrUnsafeServiceUrl(string unsafeUrl)
    {
        var target = new TeamsConversationTarget("conv-1", new Uri(unsafeUrl));

        Assert.Throws<ArgumentException>(() => _clientACodec.Encode(target));
    }

    internal static RecipientIdCodec CreateCodec(
        string tenantId,
        string integrationId,
        string webhookSecret,
        string? correlationSecret = null,
        string? previousCorrelationSecret = null)
    {
        IOptions<BridgeOptions> options = Options.Create(new BridgeOptions
        {
            AllowedTenantId = tenantId,
            CorrelationSecret = correlationSecret,
            PreviousCorrelationSecret = previousCorrelationSecret,
            Genesys = new GenesysOptions
            {
                IntegrationId = integrationId,
                WebhookSecret = webhookSecret
            }
        });

        return new RecipientIdCodec(options, new ServiceUrlValidator(options));
    }
}
