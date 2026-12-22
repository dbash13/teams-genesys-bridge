using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;

namespace TeamsGenesysBridge.Security;

public sealed class GenesysSignatureValidator(IOptions<BridgeOptions> options)
{
    private const string SignaturePrefix = "sha256=";
    private readonly byte[] _secretBytes = Encoding.UTF8.GetBytes(options.Value.Genesys.WebhookSecret);

    public bool IsValid(string? signatureHeader, ReadOnlySpan<byte> payload)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader)
            || !signatureHeader.StartsWith(SignaturePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string providedBase64 = signatureHeader[SignaturePrefix.Length..];
        byte[] providedBytes;
        try
        {
            providedBytes = Convert.FromBase64String(providedBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        Span<byte> expectedHash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_secretBytes, payload, expectedHash);

        return CryptographicOperations.FixedTimeEquals(expectedHash, providedBytes);
    }
}
