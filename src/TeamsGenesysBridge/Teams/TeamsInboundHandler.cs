using Microsoft.Extensions.Options;
using Microsoft.Teams.Apps;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Correlation;
using TeamsGenesysBridge.Diagnostics;
using TeamsGenesysBridge.Genesys;
using TeamsGenesysBridge.Security;

namespace TeamsGenesysBridge.Teams;

public sealed class TeamsInboundHandler(
    TenantIsolationGuard isolationGuard,
    ServiceUrlValidator serviceUrlValidator,
    RecipientIdCodec recipientIdCodec,
    IGenesysClient genesysClient,
    IOptions<BridgeOptions> options,
    ILogger<TeamsInboundHandler> logger)
{
    private readonly int _maxTextLength = options.Value.MaxMessageTextLength;

    public Task HandleMessageAsync(
        Context<MessageActivity> context,
        CancellationToken cancellationToken)
    {
        return HandleActivityAsync(context.Activity, cancellationToken);
    }

    public async Task HandleActivityAsync(
        MessageActivity activity,
        CancellationToken cancellationToken)
    {
        string? activityTenantId = activity.TenantId;
        string? conversationTenantId = activity.Conversation?.TenantId;
        if (!isolationGuard.IsInboundTenantAuthorized(activityTenantId, conversationTenantId))
        {
            logger.UnauthorizedTeamsTenant(
                LogSanitizer.Sanitize(activityTenantId),
                LogSanitizer.Sanitize(conversationTenantId));
            return;
        }

        if (string.IsNullOrWhiteSpace(activity.Text))
        {
            return;
        }

        string? conversationId = activity.Conversation?.Id;
        Uri? serviceUrl = activity.ServiceUrl;
        if (string.IsNullOrWhiteSpace(conversationId) || !serviceUrlValidator.IsAllowed(serviceUrl))
        {
            logger.UntrustedTeamsServiceUrl(LogSanitizer.Sanitize(serviceUrl?.ToString()));
            return;
        }

        string correlationRecipientId = recipientIdCodec.Encode(
            new TeamsConversationTarget(conversationId, serviceUrl!));

        string boundedText = GenesysClient.TruncatePreservingSurrogates(activity.Text, _maxTextLength);

        await genesysClient.SendInboundTextMessageAsync(
            correlationRecipientId,
            activity.From?.Name,
            boundedText,
            activity.Id,
            cancellationToken);
    }
}
