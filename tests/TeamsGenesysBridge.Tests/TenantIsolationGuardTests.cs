using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Security;

namespace TeamsGenesysBridge.Tests;

public sealed class TenantIsolationGuardTests
{
    private const string AllowedTenant = "11111111-1111-1111-1111-111111111111";

    private readonly TenantIsolationGuard _guard = new(Options.Create(new BridgeOptions
    {
        AllowedTenantId = AllowedTenant,
        Genesys = new GenesysOptions
        {
            IntegrationId = "22222222-2222-2222-2222-222222222222"
        }
    }));

    [Theory]
    [InlineData("11111111-1111-1111-1111-111111111111", true)]
    [InlineData(" 11111111-1111-1111-1111-111111111111 ", true)]
    [InlineData("99999999-9999-9999-9999-999999999999", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsTenantAllowed_EnforcesConfiguredTenant(string? tenantId, bool expected)
    {
        Assert.Equal(expected, _guard.IsTenantAllowed(tenantId));
    }

    [Theory]
    [InlineData(AllowedTenant, AllowedTenant, true)]
    [InlineData(AllowedTenant, null, true)]
    [InlineData(null, AllowedTenant, true)]
    [InlineData(AllowedTenant, "99999999-9999-9999-9999-999999999999", false)]
    [InlineData("99999999-9999-9999-9999-999999999999", AllowedTenant, false)]
    [InlineData(null, null, false)]
    public void IsInboundTenantAuthorized_RejectsMismatchedOrForeignTenants(
        string? activityTenantId,
        string? conversationTenantId,
        bool expected)
    {
        Assert.Equal(expected, _guard.IsInboundTenantAuthorized(activityTenantId, conversationTenantId));
    }

    [Theory]
    [InlineData("22222222-2222-2222-2222-222222222222", true)]
    [InlineData("33333333-3333-3333-3333-333333333333", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsIntegrationAllowed_EnforcesConfiguredIntegration(string? integrationId, bool expected)
    {
        Assert.Equal(expected, _guard.IsIntegrationAllowed(integrationId));
    }
}
