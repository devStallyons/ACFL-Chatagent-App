using System.Diagnostics;
using Colorfly.Agent.Core.Text;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Serilog.Core;
using Serilog.Events;

namespace Colorfly.Agent.Api.Telemetry;

/// <summary>
/// Hands the run and the tenant of a span down to the spans inside it, so that every span of a run can be found by its
/// id (BR-AUD-E13-21). Not as baggage: HTTP clients would send that to other services.
/// </summary>
internal sealed class RunTagProcessor : BaseProcessor<Activity>
{
    public const string RunId = "colorfly.run_id";
    public const string TenantId = "colorfly.tenant_id";

    public override void OnStart(Activity data)
    {
        foreach (var name in new[] { RunId, TenantId })
        {
            if (data.Parent?.GetTagItem(name) is { } value)
            {
                data.SetTag(name, value);
            }
        }
    }
}

/// <summary>Hides secrets and mail addresses in the logs on stdout, whoever wrote them (BR-AUD-E13-10).</summary>
internal sealed class RedactingEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var (name, value) in logEvent.Properties.ToList())
        {
            if (Redactor.IsSensitiveName(name))
            {
                logEvent.AddOrUpdateProperty(new(name, new ScalarValue(Redactor.Hidden)));
            }
            else if (value is ScalarValue { Value: string text } && Redactor.MaskSecrets(text) is var masked && masked != text)
            {
                logEvent.AddOrUpdateProperty(new(name, new ScalarValue(masked)));
            }
        }
    }
}

/// <summary>The same for the logs over OTLP.</summary>
internal sealed class RedactingLogProcessor : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord data)
    {
        var attributes = data.Attributes?.ToList() ?? [];
        var hidden = false;
        var changed = false;
        for (var i = 0; i < attributes.Count; i++)
        {
            var (name, value) = attributes[i];
            if (Redactor.IsSensitiveName(name))
            {
                attributes[i] = new(name, Redactor.Hidden);
                hidden = changed = true;
            }
            else if (value is string text && Redactor.MaskSecrets(text) is var masked && masked != text)
            {
                attributes[i] = new(name, masked);
                changed = true;
            }
        }

        if (changed)
        {
            data.Attributes = attributes;
        }

        // The value stands in the formatted message too; without one the template is exported.
        data.FormattedMessage = hidden ? null : data.FormattedMessage is { } message ? Redactor.MaskSecrets(message) : null;
    }
}
