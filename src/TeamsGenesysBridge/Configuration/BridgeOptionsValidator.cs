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

        if (options.ShutdownTimeoutSeconds is < 5 or > 300)
        {
            failures.Add("Bridge:ShutdownTimeoutSeconds must be between 5 and 300.");
        }

        if (options.TrustForwardedHeaders)
        {
            if (options.KnownProxies is null || options.KnownProxies.Length == 0)
            {
                failures.Add("Bridge:KnownProxies must specify at least one proxy IP when Bridge:TrustForwardedHeaders is enabled.");
            }
            else
            {
                foreach (string proxy in options.KnownProxies)
                {
                    if (!IPAddress.TryParse(proxy, out _))
                    {
                        failures.Add($"Bridge:KnownProxies contains an invalid IP address '{proxy}'.");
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
