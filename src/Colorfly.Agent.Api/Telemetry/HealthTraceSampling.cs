using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using OpenTelemetry.Trace;

namespace Colorfly.Agent.Api.Telemetry;

/// <summary>
/// Traces of runs and of every other request are always kept; those of the health routes, which probes call every few
/// seconds, only in part (E13 §5.3, <c>Otel:TraceSampleRatioOtherRoutes</c> [ASSUMPTION]). ASP.NET Core gives a sampler no
/// path, so the decision is taken at the start of the pipeline, by the trace id as a ratio sampler would.
/// </summary>
internal sealed class HealthTraceSampling
{
    /// <summary>Part of the traces of the health routes that is kept, 0-1.</summary>
    public const string RatioSetting = "Otel:TraceSampleRatioOtherRoutes";

    public const double DefaultRatio = 0.1;

    private readonly TraceIdRatioBasedSampler sampler;

    /// <param name="ratio">Part of the traces of the health routes that is kept, 0-1.</param>
    public HealthTraceSampling(double ratio)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ratio, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ratio, 1);
        sampler = new(ratio);
    }

    /// <summary>The ratio of the setting, or the default.</summary>
    /// <exception cref="InvalidOperationException">The setting is not a number from 0 to 1.</exception>
    public static HealthTraceSampling Of(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var text = configuration[RatioSetting];
        if (string.IsNullOrWhiteSpace(text))
        {
            return new(DefaultRatio);
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 1
            ? new(value)
            : throw new InvalidOperationException($"{RatioSetting} must be a number from 0 to 1.");
    }

    public static bool IsHealth(PathString path) => path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the trace of a health request is kept; the same trace id always gets the same answer.</summary>
    public bool Keeps(ActivityTraceId traceId) =>
        sampler.ShouldSample(new SamplingParameters(default, traceId, "health", ActivityKind.Server)).Decision != SamplingDecision.Drop;

    /// <summary>
    /// A health request that starts a trace and is not kept is no longer recorded: no processor or exporter gets it, and its
    /// spans inside follow it. A request that continues a trace of a caller keeps the caller's decision.
    /// </summary>
    public void Apply(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (IsHealth(context.Request.Path)
            && context.Features.Get<IHttpActivityFeature>()?.Activity is { Recorded: true, HasRemoteParent: false, Parent: null } activity
            && !Keeps(activity.TraceId))
        {
            activity.IsAllDataRequested = false;
            activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }
}

internal static class HealthTraceSamplingExtensions
{
    /// <summary>First in the pipeline, before anything that could start a span of its own.</summary>
    public static IApplicationBuilder UseHealthTraceSampling(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var sampling = app.ApplicationServices.GetRequiredService<HealthTraceSampling>();
        return app.Use((context, next) =>
        {
            sampling.Apply(context);
            return next(context);
        });
    }
}
