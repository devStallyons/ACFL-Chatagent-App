using System.CommandLine;
using Colorfly.Agent.Core.Admin;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>colorfly-admin promotions list|export</c> (E14 §3.7 step 6, §5.2): promoted feedback as YAML files in the repo formats,
/// for a pull request. They call the same <see cref="IFeedbackReview"/> as <c>/admin/v1/promotions</c>.
/// </summary>
internal static class PromotionCommands
{
    public static Command Create()
    {
        var list = new Command("list", "List promotions, oldest first");
        list.Add(new Option<string>("--status") { Description = "Pending, Exported or Applied" });
        list.Add(Target(required: false));
        list.Add(new Option<int>("--page") { Description = "Page, from 1", DefaultValueFactory = _ => 1 });
        list.Add(new Option<int>("--page-size") { Description = $"Rows per page, 1-{AdminPaging.MaxPageSize}", DefaultValueFactory = _ => AdminPaging.DefaultPageSize });
        list.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, async services =>
        {
            var (page, size) = (result.GetValue<int>("--page"), result.GetValue<int>("--page-size"));
            if (page < 1 || size is < 1 or > AdminPaging.MaxPageSize)
            {
                await result.InvocationConfiguration.Error.WriteLineAsync($"VALIDATION_FAILED: {(page < 1 ? "--page: must be from 1" : "--page-size: must be from 1 to 200")}");
                return ExitCodes.ValidationFailed;
            }

            var promotions = await services.GetRequiredService<IFeedbackReview>().ListPromotionsAsync(
                result.GetValue<string>("--status"), result.GetValue<string>("--target"), page, size, ct);
            await OutputOf(result).WriteRowsAsync(
                promotions.Items,
                ["Id", "Target", "Status", "Question", "By", "Created", "Applied version"],
                promotion => [promotion.PromotionId, promotion.Target, promotion.Status, promotion.Question, promotion.CreatedBy, promotion.CreatedAt, promotion.AppliedVersion]);
            return ExitCodes.Ok;
        }));

        var export = new Command("export", "Write every Pending promotion of a target as a YAML file in the repo format and mark it Exported");
        export.Add(Target(required: true));
        export.Add(new Option<string>("--out")
        {
            Description = "The folder for the files: catalogue/examples for example, eval/golden/<setVersion>/questions for golden",
            HelpName = "folder",
            Required = true,
        });
        export.Add(new Option<string>("--actor") { Description = $"Who exports, for the audit trail (or environment variable {CliServices.ActorEnv})" });
        export.SetAction((result, ct) => CliServices.RunAsync(result.InvocationConfiguration.Error, async services =>
        {
            var actor = CliServices.ActorOf(result);
            var written = await services.GetRequiredService<IFeedbackReview>().ExportAsync(
                result.GetValue<string>("--target")!, result.GetValue<string>("--out")!, actor, ct);
            await OutputOf(result).WriteRowsAsync(written, ["Promotion", "File"], file => [file.PromotionId, file.File]);
            return ExitCodes.Ok;
        }));

        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        return new Command("promotions", "Promoted feedback of the review queue (FR-ADM-007)") { list, export, output };
    }

    private static Option<string> Target(bool required)
    {
        var target = new Option<string>("--target") { Description = "example or golden", Required = required };
        target.AcceptOnlyFromAmong("example", "golden");
        return target;
    }

    private static TenantOutput OutputOf(ParseResult result) => new(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json");
}
