using Colorfly.TestClient.Relay;
using Microsoft.AspNetCore.DataProtection;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Logging.AddRelayLogging();

RelaySettings settings;
try
{
    settings = RelaySettings.Read(builder.Configuration, builder.Environment);
}
catch (RelayStartupException refusal)
{
    // Before the host exists, so no port is ever opened. Disposing the factory flushes the console.
    using var loggers = LoggerFactory.Create(logging => logging.AddRelayLogging());
    RelayLog.Refused(loggers.CreateLogger<Program>(), refusal.EventName, refusal.Message);
    return 1;
}

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = AgentForwarder.MaxBodyBytes; // a route may raise its own (voice)
});
builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(5));
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<RelayVersion>();
builder.Services.AddSingleton<TenantFile>();
builder.Services.AddSingleton<AgentForwarder>();
builder.Services.AddSingleton<AgentControl>();

// Sign-in (Development only). Session keys stay in memory: the container has a read-only file system.
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SessionCookie>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<UserDirectory>();

var app = builder.Build();
app.UseMiddleware<RequestLogMiddleware>();
app.MapRelay();

RelayLog.Started(app.Logger, settings.Environment, settings.AgentBaseUrl.Authority);

// Says at once in the log whether there are tenants.
app.Services.GetRequiredService<TenantFile>().Read();

await app.RunAsync();
return 0;
