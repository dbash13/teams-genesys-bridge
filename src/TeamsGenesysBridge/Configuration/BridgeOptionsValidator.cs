using System.Net;
using Microsoft.Extensions.Options;

namespace TeamsGenesysBridge.Configuration;

public sealed class BridgeOptionsValidator(
    IConfiguration configuration,
    IHostEnvironment environment) : IValidateOptions<BridgeOptions>
{
    private const int MinSecretLength = 16;

    public ValidateOptionsResult Validate(string? name, BridgeOptions options)
    {
        List<string> failures = [];

        if (!Guid.TryParse(options.AllowedTenantId, out Guid allowedTenantGuid)
            || allowedTenantGuid == Guid.Empty)
        {
            failures.Add("Bridge:AllowedTenantId must be a valid non-empty GUID.");
        }

        if (!string.IsNullOrEmpty(options.CorrelationSecret)
            && options.CorrelationSecret.Trim().Length < MinSecretLength)
        {
            failures.Add($"Bridge:CorrelationSecret must be at least {MinSecretLength} characters when provided.");
        }

        if (!string.IsNullOrEmpty(options.PreviousCorrelationSecret)
            && options.PreviousCorrelationSecret.Trim().Length < MinSecretLength)
        {
            failures.Add($"Bridge:PreviousCorrelationSecret must be at least {MinSecretLength} characters when provided.");
        }

        if (options.AllowedServiceUrlHosts is { Length: > 0 })
        {
            foreach (string hostEntry in options.AllowedServiceUrlHosts)
            {
                if (!IsValidHostPattern(hostEntry))
                {
                    failures.Add($"Bridge:AllowedServiceUrlHosts contains an invalid host entry '{hostEntry}'.");
                }
            }
        }

        if (options.MaxRequestBodyBytes is < 4_096 or > 4_194_304)
        {
            failures.Add("Bridge:MaxRequestBodyBytes must be between 4096 and 4194304.");
        }

        if (options.MaxMessageTextLength is < 1 or > 4_096)
        {
            failures.Add("Bridge:MaxMessageTextLength must be between 1 and 4096.");
        }

        if (options.PublicPort is < 1 or > 65535)
        {
            failures.Add("Bridge:PublicPort must be between 1 and 65535.");
        }

        if (options.ManagementPort is < 1 or > 65535)
        {
            failures.Add("Bridge:ManagementPort must be between 1 and 65535.");
        }
        else if (options.ManagementPort == options.PublicPort)
        {
            failures.Add("Bridge:ManagementPort must differ from Bridge:PublicPort.");
        }

        if (!environment.IsDevelopment())
        {
            string? allowedHosts = configuration["AllowedHosts"];
            string[] hostEntries = string.IsNullOrWhiteSpace(allowedHosts)
                ? []
                : allowedHosts.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            if (hostEntries.Length == 0
                || hostEntries.Any(entry => string.Equals(entry, "*", StringComparison.Ordinal)))
            {
                failures.Add("AllowedHosts must specify explicit hostnames outside the Development environment and cannot contain '*'.");
            }
        }

        if (options.ShutdownTimeoutSeconds is < 5 or > 300)
        {
            failures.Add("Bridge:ShutdownTimeoutSeconds must be between 5 and 300.");
        }

        if (options.TrustForwardedHeaders)
        {
            int nonEmptyProxies = options.KnownProxies?.Count(static p => !string.IsNullOrWhiteSpace(p)) ?? 0;
            int nonEmptyNetworks = options.KnownIPNetworks?.Count(static n => !string.IsNullOrWhiteSpace(n)) ?? 0;

            if (nonEmptyProxies == 0 && nonEmptyNetworks == 0)
            {
                failures.Add("Bridge:KnownProxies or Bridge:KnownIPNetworks must specify at least one proxy IP or CIDR network when Bridge:TrustForwardedHeaders is enabled.");
            }

            if (options.KnownProxies is not null)
            {
                foreach (string proxy in options.KnownProxies)
                {
                    if (!IPAddress.TryParse(proxy?.Trim(), out _))
                    {
                        failures.Add($"Bridge:KnownProxies contains an invalid IP address '{proxy}'.");
                    }
                }
            }

            if (options.KnownIPNetworks is not null)
            {
                foreach (string network in options.KnownIPNetworks)
                {
                    string? trimmed = network?.Trim();
                    if (string.IsNullOrEmpty(trimmed)
                        || !trimmed.Contains('/', StringComparison.Ordinal)
                        || !IPNetwork.TryParse(trimmed, out _))
                    {
                        failures.Add($"Bridge:KnownIPNetworks contains an invalid CIDR network '{network}'.");
                    }
                }
            }
        }

        ValidateGenesysOptions(options.Genesys, failures);
        ValidateAzureAdConfiguration(failures);

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateGenesysOptions(GenesysOptions? genesys, List<string> failures)
    {
        if (genesys is null)
        {
            failures.Add("Bridge:Genesys section is required.");
            return;
        }

        if (!IsStrictHttpsBaseUrl(genesys.ApiBaseUrl))
        {
            failures.Add("Bridge:Genesys:ApiBaseUrl must be a valid absolute HTTPS URL without credentials, query, or fragment.");
        }

        if (!IsStrictHttpsBaseUrl(genesys.LoginBaseUrl))
        {
            failures.Add("Bridge:Genesys:LoginBaseUrl must be a valid absolute HTTPS URL without credentials, query, or fragment.");
        }

        if (string.IsNullOrWhiteSpace(genesys.IntegrationId))
        {
            failures.Add("Bridge:Genesys:IntegrationId is required.");
        }

        if (string.IsNullOrWhiteSpace(genesys.ClientId))
        {
            failures.Add("Bridge:Genesys:ClientId is required.");
        }

        if (string.IsNullOrWhiteSpace(genesys.ClientSecret))
        {
            failures.Add("Bridge:Genesys:ClientSecret is required.");
        }

        if (string.IsNullOrWhiteSpace(genesys.WebhookSecret)
            || genesys.WebhookSecret.Trim().Length < MinSecretLength)
        {
            failures.Add($"Bridge:Genesys:WebhookSecret must be at least {MinSecretLength} characters.");
        }

        if (genesys.RequestTimeoutSeconds is < 1 or > 120)
        {
            failures.Add("Bridge:Genesys:RequestTimeoutSeconds must be between 1 and 120.");
        }

        if (genesys.MaxRetryAttempts is < 0 or > 5)
        {
            failures.Add("Bridge:Genesys:MaxRetryAttempts must be between 0 and 5.");
        }

        if (genesys.WebhookReplayWindowSeconds is < 1 or > 3600)
        {
            failures.Add("Bridge:Genesys:WebhookReplayWindowSeconds must be between 1 and 3600.");
        }
    }

    private void ValidateAzureAdConfiguration(List<string> failures)
    {
        bool allowUnauth = configuration.GetValue<bool>("AzureAd:DangerouslyAllowUnauthenticatedRequests");
        if (allowUnauth)
        {
            if (!environment.IsDevelopment())
            {
                failures.Add("AzureAd:DangerouslyAllowUnauthenticatedRequests cannot be enabled outside the Development environment.");
            }

            return;
        }

        string? clientId = configuration["AzureAd:ClientId"];
        if (!Guid.TryParse(clientId, out Guid clientGuid) || clientGuid == Guid.Empty)
        {
            failures.Add("AzureAd:ClientId must be a valid non-empty GUID.");
        }

        string? tenantId = configuration["AzureAd:TenantId"];
        if (!Guid.TryParse(tenantId, out Guid tenantGuid) || tenantGuid == Guid.Empty)
        {
            failures.Add("AzureAd:TenantId must be a valid non-empty GUID.");
        }

        IConfigurationSection[] credentialEntries = [.. configuration.GetSection("AzureAd:ClientCredentials").GetChildren()];
        if (credentialEntries.Length == 0)
        {
            if (!environment.IsDevelopment())
            {
                failures.Add("AzureAd:ClientCredentials must specify at least one credential outside the Development environment.");
            }

            return;
        }

        foreach (IConfigurationSection entry in credentialEntries)
        {
            string? sourceType = entry["SourceType"];
            if (string.Equals(sourceType, "SignedAssertionFilePath", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(sourceType, "Path", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(entry["CertificateDiskPath"]))
                {
                    failures.Add("AzureAd:ClientCredentials entry with SourceType 'Path' requires CertificateDiskPath.");
                }
            }
            else if (string.Equals(sourceType, "ClientSecret", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(entry["ClientSecret"]))
                {
                    failures.Add("AzureAd:ClientCredentials entry with SourceType 'ClientSecret' requires ClientSecret.");
                }
            }
            else
            {
                failures.Add($"AzureAd:ClientCredentials entry has unsupported or missing SourceType '{sourceType}'.");
            }
        }
    }

    private static bool IsStrictHttpsBaseUrl(string? rawUrl)
    {
        return !string.IsNullOrWhiteSpace(rawUrl)
            && Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment);
    }

    private static bool IsValidHostPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        string candidate = pattern.StartsWith('.') ? pattern[1..] : pattern;
        return candidate.Length > 0
            && !candidate.Contains('/')
            && !candidate.Contains(':')
            && Uri.CheckHostName(candidate) == UriHostNameType.Dns;
    }
}
