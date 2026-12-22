using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;

namespace TeamsGenesysBridge.Diagnostics;

public sealed class BridgeReadinessHealthCheck(
    IHostApplicationLifetime lifetime,
    IConfiguration configuration,
    IOptions<BridgeOptions> options) : IHealthCheck
{
    private const string SignedAssertionFilePathSourceType = "SignedAssertionFilePath";
    private const string FederatedTokenFileEnvVar = "AZURE_FEDERATED_TOKEN_FILE";

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested
            || lifetime.ApplicationStopped.IsCancellationRequested)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("Application is shutting down."));
        }

        _ = options.Value;

        IConfigurationSection credentialsSection = configuration.GetSection("AzureAd:ClientCredentials");
        foreach (IConfigurationSection entry in credentialsSection.GetChildren())
        {
            string? sourceType = entry["SourceType"];
            if (!string.Equals(sourceType, SignedAssertionFilePathSourceType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? tokenFilePath = entry["SignedAssertionFileDiskPath"];
            if (string.IsNullOrWhiteSpace(tokenFilePath))
            {
                tokenFilePath = Environment.GetEnvironmentVariable(FederatedTokenFileEnvVar);
            }

            if (string.IsNullOrWhiteSpace(tokenFilePath) || !File.Exists(tokenFilePath))
            {
                return Task.FromResult(
                    HealthCheckResult.Unhealthy("Workload Identity federated token file is missing."));
            }

            var fileInfo = new FileInfo(tokenFilePath);
            if (fileInfo.Length == 0)
            {
                return Task.FromResult(
                    HealthCheckResult.Unhealthy("Workload Identity federated token file is empty."));
            }
        }

        return Task.FromResult(HealthCheckResult.Healthy());
    }
}
