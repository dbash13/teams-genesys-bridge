using System.Text.Json.Serialization;

namespace TeamsGenesysBridge.Genesys;

public sealed record GenesysOutboundWebhookPayload(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("direction")] string? Direction,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("channel")] GenesysWebhookChannel? Channel);

public sealed record GenesysWebhookChannel(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("to")] GenesysWebhookParticipant? To,
    [property: JsonPropertyName("from")] GenesysWebhookParticipant? From,
    [property: JsonPropertyName("time")] string? Time = null);

public sealed record GenesysWebhookParticipant(
    [property: JsonPropertyName("id")] string? Id);
