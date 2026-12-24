using Colorfly.Agent.Api.Admin;
using Colorfly.Agent.Api.Chat;
using Colorfly.Agent.Api.Health;
using Colorfly.Agent.Api.Hosting;
using Colorfly.Agent.Api.Telemetry;
using Colorfly.Agent.Api.Version;
using Colorfly.Agent.Core.Hosting;
using Colorfly.Agent.Infrastructure.AgentLoop;
using Colorfly.Agent.Infrastructure.Audit;
using Colorfly.Agent.Infrastructure.Catalogues;
using Colorfly.Agent.Infrastructure.Configuration;
using Colorfly.Agent.Infrastructure.Conversations;
using Colorfly.Agent.Infrastructure.Conversations.Jobs;
using Colorfly.Agent.Infrastructure.Cost;
using Colorfly.Agent.Infrastructure.Delivery;
using Colorfly.Agent.Infrastructure.Exports;
using Colorfly.Agent.Infrastructure.Hosting;
using Colorfly.Agent.Infrastructure.Queries;
using Colorfly.Agent.Infrastructure.Schedules;
using Colorfly.Agent.Infrastructure.Scope;
using Colorfly.Agent.Infrastructure.Tenancy;
using Colorfly.Agent.Infrastructure.Users;
using Colorfly.Agent.Infrastructure.Voice;
using Colorfly.Agent.Migrations;

// The settings files lie next to the program, whatever folder it is started from.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = [.. ListenerExtensions.NoOtherAddresses, .. args],
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Configuration.AddSecretFiles();
StartupGuards.Validate(builder.Configuration, builder.Environment);

var build = BuildInfoProvider.FromAssembly(typeof(Program).Assembly);
builder.AddAgentTelemetry(build);
builder.AddAgentListeners();
builder.Services.AddSingleton<IBuildInfo>(build);
builder.Services.AddSingleton<IDataFileVersions>(new DataFileVersionProvider(builder.Configuration["Colorfly:DataRoot"] ?? "/app/data"));
builder.Services.AddAgentShutdown(builder.Configuration);
builder.Services.AddAgentStartup();
builder.Services.AddTenantRegistry(builder.Configuration, RegistryMigrator.Migrate, sp => sp.GetRequiredService<InstanceId>().Value);
builder.Services.AddTenantRuntime();
builder.Services.AddAuditIntegrity(builder.Configuration, jobs: true);
builder.Services.AddConversationMemory(builder.Configuration);
builder.Services.AddConversationPurge();
builder.Services.AddTenantQueries(builder.Configuration);
builder.Services.AddCatalogue(builder.Configuration, builder.Environment, sp => sp.GetRequiredService<InstanceStartup>().Completed);
builder.Services.AddCostControl(builder.Configuration); // its budget check comes before the row scope
builder.Services.AddRowScope(builder.Configuration);
builder.Services.AddExports(builder.Configuration, sp => sp.GetRequiredService<InstanceStartup>().Completed);
builder.Services.AddDelivery(builder.Configuration, sp => sp.GetRequiredService<InstanceStartup>().Completed);
builder.Services.AddSchedules(builder.Configuration, sp => sp.GetRequiredService<InstanceStartup>().Completed);
builder.Services.AddAgentCore(builder.Configuration, builder.Environment);
builder.Services.AddTenantUsers(builder.Configuration);
builder.Services.AddVoice(builder.Configuration, builder.Environment.EnvironmentName);
builder.Services.AddAgentHealth();
builder.AddChatApi();
builder.AddAdminApi();

var app = builder.Build();
app.UseHealthTraceSampling();
app.UseStrictTransport();
app.MapAgentHealth();
app.MapAgentVersion();
app.MapModelSwitch();
app.MapChatApi();
app.MapAdminApi();

await app.RunAsync();

/// <summary>Public for <c>WebApplicationFactory</c>.</summary>
public partial class Program;
