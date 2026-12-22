using Colorfly.Agent.Catalogue.Running;
using Colorfly.Agent.Catalogue.Specs;
using Colorfly.Agent.Core.Conversations;
using Colorfly.Agent.Core.Runs.Events;
using Colorfly.Agent.Core.Tools;

namespace Colorfly.Agent.Catalogue.Tools;

/// <summary><c>answer_with_report</c> (FR-CAT-003).</summary>
internal sealed class AnswerWithReportTool(ICatalogue catalogue, QueryRunner runner, ICatalogueOverrides? overrides = null) : QueryTool(catalogue, runner, overrides)
{
    public override string Name => "answer_with_report";

    protected override Task<ToolResult> ExecuteAsync(ToolCall toolCall, CatalogueView view, CancellationToken ct)
    {
        var input = ToolArguments.Read<ReportArguments>(toolCall.Arguments);
        if (input.Parameters.GroupBy(parameter => parameter.Name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } twice)
        {
            throw new SpecException(SpecCodes.InvalidParameter, $"The parameter {twice.Key} is given twice.", "/parameters");
        }

        var spec = new QuerySpec
        {
            Kind = SpecKind.Report,
            ReportId = input.ReportId,
            Params = input.Parameters.ToDictionary(parameter => parameter.Name, parameter => parameter.Value, StringComparer.Ordinal),
            CatalogueVersion = view.Snapshot.Version,
        };
        var standard = view.Report(input.ReportId)?.DefaultTimeRange ?? TimePreset.MonthToDate;
        return RunNewAsync(toolCall, view, spec, input.TimeRange ?? new(standard), ct);
    }
}
