using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Security;

namespace TeamsGenesysBridge.Tests;

public sealed class GenesysSignatureValidatorTests
{
    private const string Secret = "super-secret-webhook-key";

    private readonly GenesysSignatureValidator _validator = new(Options.Create(new BridgeOptions
    {
        Genesys = new GenesysOptions { WebhookSecret = Secret }
    }));

    [Fact]
    public void IsValid_ReturnsTrueForValidHmacSha256Signature()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"id\":\"msg-1\",\"text\":\"hello\"}");
        string header = ComputeSignature(Secret, payload);

        Assert.True(_validator.IsValid(header, payload));
    }

    [Fact]
    public void IsValid_ReturnsFalseWhenPayloadIsTampered()
    {
        byte[] originalPayload = Encoding.UTF8.GetBytes("{\"id\":\"msg-1\",\"text\":\"hello\"}");
        byte[] tamperedPayload = Encoding.UTF8.GetBytes("{\"id\":\"msg-1\",\"text\":\"tampered\"}");
        string header = ComputeSignature(Secret, originalPayload);

        Assert.False(_validator.IsValid(header, tamperedPayload));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid-header")]
    [InlineData("sha256=not-valid-base64!!!")]
    public void IsValid_ReturnsFalseForMalformedHeaders(string? header)
    {
        byte[] payload = Encoding.UTF8.GetBytes("{}");

        Assert.False(_validator.IsValid(header, payload));
    }

    internal static string ComputeSignature(string secret, ReadOnlySpan<byte> payload)
    {
        byte[] hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return $"sha256={Convert.ToBase64String(hash)}";
    }
}
