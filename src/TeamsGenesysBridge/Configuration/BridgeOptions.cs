namespace TeamsGenesysBridge.Configuration;

public sealed class BridgeOptions
{
    public const string SectionName = "Bridge";

    public static readonly string[] DefaultAllowedServiceUrlHosts =
    [
        "smba.trafficmanager.net",
        ".botframework.com",
        ".teams.microsoft.com"
    ];

    public string AllowedTenantId { get; init; } = string.Empty;

    public string? CorrelationSecret { get; init; }

    public string? PreviousCorrelationSecret { get; init; }

    // Kept empty so configuration binding replaces defaults instead of merging array indices.
    public string[] AllowedServiceUrlHosts { get; init; } = [];

    public int MaxRequestBodyBytes { get; init; } = 262_144;

    public int MaxMessageTextLength { get; init; } = 4_000;

    public int PublicPort { get; init; } = 8080;

    public int ManagementPort { get; init; } = 8081;

    public int ShutdownTimeoutSeconds { get; init; } = 20;

    public bool TrustForwardedHeaders { get; init; }

    public string[] KnownProxies { get; init; } = [];

    public string[] KnownIPNetworks { get; init; } = [];

    public string UnsupportedAttachmentReply { get; init; } =
        "Attachments without text are not currently supported. Please send a text message.";

    public string UnsupportedAttachmentWithTextNotice { get; init; } =
        "Your text was delivered, but file and image attachments are not currently supported.";

    public string GenesysDeliveryFailedReply { get; init; } =
        "Your message could not be delivered right now. Please try again in a moment.";

    public string MessageTooLongNotice { get; init; } =
        "Your message exceeded the maximum length and was truncated before delivery.";

    public GenesysOptions Genesys { get; init; } = new();
}

public sealed class GenesysOptions
{
    public string ApiBaseUrl { get; init; } = string.Empty;

    public string LoginBaseUrl { get; init; } = string.Empty;

    public string IntegrationId { get; init; } = string.Empty;

    public string ClientId { get; init; } = string.Empty;

    public string ClientSecret { get; init; } = string.Empty;

    public string WebhookSecret { get; init; } = string.Empty;

    public int RequestTimeoutSeconds { get; init; } = 10;

    public int MaxRetryAttempts { get; init; } = 2;

    public int WebhookReplayWindowSeconds { get; init; } = 300;

    public bool RequireWebhookTimestamp { get; init; }
}
