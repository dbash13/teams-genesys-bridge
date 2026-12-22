using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Diagnostics;
using TeamsGenesysBridge.Security;

namespace TeamsGenesysBridge.Genesys;

public interface IGenesysClient
{
    Task SendInboundTextMessageAsync(
        string correlationRecipientId,
        string? senderDisplayName,
        string text,
        string? externalMessageId,
        CancellationToken cancellationToken);
}

public sealed class GenesysClient(
    HttpClient httpClient,
    IOptions<BridgeOptions> options,
    TimeProvider timeProvider,
    ILogger<GenesysClient> logger) : IGenesysClient
{
    private const string CorrelationHeader = "ININ-Correlation-Id";
    private const int MaxNicknameLength = 128;
    private const int MaxExternalMessageIdLength = 128;

    private readonly string _integrationId = options.Value.Genesys.IntegrationId.Trim();
    private readonly int _maxTextLength = options.Value.MaxMessageTextLength;

    public async Task SendInboundTextMessageAsync(
        string correlationRecipientId,
        string? senderDisplayName,
        string text,
        string? externalMessageId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationRecipientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        string boundedText = TruncatePreservingSurrogates(text, _maxTextLength);
        string boundedNickname = string.IsNullOrWhiteSpace(senderDisplayName)
            ? "Teams User"
            : TruncatePreservingSurrogates(senderDisplayName.Trim(), MaxNicknameLength);
        string boundedMessageId = string.IsNullOrWhiteSpace(externalMessageId)
            ? Guid.NewGuid().ToString("N")
            : TruncatePreservingSurrogates(externalMessageId.Trim(), MaxExternalMessageIdLength);

        var payload = new InboundOpenMessageRequest(
            Channel: new InboundOpenChannel(
                MessageId: boundedMessageId,
                From: new InboundOpenFrom(
                    Nickname: boundedNickname,
                    Id: correlationRecipientId,
                    IdType: "Opaque"),
                Time: timeProvider.GetUtcNow().ToString("O")),
            Text: boundedText);

        string path = $"api/v2/conversations/messages/{Uri.EscapeDataString(_integrationId)}/inbound/open/message";
        using HttpResponseMessage response = await httpClient.PostAsJsonAsync(path, payload, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string genesysCorrelationId = LogSanitizer.Sanitize(
                response.Headers.TryGetValues(CorrelationHeader, out IEnumerable<string>? values)
                    ? values.FirstOrDefault()
                    : null);
            logger.GenesysInboundFailed((int)response.StatusCode, genesysCorrelationId);
            response.EnsureSuccessStatusCode();
        }
    }

    internal static string TruncatePreservingSurrogates(string value, int maxChars)
    {
        if (value.Length <= maxChars)
        {
            return value;
        }

        int length = maxChars;
        if (length > 0 && char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }

        return value[..length];
    }

    private sealed record InboundOpenMessageRequest(
        [property: JsonPropertyName("channel")] InboundOpenChannel Channel,
        [property: JsonPropertyName("text")] string Text);

    private sealed record InboundOpenChannel(
        [property: JsonPropertyName("messageId")] string MessageId,
        [property: JsonPropertyName("from")] InboundOpenFrom From,
        [property: JsonPropertyName("time")] string Time);

    private sealed record InboundOpenFrom(
        [property: JsonPropertyName("nickname")] string Nickname,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("idType")] string IdType);
}
