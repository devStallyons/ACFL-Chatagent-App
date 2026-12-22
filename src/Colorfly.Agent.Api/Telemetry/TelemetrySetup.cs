using Colorfly.Agent.Core.Hosting;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Extensions.Logging;
using Serilog.Formatting.Compact;

namespace Colorfly.Agent.Api.Telemetry;

/// <summary>JSON logs on stdout (Serilog); traces, metrics and logs over OTLP (OpenTelemetry).</summary>
internal static class TelemetrySetup
{
    /// <summary>Name of the agent's own meter.</summary>
    public const string MeterName = "Colorfly.Agent";

    private const string DefaultServiceName = "colorfly-aiagent";

    public static WebApplicationBuilder AddAgentTelemetry(this WebApplicationBuilder builder, IBuildInfo build)
    {
        var serviceName = builder.Configuration["OTEL_SERVICE_NAME"] is { Length: > 0 } name ? name : DefaultServiceName;
        var instance = InstanceId.Create();
        builder.Services.AddSingleton(instance);
        builder.Services.AddSingleton(HealthTraceSampling.Of(builder.Configuration));

        // The "Logging" section sets the levels of both log outputs. AddSerilog would add a Trace filter that
        // overrides that section, so the provider is registered without it.
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<ILoggerProvider>(_ => new SerilogLoggerProvider(
            new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .Enrich.FromLogContext()
                .Enrich.With<RedactingEnricher>()
                .WriteTo.Console(new CompactJsonFormatter())
                .CreateLogger(),
            dispose: true));

        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName, serviceVersion: $"{build.Version}+{build.BuildSha}", serviceInstanceId: instance.Value)
                .AddAttributes([new("deployment.environment", builder.Environment.EnvironmentName)]))
            .WithTracing(tracing => tracing.AddProcessor<RunTagProcessor>().AddAspNetCoreInstrumentation())
            .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation().AddMeter(MeterName))
            .WithLogging(logging => logging.AddProcessor(new RedactingLogProcessor()), options =>
            {
                options.IncludeFormattedMessage = true;
                options.IncludeScopes = true;
            });

        // Without an endpoint the exporter would keep trying localhost.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            telemetry.UseOtlpExporter();
            builder.Services.AddHostedService<TelemetryFlushService>();
        }

        return builder;
    }
}
