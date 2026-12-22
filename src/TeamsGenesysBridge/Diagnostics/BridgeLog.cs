namespace TeamsGenesysBridge.Diagnostics;

internal static partial class BridgeLog
{
    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Warning,
        Message = "Rejected Teams message from unauthorized or mismatched tenant (activityTenant: {ActivityTenantId}, conversationTenant: {ConversationTenantId}).")]
    public static partial void UnauthorizedTeamsTenant(
        this ILogger logger,
        string activityTenantId,
        string conversationTenantId);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Warning,
        Message = "Rejected Teams message due to missing conversation ID or untrusted ServiceUrl {ServiceUrl}.")]
    public static partial void UntrustedTeamsServiceUrl(
        this ILogger logger,
        string serviceUrl);

    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Warning,
        Message = "Rejected Genesys webhook due to invalid HMAC signature.")]
    public static partial void InvalidWebhookSignature(this ILogger logger);

    [LoggerMessage(
        EventId = 2002,
        Level = LogLevel.Warning,
        Message = "Rejected Genesys webhook for unexpected integration {IntegrationId}.")]
    public static partial void UnexpectedWebhookIntegration(
        this ILogger logger,
        string integrationId);

    [LoggerMessage(
        EventId = 2003,
        Level = LogLevel.Warning,
        Message = "Rejected Genesys webhook with invalid or untrusted correlation recipient ID.")]
    public static partial void InvalidWebhookCorrelationId(this ILogger logger);

    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Error,
        Message = "Genesys OAuth token acquisition failed with HTTP {StatusCode} (ININ-Correlation-Id: {CorrelationId}).")]
    public static partial void GenesysOAuthFailed(
        this ILogger logger,
        int statusCode,
        string correlationId);

    [LoggerMessage(
        EventId = 3002,
        Level = LogLevel.Error,
        Message = "Genesys inbound Open Messaging call failed with HTTP {StatusCode} (ININ-Correlation-Id: {CorrelationId}).")]
    public static partial void GenesysInboundFailed(
        this ILogger logger,
        int statusCode,
        string correlationId);

    [LoggerMessage(
        EventId = 3003,
        Level = LogLevel.Warning,
        Message = "Transient HTTP {StatusCode} from Genesys; retrying attempt {NextAttempt}/{MaxRetries} after {DelayMs} ms.")]
    public static partial void GenesysTransientHttpRetry(
        this ILogger logger,
        int statusCode,
        int nextAttempt,
        int maxRetries,
        int delayMs);

    [LoggerMessage(
        EventId = 3004,
        Level = LogLevel.Warning,
        Message = "Transient network error calling Genesys; retrying attempt {NextAttempt}/{MaxRetries} after {DelayMs} ms.")]
    public static partial void GenesysTransientNetworkRetry(
        this ILogger logger,
        Exception exception,
        int nextAttempt,
        int maxRetries,
        int delayMs);
}
