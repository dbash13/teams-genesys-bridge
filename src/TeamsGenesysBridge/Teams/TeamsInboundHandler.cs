using Microsoft.Extensions.Options;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema;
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
    BridgeMetrics metrics,
    ILogger<TeamsInboundHandler> logger)
{
    private readonly BridgeOptions _options = options.Value;

    public Task HandleMessageAsync(
        Context<MessageActivity> context,
        CancellationToken cancellationToken)
    {
        return HandleActivityAsync(
            context.Activity,
            (replyText, ct) => context.SendAsync(replyText, ct),
            cancellationToken);
    }

    public async Task HandleActivityAsync(
        MessageActivity activity,
        Func<string, CancellationToken, Task>? sendReplyAsync,
        CancellationToken cancellationToken)
    {
        string? activityTenantId = activity.TenantId;
        string? conversationTenantId = activity.Conversation?.TenantId;
        if (!isolationGuard.IsInboundTenantAuthorized(activityTenantId, conversationTenantId))
        {
            logger.UnauthorizedTeamsTenant(
                LogSanitizer.Sanitize(activityTenantId),
                LogSanitizer.Sanitize(conversationTenantId));
            metrics.RecordInboundRejected("unauthorized_tenant");
            return;
        }

        // Only 1:1 personal chats are supported; silently drop group/channel scopes to avoid leaking replies.
        var conversation = activity.Conversation;
        string? conversationType = conversation?.ConversationType is { } ct ? ct.ToString() : null;
        if (conversation?.IsGroup == true
            || (!string.IsNullOrWhiteSpace(conversationType)
                && !string.Equals(conversationType, "personal", StringComparison.OrdinalIgnoreCase)))
        {
            logger.UnsupportedTeamsConversationScope(
                LogSanitizer.Sanitize(conversationType),
                conversation?.IsGroup ?? false);
            metrics.RecordInboundRejected("unsupported_conversation_scope");
            return;
        }

        string? conversationId = activity.Conversation?.Id;
        Uri? serviceUrl = activity.ServiceUrl;
        if (string.IsNullOrWhiteSpace(conversationId) || !serviceUrlValidator.IsAllowed(serviceUrl))
        {
            logger.UntrustedTeamsServiceUrl(LogSanitizer.Sanitize(serviceUrl?.ToString()));
            metrics.RecordInboundRejected("untrusted_service_url");
            return;
        }

        string safeConversationId = LogSanitizer.Sanitize(conversationId);
        string safeMessageId = LogSanitizer.Sanitize(activity.Id);
        bool hasUnsupportedAttachments = HasUnsupportedAttachments(activity.Attachments);

        if (string.IsNullOrWhiteSpace(activity.Text))
        {
            if (hasUnsupportedAttachments)
            {
                metrics.RecordInboundRejected("attachment_without_text");
                await TrySendReplyAsync(sendReplyAsync, _options.UnsupportedAttachmentReply, safeConversationId, cancellationToken);
            }

            return;
        }

        string correlationRecipientId = recipientIdCodec.Encode(
            new TeamsConversationTarget(conversationId, serviceUrl!));

        bool wasTruncated = activity.Text.Length > _options.MaxMessageTextLength;
        string boundedText = GenesysClient.TruncatePreservingSurrogates(activity.Text, _options.MaxMessageTextLength);

        try
        {
            await genesysClient.SendInboundTextMessageAsync(
                correlationRecipientId,
                activity.From?.Name,
                boundedText,
                activity.Id,
                cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.InboundDeliveryFailed(ex, safeMessageId, safeConversationId);
            metrics.RecordInboundFailed();
            await TrySendReplyAsync(sendReplyAsync, _options.GenesysDeliveryFailedReply, safeConversationId, cancellationToken);
            return;
        }

        logger.InboundMessageForwarded(safeMessageId, safeConversationId);
        metrics.RecordInboundForwarded();

        if (wasTruncated)
        {
            await TrySendReplyAsync(sendReplyAsync, _options.MessageTooLongNotice, safeConversationId, cancellationToken);
        }

        if (hasUnsupportedAttachments)
        {
            await TrySendReplyAsync(sendReplyAsync, _options.UnsupportedAttachmentWithTextNotice, safeConversationId, cancellationToken);
        }
    }

    private static bool HasUnsupportedAttachments(IList<TeamsAttachment>? attachments)
    {
        if (attachments is null || attachments.Count == 0)
        {
            return false;
        }

        // Teams frequently includes a synthetic text/html attachment on normal formatted text messages.
        foreach (TeamsAttachment attachment in attachments)
        {
            if (!string.Equals(attachment.ContentType, "text/html", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task TrySendReplyAsync(
        Func<string, CancellationToken, Task>? sendReplyAsync,
        string? text,
        string safeConversationId,
        CancellationToken cancellationToken)
    {
        if (sendReplyAsync is null || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            await sendReplyAsync(text, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.TeamsFallbackReplyFailed(ex, safeConversationId);
        }
    }
}
