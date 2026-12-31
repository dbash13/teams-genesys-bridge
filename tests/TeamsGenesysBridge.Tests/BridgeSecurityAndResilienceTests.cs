using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
    public void OptionsValidator_SucceedsWithValidProductionConfiguration()
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: CreateValidProductionConfig());

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void OptionsValidator_FailsClosedWhenAzureAdClientIdIsMissingInProduction()
    {
        Dictionary<string, string?> config = CreateValidProductionConfig();
        config.Remove("AzureAd:ClientId");

        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: config);

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Failed);
        Assert.Contains("AzureAd:ClientId", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidator_FailsClosedWhenUnauthenticatedBypassIsEnabledInProduction()
    {
        Dictionary<string, string?> config = CreateValidProductionConfig();
        config["AzureAd:DangerouslyAllowUnauthenticatedRequests"] = "true";

        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: config);

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Failed);
        Assert.Contains("DangerouslyAllowUnauthenticatedRequests", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidator_RejectsNonHttpsGenesysUrlsAndWeakSecrets()
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: CreateValidProductionConfig());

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
    public void OptionsValidator_RequiresKnownProxiesOrNetworksWhenForwardedHeadersEnabled()
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: CreateValidProductionConfig());

        BridgeOptions baseValid = CreateValidOptions();
        BridgeOptions withoutProxies = new()
        {
            AllowedTenantId = baseValid.AllowedTenantId,
            TrustForwardedHeaders = true,
            KnownProxies = [],
            KnownIPNetworks = [],
            Genesys = baseValid.Genesys
        };

        ValidateOptionsResult result = validator.Validate(null, withoutProxies);

        Assert.True(result.Failed);
        Assert.Contains("KnownProxies", result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("KnownIPNetworks", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidator_AcceptsKnownIPNetworksCidrWhenKnownProxiesEmpty()
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: CreateValidProductionConfig());

        BridgeOptions baseValid = CreateValidOptions();
        BridgeOptions withNetwork = new()
        {
            AllowedTenantId = baseValid.AllowedTenantId,
            TrustForwardedHeaders = true,
            KnownProxies = [],
            KnownIPNetworks = ["10.244.0.0/16"],
            Genesys = baseValid.Genesys
        };

        ValidateOptionsResult result = validator.Validate(null, withNetwork);

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData("10.244.0.0")]
    [InlineData("invalid/cidr")]
    [InlineData("10.244.0.0/99")]
    public void OptionsValidator_RejectsMalformedKnownIPNetworks(string invalidCidr)
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: CreateValidProductionConfig());

        BridgeOptions baseValid = CreateValidOptions();
        BridgeOptions withBadNetwork = new()
        {
            AllowedTenantId = baseValid.AllowedTenantId,
            TrustForwardedHeaders = true,
            KnownIPNetworks = [invalidCidr],
            Genesys = baseValid.Genesys
        };

        ValidateOptionsResult result = validator.Validate(null, withBadNetwork);

        Assert.True(result.Failed);
        Assert.Contains("KnownIPNetworks", result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("*")]
    [InlineData(" * ")]
    [InlineData("bridge.example.com;*")]
    public void OptionsValidator_RejectsWildcardOrEmptyAllowedHostsInProduction(string? allowedHosts)
    {
        Dictionary<string, string?> config = CreateValidProductionConfig();
        config["AllowedHosts"] = allowedHosts;

        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: config);

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Failed);
        Assert.Contains("AllowedHosts", result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("")]
    public void OptionsValidator_AllowsPermissiveAllowedHostsInDevelopment(string allowedHosts)
    {
        Dictionary<string, string?> config = CreateValidProductionConfig();
        config["AllowedHosts"] = allowedHosts;

        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Development,
            configValues: config);

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData("bridge.example.com")]
    [InlineData("*.example.com;localhost")]
    public void OptionsValidator_AcceptsExplicitAllowedHostsInProduction(string allowedHosts)
    {
        Dictionary<string, string?> config = CreateValidProductionConfig();
        config["AllowedHosts"] = allowedHosts;

        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: config);

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(0, 8081)]
    [InlineData(-1, 8081)]
    [InlineData(65536, 8081)]
    [InlineData(8080, 0)]
    [InlineData(8080, 65536)]
    [InlineData(8080, 8080)]
    public void OptionsValidator_RejectsInvalidOrCollidingPorts(int publicPort, int managementPort)
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: CreateValidProductionConfig());

        BridgeOptions baseValid = CreateValidOptions();
        BridgeOptions invalidPorts = new()
        {
            AllowedTenantId = baseValid.AllowedTenantId,
            PublicPort = publicPort,
            ManagementPort = managementPort,
            Genesys = baseValid.Genesys
        };

        ValidateOptionsResult result = validator.Validate(null, invalidPorts);

        Assert.True(result.Failed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void OptionsValidator_RejectsMissingOrInvalidAzureAdTenantId(string? tenantId)
    {
        Dictionary<string, string?> config = CreateValidProductionConfig();
        config["AzureAd:TenantId"] = tenantId;

        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: config);

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Failed);
        Assert.Contains("AzureAd:TenantId", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidator_RejectsMissingClientCredentialsInProduction()
    {
        Dictionary<string, string?> config = CreateValidProductionConfig();
        config.Remove("AzureAd:ClientCredentials:0:SourceType");
        config.Remove("AzureAd:ClientCredentials:0:ClientSecret");

        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: config);

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Failed);
        Assert.Contains("AzureAd:ClientCredentials", result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Path", null, null)]
    [InlineData("ClientSecret", null, null)]
    [InlineData("Unsupported", null, null)]
    public void OptionsValidator_RejectsIncompleteOrUnsupportedClientCredentialEntries(
        string sourceType,
        string? certPath,
        string? clientSecret)
    {
        Dictionary<string, string?> config = CreateValidProductionConfig();
        config.Remove("AzureAd:ClientCredentials:0:ClientSecret");
        config["AzureAd:ClientCredentials:0:SourceType"] = sourceType;
        if (certPath is not null)
        {
            config["AzureAd:ClientCredentials:0:CertificateDiskPath"] = certPath;
        }

        if (clientSecret is not null)
        {
            config["AzureAd:ClientCredentials:0:ClientSecret"] = clientSecret;
        }

        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: config);

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Failed);
        Assert.Contains("AzureAd:ClientCredentials", result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SignedAssertionFilePath", null)]
    [InlineData("Path", "/certs/bot.pfx")]
    public void OptionsValidator_AcceptsValidClientCredentialModesInProduction(
        string sourceType,
        string? certPath)
    {
        Dictionary<string, string?> config = CreateValidProductionConfig();
        config.Remove("AzureAd:ClientCredentials:0:ClientSecret");
        config["AzureAd:ClientCredentials:0:SourceType"] = sourceType;
        if (certPath is not null)
        {
            config["AzureAd:ClientCredentials:0:CertificateDiskPath"] = certPath;
        }

        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: config);

        ValidateOptionsResult result = validator.Validate(null, CreateValidOptions());

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    [InlineData(3601, false)]
    [InlineData(1, true)]
    [InlineData(300, true)]
    [InlineData(3600, true)]
    public void OptionsValidator_ValidatesWebhookReplayWindowSecondsBounds(int windowSeconds, bool expectedSuccess)
    {
        BridgeOptionsValidator validator = CreateValidator(
            environmentName: Environments.Production,
            configValues: CreateValidProductionConfig());

        BridgeOptions baseValid = CreateValidOptions();
        BridgeOptions candidate = new()
        {
            AllowedTenantId = baseValid.AllowedTenantId,
            Genesys = new GenesysOptions
            {
                ApiBaseUrl = baseValid.Genesys.ApiBaseUrl,
                LoginBaseUrl = baseValid.Genesys.LoginBaseUrl,
                IntegrationId = baseValid.Genesys.IntegrationId,
                ClientId = baseValid.Genesys.ClientId,
                ClientSecret = baseValid.Genesys.ClientSecret,
                WebhookSecret = baseValid.Genesys.WebhookSecret,
                WebhookReplayWindowSeconds = windowSeconds
            }
        };

        ValidateOptionsResult result = validator.Validate(null, candidate);

        Assert.Equal(expectedSuccess, result.Succeeded);
        if (!expectedSuccess)
        {
            Assert.Contains("WebhookReplayWindowSeconds", result.FailureMessage, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(GenesysTokenProvider.AuthHttpClientName)]
    [InlineData(nameof(IGenesysClient))]
    public void GenesysHttpClients_DisableAutoRedirectAndDelegatePerAttemptTimeout(string clientName)
    {
        using var factory = new ConfiguredBridgeFactory();
        IServiceProvider services = factory.Services;

        var httpClientFactory = services.GetRequiredService<IHttpClientFactory>();
        using HttpClient client = httpClientFactory.CreateClient(clientName);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);

        var handlerFactory = services.GetRequiredService<IHttpMessageHandlerFactory>();
        using HttpMessageHandler pipeline = handlerFactory.CreateHandler(clientName);
        HttpMessageHandler current = pipeline;
        while (current is DelegatingHandler delegating && delegating.InnerHandler is not null)
        {
            current = delegating.InnerHandler;
        }

        SocketsHttpHandler socketsHandler = Assert.IsType<SocketsHttpHandler>(current);
        Assert.False(socketsHandler.AllowAutoRedirect);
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
    public async Task GenesysTransientRetryHandler_EnforcesPerAttemptTimeoutAndGivesRetryFreshTimeout()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        int attempts = 0;
        var attempt1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var downstream = new AsyncStubHttpMessageHandler(async (_, handlerCt) =>
        {
            int current = Interlocked.Increment(ref attempts);
            if (current == 1)
            {
                attempt1Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, handlerCt);
            }

            attempt2Started.TrySetResult();
            await attempt2Release.Task.WaitAsync(handlerCt);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        BridgeOptions baseValid = CreateValidOptions();
        IOptions<BridgeOptions> options = Options.Create(new BridgeOptions
        {
            AllowedTenantId = baseValid.AllowedTenantId,
            Genesys = new GenesysOptions
            {
                ApiBaseUrl = baseValid.Genesys.ApiBaseUrl,
                LoginBaseUrl = baseValid.Genesys.LoginBaseUrl,
                IntegrationId = baseValid.Genesys.IntegrationId,
                ClientId = baseValid.Genesys.ClientId,
                ClientSecret = baseValid.Genesys.ClientSecret,
                WebhookSecret = baseValid.Genesys.WebhookSecret,
                RequestTimeoutSeconds = 10,
                MaxRetryAttempts = 1
            }
        });

        using var retryHandler = new GenesysTransientRetryHandler(
            options,
            fakeTime,
            NullLogger<GenesysTransientRetryHandler>.Instance)
        {
            InnerHandler = downstream
        };

        using var client = new HttpClient(retryHandler)
        {
            BaseAddress = new Uri("https://api.mypurecloud.ie/"),
            Timeout = Timeout.InfiniteTimeSpan
        };

        Task<HttpResponseMessage> sendTask = client.PostAsync(
            "api/v2/test",
            new StringContent("{}", Encoding.UTF8, "application/json"),
            ct);

        await attempt1Started.Task.WaitAsync(ct);
        fakeTime.Advance(TimeSpan.FromSeconds(10));

        // Wait for backoff Task.Delay timer (timer #2), then advance past max retry delay (5s).
        await fakeTime.WaitForTimersCreatedAsync(2, ct);
        fakeTime.Advance(TimeSpan.FromSeconds(5));

        await attempt2Started.Task.WaitAsync(ct);
        await fakeTime.WaitForTimersCreatedAsync(3, ct);

        // Advance 9s into attempt 2 (total elapsed 24s > 10s) without triggering attempt 2's fresh 10s timeout.
        fakeTime.Advance(TimeSpan.FromSeconds(9));
        Assert.False(sendTask.IsCompleted);

        attempt2Release.TrySetResult();
        using HttpResponseMessage response = await sendTask;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task GenesysTransientRetryHandler_ThrowsTaskCanceledExceptionWhenAllAttemptsTimeOut()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        int attempts = 0;
        var attempt1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var downstream = new AsyncStubHttpMessageHandler(async (_, handlerCt) =>
        {
            int current = Interlocked.Increment(ref attempts);
            if (current == 1)
            {
                attempt1Started.TrySetResult();
            }
            else
            {
                attempt2Started.TrySetResult();
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, handlerCt);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        BridgeOptions baseValid = CreateValidOptions();
        IOptions<BridgeOptions> options = Options.Create(new BridgeOptions
        {
            AllowedTenantId = baseValid.AllowedTenantId,
            Genesys = new GenesysOptions
            {
                ApiBaseUrl = baseValid.Genesys.ApiBaseUrl,
                LoginBaseUrl = baseValid.Genesys.LoginBaseUrl,
                IntegrationId = baseValid.Genesys.IntegrationId,
                ClientId = baseValid.Genesys.ClientId,
                ClientSecret = baseValid.Genesys.ClientSecret,
                WebhookSecret = baseValid.Genesys.WebhookSecret,
                RequestTimeoutSeconds = 10,
                MaxRetryAttempts = 1
            }
        });

        using var retryHandler = new GenesysTransientRetryHandler(
            options,
            fakeTime,
            NullLogger<GenesysTransientRetryHandler>.Instance)
        {
            InnerHandler = downstream
        };

        using var client = new HttpClient(retryHandler)
        {
            BaseAddress = new Uri("https://api.mypurecloud.ie/"),
            Timeout = Timeout.InfiniteTimeSpan
        };

        Task<HttpResponseMessage> sendTask = client.PostAsync(
            "api/v2/test",
            new StringContent("{}", Encoding.UTF8, "application/json"),
            ct);

        await attempt1Started.Task.WaitAsync(ct);
        fakeTime.Advance(TimeSpan.FromSeconds(10));

        await fakeTime.WaitForTimersCreatedAsync(2, ct);
        fakeTime.Advance(TimeSpan.FromSeconds(5));

        await attempt2Started.Task.WaitAsync(ct);
        await fakeTime.WaitForTimersCreatedAsync(3, ct);
        fakeTime.Advance(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<TaskCanceledException>(() => sendTask);
        Assert.Equal(2, attempts);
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

    private static Dictionary<string, string?> CreateValidProductionConfig()
    {
        return new Dictionary<string, string?>
        {
            ["AllowedHosts"] = "bridge.example.com",
            ["AzureAd:ClientId"] = "33333333-3333-3333-3333-333333333333",
            ["AzureAd:TenantId"] = "11111111-1111-1111-1111-111111111111",
            ["AzureAd:ClientCredentials:0:SourceType"] = "ClientSecret",
            ["AzureAd:ClientCredentials:0:ClientSecret"] = "test-bot-client-secret"
        };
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

    private sealed class ConfiguredBridgeFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("AllowedHosts", "localhost;127.0.0.1;[::1]");
            builder.UseSetting("AzureAd:ClientId", "22222222-2222-2222-2222-222222222222");
            builder.UseSetting("AzureAd:TenantId", "11111111-1111-1111-1111-111111111111");
            builder.UseSetting("AzureAd:ClientCredentials:0:SourceType", "ClientSecret");
            builder.UseSetting("AzureAd:ClientCredentials:0:ClientSecret", "test-bot-client-secret");
            builder.UseSetting("Bridge:AllowedTenantId", "11111111-1111-1111-1111-111111111111");
            builder.UseSetting("Bridge:Genesys:ApiBaseUrl", "https://api.mypurecloud.ie");
            builder.UseSetting("Bridge:Genesys:LoginBaseUrl", "https://login.mypurecloud.ie");
            builder.UseSetting("Bridge:Genesys:IntegrationId", "integration-1");
            builder.UseSetting("Bridge:Genesys:ClientId", "client-1");
            builder.UseSetting("Bridge:Genesys:ClientSecret", "secret-1");
            builder.UseSetting("Bridge:Genesys:WebhookSecret", "strong-webhook-secret-1234");
        }
    }

    private sealed class AsyncStubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return responder(request, cancellationToken);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly List<(int TargetCount, TaskCompletionSource Waiter)> _timerWaiters = [];
        private DateTimeOffset _utcNow = utcNow;
        private int _timersCreatedCount;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public Task WaitForTimersCreatedAsync(int targetCount, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                if (_timersCreatedCount >= targetCount)
                {
                    return Task.CompletedTask;
                }

                var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _timerWaiters.Add((targetCount, waiter));
                return waiter.Task.WaitAsync(cancellationToken);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ArgumentNullException.ThrowIfNull(callback);

            List<TaskCompletionSource>? satisfied = null;
            ManualTimer timer;

            lock (_lock)
            {
                DateTimeOffset? dueUtc = dueTime == Timeout.InfiniteTimeSpan ? null : _utcNow + dueTime;
                timer = new ManualTimer(this, callback, state, dueUtc, period);
                _timers.Add(timer);

                if (dueUtc.HasValue)
                {
                    _timersCreatedCount++;
                    for (int i = _timerWaiters.Count - 1; i >= 0; i--)
                    {
                        if (_timersCreatedCount >= _timerWaiters[i].TargetCount)
                        {
                            satisfied ??= [];
                            satisfied.Add(_timerWaiters[i].Waiter);
                            _timerWaiters.RemoveAt(i);
                        }
                    }
                }
            }

            if (satisfied is not null)
            {
                foreach (TaskCompletionSource waiter in satisfied)
                {
                    waiter.TrySetResult();
                }
            }

            if (dueTime == TimeSpan.Zero)
            {
                Advance(TimeSpan.Zero);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> dueCallbacks = [];

            lock (_lock)
            {
                _utcNow = _utcNow.Add(delta);

                for (int i = _timers.Count - 1; i >= 0; i--)
                {
                    ManualTimer timer = _timers[i];
                    if (!timer.IsDisposed && timer.DueUtc is { } dueUtc && dueUtc <= _utcNow)
                    {
                        dueCallbacks.Add((timer.Callback, timer.State));
                        timer.DueUtc = timer.Period == Timeout.InfiniteTimeSpan || timer.Period <= TimeSpan.Zero
                            ? null
                            : _utcNow + timer.Period;
                    }
                }
            }

            foreach ((TimerCallback callback, object? state) in dueCallbacks)
            {
                callback(state);
            }
        }

        private bool UpdateTimer(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
        {
            lock (_lock)
            {
                if (timer.IsDisposed)
                {
                    return false;
                }

                timer.DueUtc = dueTime == Timeout.InfiniteTimeSpan ? null : _utcNow + dueTime;
                timer.Period = period;
                return true;
            }
        }

        private void DisposeTimer(ManualTimer timer)
        {
            lock (_lock)
            {
                timer.IsDisposed = true;
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(
            ManualTimeProvider owner,
            TimerCallback callback,
            object? state,
            DateTimeOffset? dueUtc,
            TimeSpan period) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset? DueUtc { get; set; } = dueUtc;
            public TimeSpan Period { get; set; } = period;
            public bool IsDisposed { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period) =>
                owner.UpdateTimer(this, dueTime, period);

            public void Dispose() => owner.DisposeTimer(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "TeamsGenesysBridge.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
