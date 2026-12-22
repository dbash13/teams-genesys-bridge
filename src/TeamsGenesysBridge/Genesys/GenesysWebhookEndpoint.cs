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
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        ILogger logger = loggerFactory.CreateLogger("GenesysWebhook");

        if (!request.HasJsonContentType())
        {
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        int maxPayloadBytes = options.Value.MaxRequestBodyBytes;
        if (request.ContentLength is { } contentLength && contentLength > maxPayloadBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        BodyReadResult bodyRead = await TryReadBodyAsync(request.Body, maxPayloadBytes, cancellationToken);
        if (bodyRead.IsTooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        byte[] rawBody = bodyRead.Bytes;
        string? signature = request.Headers[SignatureHeaderName].FirstOrDefault();

        if (!signatureValidator.IsValid(signature, rawBody))
        {
            logger.InvalidWebhookSignature();
            return Results.Unauthorized();
        }

        GenesysOutboundWebhookPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<GenesysOutboundWebhookPayload>(rawBody);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        if (payload is null)
        {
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
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!recipientIdCodec.TryDecode(payload.Channel?.To?.Id, out TeamsConversationTarget? target))
        {
            logger.InvalidWebhookCorrelationId();
            return Results.BadRequest();
        }

        await teamsProactiveSender.SendTextAsync(
            target.ConversationId,
            target.ServiceUrl,
            payload.Text,
            cancellationToken);

        return Results.Ok();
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
