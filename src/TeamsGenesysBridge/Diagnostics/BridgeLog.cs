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
        EventId = 1003,
        Level = LogLevel.Information,
        Message = "Forwarded Teams message {MessageId} for conversation {ConversationId} to Genesys.")]
    public static partial void InboundMessageForwarded(
        this ILogger logger,
        string messageId,
        string conversationId);

    [LoggerMessage(
        EventId = 1004,
        Level = LogLevel.Error,
        Message = "Failed to deliver Teams message {MessageId} for conversation {ConversationId} to Genesys.")]
    public static partial void InboundDeliveryFailed(
        this ILogger logger,
        Exception exception,
        string messageId,
        string conversationId);

    [LoggerMessage(
        EventId = 1005,
        Level = LogLevel.Warning,
        Message = "Failed to send fallback reply in Teams for conversation {ConversationId}.")]
    public static partial void TeamsFallbackReplyFailed(
        this ILogger logger,
        Exception exception,
        string conversationId);

    [LoggerMessage(
        EventId = 1006,
        Level = LogLevel.Warning,
        Message = "Rejected Teams message from unsupported conversation scope (conversationType: {ConversationType}, isGroup: {IsGroup}).")]
    public static partial void UnsupportedTeamsConversationScope(
        this ILogger logger,
        string conversationType,
        bool isGroup);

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
        EventId = 2004,
        Level = LogLevel.Information,
        Message = "Delivered Genesys outbound message {MessageId} to Teams conversation {ConversationId}.")]
    public static partial void OutboundMessageDelivered(
        this ILogger logger,
        string messageId,
        string conversationId);

    [LoggerMessage(
        EventId = 2005,
        Level = LogLevel.Warning,
        Message = "Acknowledging Genesys webhook {MessageId} after permanent Teams HTTP {StatusCode} error for conversation {ConversationId}.")]
    public static partial void OutboundPermanentTeamsError(
        this ILogger logger,
        string messageId,
        int statusCode,
        string conversationId);

    [LoggerMessage(
        EventId = 2006,
        Level = LogLevel.Warning,
        Message = "Rejected Genesys webhook because channel.time timestamp is missing.")]
    public static partial void MissingWebhookTimestamp(this ILogger logger);

    [LoggerMessage(
        EventId = 2007,
        Level = LogLevel.Warning,
        Message = "Rejected Genesys webhook because channel.time timestamp '{Timestamp}' is invalid.")]
    public static partial void InvalidWebhookTimestamp(
        this ILogger logger,
        string timestamp);

    [LoggerMessage(
        EventId = 2008,
        Level = LogLevel.Warning,
        Message = "Rejected Genesys webhook because channel.time timestamp '{Timestamp}' is outside the allowed replay window.")]
    public static partial void ExpiredWebhookTimestamp(
        this ILogger logger,
        string timestamp);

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

    [LoggerMessage(
        EventId = 3005,
        Level = LogLevel.Warning,
        Message = "Genesys HTTP attempt timed out after {TimeoutSeconds} s; retrying attempt {NextAttempt}/{MaxRetries} after {DelayMs} ms.")]
    public static partial void GenesysTransientTimeoutRetry(
        this ILogger logger,
        int timeoutSeconds,
        int nextAttempt,
        int maxRetries,
        int delayMs);
}
