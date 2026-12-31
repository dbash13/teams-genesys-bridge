using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Correlation;
using TeamsGenesysBridge.Diagnostics;
using TeamsGenesysBridge.Security;
using TeamsGenesysBridge.Teams;

namespace TeamsGenesysBridge.Genesys;

public static class GenesysWebhookEndpoint
{
    public const string SignatureHeaderName = "X-Hub-Signature-256";

    public static IEndpointRouteBuilder MapGenesysWebhook(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/genesys/webhook", HandleAsync);
        return endpoints;
    }

    private static async Task<IResult> HandleAsync(
        HttpRequest request,
        IOptions<BridgeOptions> options,
        GenesysSignatureValidator signatureValidator,
        TenantIsolationGuard isolationGuard,
        RecipientIdCodec recipientIdCodec,
        ITeamsProactiveSender teamsProactiveSender,
        BridgeMetrics metrics,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        ILogger logger = loggerFactory.CreateLogger("GenesysWebhook");

        if (!request.HasJsonContentType())
        {
            metrics.RecordOutboundRejected("unsupported_media_type");
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        int maxPayloadBytes = options.Value.MaxRequestBodyBytes;
        if (request.ContentLength is { } contentLength && contentLength > maxPayloadBytes)
        {
            metrics.RecordOutboundRejected("payload_too_large");
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        BodyReadResult bodyRead = await TryReadBodyAsync(request.Body, maxPayloadBytes, cancellationToken);
        if (bodyRead.IsTooLarge)
        {
            metrics.RecordOutboundRejected("payload_too_large");
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        byte[] rawBody = bodyRead.Bytes;
        string? signature = request.Headers[SignatureHeaderName].FirstOrDefault();

        if (!signatureValidator.IsValid(signature, rawBody))
        {
            logger.InvalidWebhookSignature();
            metrics.RecordOutboundRejected("invalid_signature");
            return Results.Unauthorized();
        }

        GenesysOutboundWebhookPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<GenesysOutboundWebhookPayload>(rawBody);
        }
        catch (JsonException)
        {
            metrics.RecordOutboundRejected("invalid_json");
            return Results.BadRequest();
        }

        if (payload is null)
        {
            metrics.RecordOutboundRejected("empty_payload");
            return Results.BadRequest();
        }

        // Genesys may deliver non-text events (e.g. delivery receipts) on the same webhook URL.
        if (!string.Equals(payload.Direction, "Outbound", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(payload.Type, "Text", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(payload.Text))
        {
            return Results.Ok();
        }

        if (!isolationGuard.IsIntegrationAllowed(payload.Channel?.Id))
        {
            logger.UnexpectedWebhookIntegration(LogSanitizer.Sanitize(payload.Channel?.Id));
            metrics.RecordOutboundRejected("unexpected_integration");
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        string? eventTimeRaw = payload.Channel?.Time;
        if (string.IsNullOrWhiteSpace(eventTimeRaw))
        {
            if (options.Value.Genesys.RequireWebhookTimestamp)
            {
                logger.MissingWebhookTimestamp();
                metrics.RecordOutboundRejected("missing_timestamp");
                return Results.BadRequest();
            }
        }
        else
        {
            if (!DateTimeOffset.TryParse(
                eventTimeRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset eventTime))
            {
                logger.InvalidWebhookTimestamp(LogSanitizer.Sanitize(eventTimeRaw));
                metrics.RecordOutboundRejected("invalid_timestamp");
                return Results.BadRequest();
            }

            TimeSpan skew = timeProvider.GetUtcNow() - eventTime;
            TimeSpan window = TimeSpan.FromSeconds(options.Value.Genesys.WebhookReplayWindowSeconds);
            if (skew > window || skew < -window)
            {
                logger.ExpiredWebhookTimestamp(LogSanitizer.Sanitize(eventTimeRaw));
                metrics.RecordOutboundRejected("timestamp_outside_window");
                return Results.Unauthorized();
            }
        }

        if (!recipientIdCodec.TryDecode(payload.Channel?.To?.Id, out TeamsConversationTarget? target))
        {
            logger.InvalidWebhookCorrelationId();
            metrics.RecordOutboundRejected("invalid_correlation_id");
            return Results.BadRequest();
        }

        string safeMessageId = LogSanitizer.Sanitize(payload.Id);
        string safeConversationId = LogSanitizer.Sanitize(target.ConversationId);

        try
        {
            await teamsProactiveSender.SendTextAsync(
                target.ConversationId,
                target.ServiceUrl,
                payload.Text,
                cancellationToken);
        }
        catch (HttpRequestException ex) when (IsPermanentTeamsClientError(ex.StatusCode))
        {
            // Acknowledge permanent Teams 4xx errors (e.g. user blocked bot or conversation gone) so Genesys does not retry 5 times.
            int statusCode = (int)ex.StatusCode!.Value;
            logger.OutboundPermanentTeamsError(safeMessageId, statusCode, safeConversationId);
            metrics.RecordOutboundPermanentTeamsError(statusCode);
            return Results.Ok();
        }

        logger.OutboundMessageDelivered(safeMessageId, safeConversationId);
        metrics.RecordOutboundDelivered();

        return Results.Ok();
    }

    private static bool IsPermanentTeamsClientError(HttpStatusCode? statusCode)
    {
        return statusCode is HttpStatusCode.BadRequest
            or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound
            or HttpStatusCode.Gone;
    }

    private static async Task<BodyReadResult> TryReadBodyAsync(
        Stream body,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int totalRead = 0;

        while (true)
        {
            int bytesRead = await body.ReadAsync(chunk, cancellationToken);
            if (bytesRead == 0)
            {
                break;
            }

            totalRead += bytesRead;
            if (totalRead > maxBytes)
            {
                return BodyReadResult.TooLarge();
            }

            buffer.Write(chunk, 0, bytesRead);
        }

        return BodyReadResult.Success(buffer.ToArray());
    }

    private readonly record struct BodyReadResult(byte[] Bytes, bool IsTooLarge)
    {
        public static BodyReadResult Success(byte[] bytes) => new(bytes, false);
        public static BodyReadResult TooLarge() => new([], true);
    }
}
