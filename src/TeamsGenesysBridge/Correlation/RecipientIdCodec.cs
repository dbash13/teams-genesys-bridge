using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Security;

namespace TeamsGenesysBridge.Correlation;

public sealed record TeamsConversationTarget(string ConversationId, Uri ServiceUrl);

public sealed class RecipientIdCodec
{
    private const string VersionPrefix = "v1.";
    private const char PayloadSeparator = '|';
    private const char SegmentSeparator = '.';
    private const int MacTagBytes = 16;

    private const string CommonServiceUrlPrefix = "https://smba.trafficmanager.net/";
    private const string CompactServiceUrlAlias = "@s/";

    private readonly ServiceUrlValidator _serviceUrlValidator;
    private readonly byte[] _primarySigningKey;
    private readonly byte[]? _previousSigningKey;

    public RecipientIdCodec(IOptions<BridgeOptions> options, ServiceUrlValidator serviceUrlValidator)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(serviceUrlValidator);

        BridgeOptions cfg = options.Value;
        _serviceUrlValidator = serviceUrlValidator;

        // Bind derived keys to this client's tenant and integration so correlation IDs cannot be replayed across clients.
        byte[] salt = Encoding.UTF8.GetBytes("teams-genesys-bridge:correlation-salt:v1");
        byte[] info = Encoding.UTF8.GetBytes(
            $"teams-genesys-bridge:recipient-id:v1|{cfg.AllowedTenantId.Trim().ToLowerInvariant()}|{cfg.Genesys.IntegrationId.Trim().ToLowerInvariant()}");

        string primaryMaster = !string.IsNullOrWhiteSpace(cfg.CorrelationSecret)
            ? cfg.CorrelationSecret.Trim()
            : cfg.Genesys.WebhookSecret;

        _primarySigningKey = DeriveKey(primaryMaster, salt, info);

        if (!string.IsNullOrWhiteSpace(cfg.PreviousCorrelationSecret))
        {
            _previousSigningKey = DeriveKey(cfg.PreviousCorrelationSecret.Trim(), salt, info);
        }
    }

    public string Encode(TeamsConversationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.ConversationId);

        if (!_serviceUrlValidator.IsAllowed(target.ServiceUrl))
        {
            throw new ArgumentException("ServiceUrl is not an allowed HTTPS Bot Framework endpoint.", nameof(target));
        }

        string compactServiceUrl = CompressServiceUrl(target.ServiceUrl);
        string payload = string.Concat(compactServiceUrl, PayloadSeparator, target.ConversationId);
        string encodedPayload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload));

        Span<byte> fullMac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        ComputePayloadMac(_primarySigningKey, encodedPayload, fullMac);
        string encodedTag = Base64Url.EncodeToString(fullMac[..MacTagBytes]);

        return string.Concat(VersionPrefix, encodedPayload, SegmentSeparator, encodedTag);
    }

    public bool TryDecode(string? recipientId, [NotNullWhen(true)] out TeamsConversationTarget? target)
    {
        target = null;

        if (string.IsNullOrWhiteSpace(recipientId)
            || !recipientId.StartsWith(VersionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> remainder = recipientId.AsSpan(VersionPrefix.Length);
        int dotIndex = remainder.IndexOf(SegmentSeparator);
        if (dotIndex <= 0 || dotIndex == remainder.Length - 1)
        {
            return false;
        }

        ReadOnlySpan<char> encodedPayloadSpan = remainder[..dotIndex];
        ReadOnlySpan<char> encodedTagSpan = remainder[(dotIndex + 1)..];
        if (encodedTagSpan.IndexOf(SegmentSeparator) >= 0)
        {
            return false;
        }

        byte[] providedTag;
        try
        {
            providedTag = Base64Url.DecodeFromChars(encodedTagSpan);
        }
        catch (FormatException)
        {
            return false;
        }

        if (providedTag.Length != MacTagBytes)
        {
            return false;
        }

        string encodedPayload = encodedPayloadSpan.ToString();
        if (!VerifyTag(encodedPayload, providedTag))
        {
            return false;
        }

        byte[] payloadBytes;
        try
        {
            payloadBytes = Base64Url.DecodeFromChars(encodedPayloadSpan);
        }
        catch (FormatException)
        {
            return false;
        }

        string payload = Encoding.UTF8.GetString(payloadBytes);
        int separatorIndex = payload.IndexOf(PayloadSeparator);
        if (separatorIndex <= 0 || separatorIndex == payload.Length - 1)
        {
            return false;
        }

        string serviceUrlRaw = ExpandServiceUrl(payload[..separatorIndex]);
        string conversationId = payload[(separatorIndex + 1)..];

        if (string.IsNullOrWhiteSpace(conversationId)
            || !Uri.TryCreate(serviceUrlRaw, UriKind.Absolute, out Uri? serviceUrl)
            || !_serviceUrlValidator.IsAllowed(serviceUrl))
        {
            return false;
        }

        target = new TeamsConversationTarget(conversationId, serviceUrl);
        return true;
    }

    private bool VerifyTag(string encodedPayload, ReadOnlySpan<byte> providedTag)
    {
        Span<byte> expectedFullMac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        ComputePayloadMac(_primarySigningKey, encodedPayload, expectedFullMac);
        if (CryptographicOperations.FixedTimeEquals(expectedFullMac[..MacTagBytes], providedTag))
        {
            return true;
        }

        if (_previousSigningKey is null)
        {
            return false;
        }

        ComputePayloadMac(_previousSigningKey, encodedPayload, expectedFullMac);
        return CryptographicOperations.FixedTimeEquals(expectedFullMac[..MacTagBytes], providedTag);
    }

    private static byte[] DeriveKey(string masterSecret, byte[] salt, byte[] info)
    {
        byte[] ikm = Encoding.UTF8.GetBytes(masterSecret);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, outputLength: 32, salt, info);
    }

    private static void ComputePayloadMac(byte[] signingKey, string encodedPayload, Span<byte> destination)
    {
        byte[] payloadAscii = Encoding.ASCII.GetBytes(encodedPayload);
        HMACSHA256.HashData(signingKey, payloadAscii, destination);
    }

    private static string CompressServiceUrl(Uri serviceUrl)
    {
        string normalized = serviceUrl.AbsoluteUri.TrimEnd('/');
        if (normalized.StartsWith(CommonServiceUrlPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat(CompactServiceUrlAlias, normalized.AsSpan(CommonServiceUrlPrefix.Length));
        }

        return normalized;
    }

    private static string ExpandServiceUrl(string raw)
    {
        if (raw.StartsWith(CompactServiceUrlAlias, StringComparison.Ordinal))
        {
            return string.Concat(CommonServiceUrlPrefix, raw.AsSpan(CompactServiceUrlAlias.Length));
        }

        return raw;
    }
}
