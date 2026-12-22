using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Catalogue.Tools;

/// <summary>What the tools that read figures have in common.</summary>
internal abstract class QueryTool(ICatalogue catalogue, QueryRunner runner, ICatalogueOverrides? overrides) : IToolBackend
{
    public abstract string Name { get; }

    protected QueryRunner Runner => runner;

    public async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        try
        {
            return await ExecuteAsync(toolCall, await catalogue.ViewAsync(overrides, toolCall.Run, ct), ct);
        }
        catch (SpecException ex)
        {
            return ToolResult.Failure(ToolError.From(ex.Error));
        }
    }

    protected abstract Task<ToolResult> ExecuteAsync(ToolCall toolCall, CatalogueView view, CancellationToken ct);

    /// <summary>Checks a new query, works out its days and runs it.</summary>
    protected async Task<ToolResult> RunNewAsync(ToolCall toolCall, CatalogueView view, QuerySpec spec, TimeRange range, CancellationToken ct)
    {
        var checker = new SpecChecker(view);
        spec = checker.Check(spec);
        var periods = await runner.PeriodsOfAsync(toolCall, view, spec, range, ct);
        if (periods?.Shown() is { } period)
        {
            checker.CheckSpan(spec, period);
            spec = spec with { TimeRange = period };
        }

        spec = spec with { KpiDefault = KpiNames.DefaultFor(spec, view, toolCall.Question) };
        return await runner.RunAsync(toolCall, view, spec, periods, patched: null, ct);
    }
}
