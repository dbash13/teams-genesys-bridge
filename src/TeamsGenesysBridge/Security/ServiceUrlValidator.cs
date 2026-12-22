using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;

namespace TeamsGenesysBridge.Security;

public sealed class ServiceUrlValidator(IOptions<BridgeOptions> options)
{
    private readonly string[] _allowedPatterns = ResolvePatterns(options.Value.AllowedServiceUrlHosts);

    private static string[] ResolvePatterns(string[]? configuredHosts)
    {
        string[] source = configuredHosts is { Length: > 0 }
            ? configuredHosts
            : BridgeOptions.DefaultAllowedServiceUrlHosts;

        return source
            .Select(h => h.Trim())
            .Where(h => h.Length > 0)
            .ToArray();
    }

    public bool IsAllowed(Uri? serviceUrl)
    {
        if (serviceUrl is null
            || !serviceUrl.IsAbsoluteUri
            || serviceUrl.Scheme != Uri.UriSchemeHttps
            || !serviceUrl.IsDefaultPort
            || !string.IsNullOrEmpty(serviceUrl.UserInfo)
            || !string.IsNullOrEmpty(serviceUrl.Query)
            || !string.IsNullOrEmpty(serviceUrl.Fragment)
            || serviceUrl.HostNameType != UriHostNameType.Dns)
        {
            return false;
        }

        string host = serviceUrl.IdnHost;
        if (string.IsNullOrWhiteSpace(host)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string pattern in _allowedPatterns)
        {
            if (pattern.StartsWith('.'))
            {
                if (host.Length > pattern.Length
                    && host.EndsWith(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
