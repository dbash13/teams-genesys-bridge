using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Genesys;
using TeamsGenesysBridge.Security;

namespace TeamsGenesysBridge.Tests;

public sealed class BridgeSecurityAndResilienceTests
{
    [Fact]
    public void OptionsValidator_FailsClosedWhenAzureAdClientIdIsMissingInProduction()
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: new Dictionary<string, string?>());

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Failed);
        Assert.Contains("AzureAd:ClientId", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidator_FailsClosedWhenUnauthenticatedBypassIsEnabledInProduction()
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: new Dictionary<string, string?>
            {
                ["AzureAd:ClientId"] = "33333333-3333-3333-3333-333333333333",
                ["AzureAd:DangerouslyAllowUnauthenticatedRequests"] = "true"
            });

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Failed);
        Assert.Contains("DangerouslyAllowUnauthenticatedRequests", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidator_RejectsNonHttpsGenesysUrlsAndWeakSecrets()
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: new Dictionary<string, string?>
            {
                ["AzureAd:ClientId"] = "33333333-3333-3333-3333-333333333333"
            });

        BridgeOptions insecure = new()
        {
            AllowedTenantId = "11111111-1111-1111-1111-111111111111",
            Genesys = new GenesysOptions
            {
                ApiBaseUrl = "http://api.mypurecloud.ie",
                LoginBaseUrl = "https://login.mypurecloud.ie",
                IntegrationId = "int-1",
                ClientId = "cid",
                ClientSecret = "csecret",
                WebhookSecret = "too-short"
            }
        };

        ValidateOptionsResult result = validator.Validate(null, insecure);

        Assert.True(result.Failed);
        Assert.Contains("ApiBaseUrl", result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("WebhookSecret", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidator_RequiresKnownProxiesWhenForwardedHeadersEnabled()
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: new Dictionary<string, string?>
            {
                ["AzureAd:ClientId"] = "33333333-3333-3333-3333-333333333333"
            });

        BridgeOptions baseValid = CreateValidOptions();
        BridgeOptions withoutProxies = new()
        {
            AllowedTenantId = baseValid.AllowedTenantId,
            TrustForwardedHeaders = true,
            KnownProxies = [],
            Genesys = baseValid.Genesys
        };

        ValidateOptionsResult result = validator.Validate(null, withoutProxies);

        Assert.True(result.Failed);
        Assert.Contains("KnownProxies", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenesysAuthHandler_RefreshesTokenAndRetriesOnceOn401()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int oauthCalls = 0;
        using var oauthHandler = new GenesysTokenProviderTests.StubHttpMessageHandler(_ =>
        {
            int call = Interlocked.Increment(ref oauthCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"access_token\":\"tok-{call}\",\"expires_in\":300}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        using var oauthClient = new HttpClient(oauthHandler)
        {
            BaseAddress = new Uri("https://login.mypurecloud.ie/")
        };

        IOptions<BridgeOptions> options = Options.Create(CreateValidOptions());
        using var tokenProvider = new GenesysTokenProvider(
            new GenesysTokenProviderTests.SingleClientFactory(oauthClient),
            options,
            TimeProvider.System,
            NullLogger<GenesysTokenProvider>.Instance);

        List<string?> observedTokens = [];
        using var apiStub = new GenesysTokenProviderTests.StubHttpMessageHandler(req =>
        {
            string? bearer = req.Headers.Authorization?.Parameter;
            observedTokens.Add(bearer);

            return bearer == "tok-1"
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var authHandler = new GenesysAuthHandler(tokenProvider)
        {
            InnerHandler = apiStub
        };
        using var apiClient = new HttpClient(authHandler)
        {
            BaseAddress = new Uri("https://api.mypurecloud.ie/")
        };

        using HttpResponseMessage response = await apiClient.PostAsync(
            "api/v2/messages",
            new StringContent("{\"hello\":true}", Encoding.UTF8, "application/json"),
            ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["tok-1", "tok-2"], observedTokens);
        Assert.Equal(2, oauthCalls);
    }

    [Fact]
    public async Task GenesysTransientRetryHandler_RetriesOn503And429()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int attempts = 0;

        using var downstream = new GenesysTokenProviderTests.StubHttpMessageHandler(_ =>
        {
            int current = Interlocked.Increment(ref attempts);
            if (current == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            if (current == 2)
            {
                var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(10));
                return rateLimited;
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var retryHandler = new GenesysTransientRetryHandler(
            Options.Create(CreateValidOptions()),
            TimeProvider.System,
            NullLogger<GenesysTransientRetryHandler>.Instance)
        {
            InnerHandler = downstream
        };

        using var client = new HttpClient(retryHandler)
        {
            BaseAddress = new Uri("https://api.mypurecloud.ie/")
        };

        using HttpResponseMessage response = await client.PostAsync(
            "api/v2/test",
            new StringContent("{}", Encoding.UTF8, "application/json"),
            ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void LogSanitizer_StripsControlCharactersAndTruncates()
    {
        string malicious = "tenant-a\r\n[CRITICAL] Forged log entry\twith-tab";

        string sanitized = LogSanitizer.Sanitize(malicious, maxLength: 32);

        Assert.DoesNotContain("\r", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("\t", sanitized, StringComparison.Ordinal);
        Assert.True(sanitized.Length <= 32);
    }

    private static BridgeOptions CreateValidOptions()
    {
        return new BridgeOptions
        {
            AllowedTenantId = "11111111-1111-1111-1111-111111111111",
            Genesys = new GenesysOptions
            {
                ApiBaseUrl = "https://api.mypurecloud.ie",
                LoginBaseUrl = "https://login.mypurecloud.ie",
                IntegrationId = "integration-1",
                ClientId = "client-1",
                ClientSecret = "secret-1",
                WebhookSecret = "strong-webhook-secret-1234",
                MaxRetryAttempts = 2
            }
        };
    }

    private static BridgeOptionsValidator CreateValidator(
        string environmentName,
        IDictionary<string, string?> configValues)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        return new BridgeOptionsValidator(configuration, new StubHostEnvironment(environmentName));
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "TeamsGenesysBridge.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
