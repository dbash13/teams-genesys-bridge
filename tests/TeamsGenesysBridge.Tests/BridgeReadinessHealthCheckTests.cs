using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Diagnostics;

namespace TeamsGenesysBridge.Tests;

public sealed class BridgeReadinessHealthCheckTests
{
    [Fact]
    public async Task CheckHealthAsync_ReturnsHealthyWhenRunningWithoutFederatedFile()
    {
        using var lifetime = new StubApplicationLifetime();
        BridgeReadinessHealthCheck check = CreateCheck(lifetime, new Dictionary<string, string?>());

        HealthCheckResult result = await check.CheckHealthAsync(
            new HealthCheckContext(),
            TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task CheckHealthAsync_ReturnsUnhealthyWhenApplicationIsStopping()
    {
        using var lifetime = new StubApplicationLifetime();
        BridgeReadinessHealthCheck check = CreateCheck(lifetime, new Dictionary<string, string?>());

        lifetime.TriggerStopping();

        HealthCheckResult result = await check.CheckHealthAsync(
            new HealthCheckContext(),
            TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task CheckHealthAsync_ReturnsUnhealthyWhenFederatedTokenFileIsMissingOrEmpty()
    {
        using var lifetime = new StubApplicationLifetime();
        string missingPath = Path.Combine(Path.GetTempPath(), $"missing-wi-token-{Guid.NewGuid():N}");

        BridgeReadinessHealthCheck missingCheck = CreateCheck(lifetime, new Dictionary<string, string?>
        {
            ["AzureAd:ClientCredentials:0:SourceType"] = "SignedAssertionFilePath",
            ["AzureAd:ClientCredentials:0:SignedAssertionFileDiskPath"] = missingPath
        });

        HealthCheckResult missingResult = await missingCheck.CheckHealthAsync(
            new HealthCheckContext(),
            TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, missingResult.Status);

        string emptyFile = Path.Combine(Path.GetTempPath(), $"empty-wi-token-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllTextAsync(emptyFile, string.Empty, TestContext.Current.CancellationToken);

            BridgeReadinessHealthCheck emptyCheck = CreateCheck(lifetime, new Dictionary<string, string?>
            {
                ["AzureAd:ClientCredentials:0:SourceType"] = "SignedAssertionFilePath",
                ["AzureAd:ClientCredentials:0:SignedAssertionFileDiskPath"] = emptyFile
            });

            HealthCheckResult emptyResult = await emptyCheck.CheckHealthAsync(
                new HealthCheckContext(),
                TestContext.Current.CancellationToken);

            Assert.Equal(HealthStatus.Unhealthy, emptyResult.Status);
        }
        finally
        {
            File.Delete(emptyFile);
        }
    }

    [Fact]
    public async Task CheckHealthAsync_ReturnsHealthyWhenFederatedTokenFileExistsAndIsPopulated()
    {
        using var lifetime = new StubApplicationLifetime();
        string tokenFile = Path.Combine(Path.GetTempPath(), $"valid-wi-token-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllTextAsync(tokenFile, "projected-jwt-assertion", TestContext.Current.CancellationToken);

            BridgeReadinessHealthCheck check = CreateCheck(lifetime, new Dictionary<string, string?>
            {
                ["AzureAd:ClientCredentials:0:SourceType"] = "SignedAssertionFilePath",
                ["AzureAd:ClientCredentials:0:SignedAssertionFileDiskPath"] = tokenFile
            });

            HealthCheckResult result = await check.CheckHealthAsync(
                new HealthCheckContext(),
                TestContext.Current.CancellationToken);

            Assert.Equal(HealthStatus.Healthy, result.Status);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    private static BridgeReadinessHealthCheck CreateCheck(
        IHostApplicationLifetime lifetime,
        IDictionary<string, string?> configValues)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        return new BridgeReadinessHealthCheck(lifetime, configuration, Options.Create(new BridgeOptions()));
    }

    private sealed class StubApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;

        public void TriggerStopping() => _stopping.Cancel();
        public void StopApplication() => _stopping.Cancel();

        public void Dispose()
        {
            _started.Dispose();
            _stopping.Dispose();
            _stopped.Dispose();
        }
    }
}
