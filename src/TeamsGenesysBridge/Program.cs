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

    builder.Services.Configure<ForwardedHeadersOptions>(forwarded =>
    {
        forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        forwarded.KnownIPNetworks.Clear();
        forwarded.KnownProxies.Clear();

        foreach (string proxy in knownProxies)
        {
            if (IPAddress.TryParse(proxy, out IPAddress? ip))
            {
                forwarded.KnownProxies.Add(ip);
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
    client.Timeout = TimeSpan.FromSeconds(genesys.RequestTimeoutSeconds);
})
.AddHttpMessageHandler<GenesysTransientRetryHandler>();

builder.Services.AddHttpClient<IGenesysClient, GenesysClient>((sp, client) =>
{
    GenesysOptions genesys = sp.GetRequiredService<IOptions<BridgeOptions>>().Value.Genesys;
    client.BaseAddress = new Uri(genesys.ApiBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(genesys.RequestTimeoutSeconds);
})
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

TeamsBotApplication teams = app.UseTeamsBotApplication();
TeamsInboundHandler inboundHandler = app.Services.GetRequiredService<TeamsInboundHandler>();
teams.OnMessage(inboundHandler.HandleMessageAsync);

app.MapGenesysWebhook();
app.MapPrometheusScrapingEndpoint("/metrics");
app.MapHealthChecks("/health/live", new() { Predicate = check => check.Tags.Contains("live") });
app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") });

app.Run();

public partial class Program;
