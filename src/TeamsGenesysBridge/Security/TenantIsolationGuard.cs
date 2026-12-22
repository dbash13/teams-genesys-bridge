using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;

namespace TeamsGenesysBridge.Security;

public sealed class TenantIsolationGuard(IOptions<BridgeOptions> options)
{
    private readonly string _allowedTenantId = options.Value.AllowedTenantId.Trim();
    private readonly string _allowedIntegrationId = options.Value.Genesys.IntegrationId.Trim();

    public bool IsTenantAllowed(string? tenantId)
    {
        return !string.IsNullOrWhiteSpace(tenantId)
            && string.Equals(tenantId.Trim(), _allowedTenantId, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsInboundTenantAuthorized(string? activityTenantId, string? conversationTenantId)
    {
        string? normalizedActivityTenant = string.IsNullOrWhiteSpace(activityTenantId)
            ? null
            : activityTenantId.Trim();
        string? normalizedConversationTenant = string.IsNullOrWhiteSpace(conversationTenantId)
            ? null
            : conversationTenantId.Trim();

        if (normalizedActivityTenant is not null
            && normalizedConversationTenant is not null
            && !string.Equals(normalizedActivityTenant, normalizedConversationTenant, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? effectiveTenant = normalizedActivityTenant ?? normalizedConversationTenant;
        return IsTenantAllowed(effectiveTenant);
    }

    public bool IsIntegrationAllowed(string? integrationId)
    {
        return !string.IsNullOrWhiteSpace(integrationId)
            && string.Equals(integrationId.Trim(), _allowedIntegrationId, StringComparison.OrdinalIgnoreCase);
    }
}
