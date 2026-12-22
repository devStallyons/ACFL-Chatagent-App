using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Catalogue.Tools;

/// <summary><c>refine_last_query</c>: a follow-up such as "only smartphones" (E04 §3.4). The patcher checks the form, the catalogue the rest.</summary>
internal sealed class RefineLastQueryTool(ICatalogue catalogue, QueryRunner runner, ISpecPatcher patcher, ICatalogueOverrides? overrides = null) : QueryTool(catalogue, runner, overrides)
{
    public override string Name => "refine_last_query";

    protected override async Task<ToolResult> ExecuteAsync(ToolCall toolCall, CatalogueView view, CancellationToken ct)
    {
        var patch = ToolArguments.Read<SpecPatch>(toolCall.Arguments);
        var caller = toolCall.Run.Caller;
        ResolvedTimeRange? period = null;
        if (patch.SetTimeRange is { } range && toolCall.LastQuery is { Spec.Kind: not SpecKind.Sql } last)
        {
            // The days depend on the data date of the metrics, so the rest of the change has to be known first.
            var before = patch with { SetTimeRange = null };
            var rest = before == new SpecPatch()
                ? SpecPatchResult.Succeeded(new(last.Spec, before, []))
                : await patcher.ApplyAsync(caller, last, before, null, ct);
            if (rest.Error is { } wrong)
            {
                return ToolResult.Failure(ToolError.From(wrong));
            }

            // The entries may have changed since the last query.
            var spec = new SpecChecker(view).Check(rest.Patched!.Spec);
            period = (await Runner.PeriodsOfAsync(toolCall, view, spec, range, ct))?.Shown() ?? DateResolver.Resolve(range, toolCall.Today);
        }
        else if (patch.SetTimeRange is { } unused)
        {
            period = DateResolver.Resolve(unused, toolCall.Today); // the patcher explains why it cannot be used
        }

        var result = await patcher.ApplyAsync(caller, toolCall.LastQuery, patch, period, ct);
        return result.Patched is { } patched
            ? await Runner.RunAsync(toolCall, view, patched.Spec, await Runner.PeriodsOfAsync(toolCall, view, patched.Spec, patch.SetTimeRange, ct), patched, ct)
            : ToolResult.Failure(ToolError.From(result.Error!));
    }
}
