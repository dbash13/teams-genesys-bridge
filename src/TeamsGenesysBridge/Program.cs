using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Teams.Apps;
using OpenTelemetry.Metrics;
using TeamsGenesysBridge.Configuration;
using TeamsGenesysBridge.Correlation;
using TeamsGenesysBridge.Diagnostics;
using TeamsGenesysBridge.Genesys;
using TeamsGenesysBridge.Security;
using TeamsGenesysBridge.Teams;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

int publicPort = builder.Configuration.GetValue<int?>(
    $"{BridgeOptions.SectionName}:{nameof(BridgeOptions.PublicPort)}") ?? 8080;
int managementPort = builder.Configuration.GetValue<int?>(
    $"{BridgeOptions.SectionName}:{nameof(BridgeOptions.ManagementPort)}") ?? 8081;

builder.WebHost.UseUrls([.. ResolveKestrelUrls(builder.Configuration, publicPort, managementPort)]);

// Remove the global HostFilteringStartupFilter so HostFilteringMiddleware runs only on public traffic,
// allowing kubelet probes and Prometheus scrapers to target the management port using the Pod IP.
for (int i = builder.Services.Count - 1; i >= 0; i--)
{
    ServiceDescriptor descriptor = builder.Services[i];
    if (descriptor.ServiceType == typeof(IStartupFilter)
        && descriptor.ImplementationType?.FullName?.Contains("HostFiltering", StringComparison.Ordinal) == true)
    {
        builder.Services.RemoveAt(i);
    }
}

int maxRequestBodyBytes = Math.Clamp(
    builder.Configuration.GetValue<int?>(
        $"{BridgeOptions.SectionName}:{nameof(BridgeOptions.MaxRequestBodyBytes)}") ?? 262_144,
    4_096,
    4_194_304);

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = maxRequestBodyBytes;
});

if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole();
}

builder.Services.AddProblemDetails();

builder.Services.AddSingleton<IValidateOptions<BridgeOptions>, BridgeOptionsValidator>();
builder.Services
    .AddOptions<BridgeOptions>()
    .Bind(builder.Configuration.GetSection(BridgeOptions.SectionName))
    .ValidateOnStart();

int shutdownTimeoutSeconds = builder.Configuration.GetValue<int?>(
    $"{BridgeOptions.SectionName}:{nameof(BridgeOptions.ShutdownTimeoutSeconds)}") ?? 20;
builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(Math.Clamp(shutdownTimeoutSeconds, 5, 300));
});

bool trustForwardedHeaders = builder.Configuration.GetValue<bool>(
    $"{BridgeOptions.SectionName}:{nameof(BridgeOptions.TrustForwardedHeaders)}");
if (trustForwardedHeaders)
{
    string[] knownProxies = builder.Configuration
        .GetSection($"{BridgeOptions.SectionName}:{nameof(BridgeOptions.KnownProxies)}")
        .Get<string[]>() ?? [];
    string[] knownIPNetworks = builder.Configuration
        .GetSection($"{BridgeOptions.SectionName}:{nameof(BridgeOptions.KnownIPNetworks)}")
        .Get<string[]>() ?? [];

    builder.Services.Configure<ForwardedHeadersOptions>(forwarded =>
    {
        forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        forwarded.KnownIPNetworks.Clear();
        forwarded.KnownProxies.Clear();

        foreach (string proxy in knownProxies)
        {
            if (IPAddress.TryParse(proxy.Trim(), out IPAddress? ip))
            {
                forwarded.KnownProxies.Add(ip);
            }
        }

        foreach (string network in knownIPNetworks)
        {
            string trimmed = network.Trim();
            if (trimmed.Contains('/', StringComparison.Ordinal)
                && System.Net.IPNetwork.TryParse(trimmed, out System.Net.IPNetwork parsedNetwork))
            {
                forwarded.KnownIPNetworks.Add(parsedNetwork);
            }
        }
    });
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<BridgeMetrics>();
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddMeter(BridgeMetrics.MeterName)
        .AddPrometheusExporter());
builder.Services.AddSingleton<ServiceUrlValidator>();
builder.Services.AddSingleton<TenantIsolationGuard>();
builder.Services.AddSingleton<GenesysSignatureValidator>();
builder.Services.AddSingleton<RecipientIdCodec>();
builder.Services.AddSingleton<GenesysTokenProvider>();
builder.Services.AddTransient<GenesysTransientRetryHandler>();
builder.Services.AddTransient<GenesysAuthHandler>();

builder.Services.AddHttpClient(GenesysTokenProvider.AuthHttpClientName, (sp, client) =>
{
    GenesysOptions genesys = sp.GetRequiredService<IOptions<BridgeOptions>>().Value.Genesys;
    client.BaseAddress = new Uri(genesys.LoginBaseUrl.TrimEnd('/') + "/");
    client.Timeout = Timeout.InfiniteTimeSpan;
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
.AddHttpMessageHandler<GenesysTransientRetryHandler>();

builder.Services.AddHttpClient<IGenesysClient, GenesysClient>((sp, client) =>
{
    GenesysOptions genesys = sp.GetRequiredService<IOptions<BridgeOptions>>().Value.Genesys;
    client.BaseAddress = new Uri(genesys.ApiBaseUrl.TrimEnd('/') + "/");
    client.Timeout = Timeout.InfiniteTimeSpan;
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
.AddHttpMessageHandler<GenesysAuthHandler>()
.AddHttpMessageHandler<GenesysTransientRetryHandler>();

builder.Services.AddTeamsBotApplication();
builder.Services.AddSingleton<ITeamsProactiveSender, TeamsProactiveSender>();
builder.Services.AddSingleton<TeamsInboundHandler>();

builder.Services
    .AddHealthChecks()
    .AddCheck("live", () => HealthCheckResult.Healthy(), tags: ["live"])
    .AddCheck<BridgeReadinessHealthCheck>("ready", tags: ["ready"]);

WebApplication app = builder.Build();

// Force eager initialization of security singletons before serving traffic.
_ = app.Services.GetRequiredService<RecipientIdCodec>();
_ = app.Services.GetRequiredService<TenantIsolationGuard>();
_ = app.Services.GetRequiredService<GenesysSignatureValidator>();

bool IsManagementPortRequest(HttpContext context) =>
    context.Connection.LocalPort == managementPort;

app.UseWhen(ctx => !IsManagementPortRequest(ctx), branch => branch.UseHostFiltering());

app.UseExceptionHandler();

if (trustForwardedHeaders)
{
    app.UseForwardedHeaders();
}

app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.CacheControl = "no-store";
    await next();
});

app.Use(async (context, next) =>
{
    bool isManagementPort = IsManagementPortRequest(context);
    bool isManagementPath = IsManagementPath(context.Request.Path);

    if (isManagementPort != isManagementPath)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next();
});

TeamsBotApplication teams = app.UseTeamsBotApplication();
TeamsInboundHandler inboundHandler = app.Services.GetRequiredService<TeamsInboundHandler>();
teams.OnMessage(inboundHandler.HandleMessageAsync);

app.MapGenesysWebhook();
app.MapPrometheusScrapingEndpoint("/metrics");
app.MapHealthChecks("/health/live", new() { Predicate = check => check.Tags.Contains("live") });
app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") });

app.Run();

static bool IsManagementPath(PathString path)
{
    if (!path.HasValue)
    {
        return false;
    }

    string normalized = path.Value.TrimEnd('/');
    return string.Equals(normalized, "/metrics", StringComparison.OrdinalIgnoreCase)
        || string.Equals(normalized, "/health/live", StringComparison.OrdinalIgnoreCase)
        || string.Equals(normalized, "/health/ready", StringComparison.OrdinalIgnoreCase);
}

static List<string> ResolveKestrelUrls(IConfiguration configuration, int publicPort, int managementPort)
{
    List<string> urls = [];
    string? rawUrls = configuration["ASPNETCORE_URLS"];
    if (!string.IsNullOrWhiteSpace(rawUrls))
    {
        urls.AddRange(rawUrls.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }
    else
    {
        string? rawPorts = configuration["ASPNETCORE_HTTP_PORTS"];
        if (!string.IsNullOrWhiteSpace(rawPorts))
        {
            foreach (string portEntry in rawPorts.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(portEntry, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
                {
                    urls.Add($"http://*:{port}");
                }
            }
        }
    }

    if (urls.Count == 0)
    {
        urls.Add($"http://*:{publicPort}");
    }

    if (!urls.Any(url => UrlTargetsPort(url, managementPort)))
    {
        urls.Add($"http://*:{managementPort}");
    }

    return urls;
}

static bool UrlTargetsPort(string url, int targetPort)
{
    string normalized = url
        .Replace("://*:", "://localhost:", StringComparison.Ordinal)
        .Replace("://+:", "://localhost:", StringComparison.Ordinal);

    return Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) && uri.Port == targetPort;
}

public partial class Program;
