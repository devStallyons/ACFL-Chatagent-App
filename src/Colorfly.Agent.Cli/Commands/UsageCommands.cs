using System.CommandLine;
using System.Globalization;
using System.Text;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Exports;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary><c>usage show</c>, <c>prices show</c> and <c>audit query</c>: what the runs of a tenant cost and did (E13 §3.2, §3.5).</summary>
internal static class UsageCommands
{
    private const int MaxRows = 200;
    private const int MaxCsvRows = 100_000;
    private const int MaxDays = 92;

    private static readonly TimeSpan India = new(5, 30, 0);

    private static readonly string[] CsvHeader =
    [
        "runId", "timeUtc", "timeIst", "tenant", "userId", "role", "userAssertion", "client", "outcome", "errorCode", "tier",
        "reportOrMetricId", "rowsReturned", "truncated", "guardOutcome", "llmCalls", "tokensIn", "cacheRead", "cacheWrite", "tokensOut",
        "costUsd", "durationMs", "questionMasked", "catalogueVersion", "promptVersion", "buildSha", "traceId",
    ];

    public static Command CreateUsage()
    {
        var show = new Command("show", "Runs, tokens and cost of a month, with the budget") { Tenant() };
        show.Add(new Option<string>("--month") { Description = "Month in India (default: the current one)", HelpName = "yyyy-MM" });
        show.SetAction((result, ct) => RunAsync(result, services => ShowUsageAsync(services, result, ct)));
        return new Command("usage", "Usage and cost of the model calls") { show, Output() };
    }

    public static Command CreatePrices()
    {
        var show = new Command("show", "The prices the cost is calculated with; the service adds those of its setting Cost:Prices");
        show.SetAction((result, ct) => RunAsync(result, async services =>
        {
            var prices = await services.GetRequiredService<IUsageReport>().ReadPricesAsync(ct);
            await OutputOf(result).WriteRowsAsync(
                prices,
                ["Model", "Route", "From", "Input", "Cache write", "Cache read", "Output", "Premium", "Source"],
                price => [price.ModelId, price.Route, Day(price.EffectiveFrom), price.InputPerMTok, price.CacheWritePerMTok,
                    price.CacheReadPerMTok, price.OutputPerMTok, price.RegionalPremium, price.SourceRef]);
            return ExitCodes.Ok;
        }));
        return new Command("prices", "Prices of the model in USD for a million tokens") { show, Output() };
    }

    public static Command CreateAudit()
    {
        var query = new Command("query", "The records of the runs of a tenant, the newest first") { Tenant() };
        query.Add(new Option<string>("--from") { Description = "First day in India (default: 7 days ago)", HelpName = "yyyy-MM-dd" });
        query.Add(new Option<string>("--to") { Description = $"Last day in India (default: today); at most {MaxDays} days", HelpName = "yyyy-MM-dd" });
        query.Add(new Option<string>("--run") { Description = "Only this run, with all fields" });
        query.Add(new Option<string>("--user") { Description = "Only the runs of this user code" });
        var outcome = new Option<string>("--outcome") { Description = "Only runs that ended like this" };
        outcome.AcceptOnlyFromAmong("answered", "clarified", "refused", "proposed", "error", "cancelled");
        query.Add(outcome);
        query.Add(new Option<string>("--error-code") { Description = "Only runs with this error code" });
        query.Add(new Option<int>("--limit") { Description = $"At most this many, 1-{MaxRows}; a CSV file has up to {MaxCsvRows}", DefaultValueFactory = _ => 50 });
        query.Add(new Option<string>("--csv") { Description = "Write a new CSV file instead", HelpName = "path" });
        query.SetAction((result, ct) => RunAsync(result, services => QueryAsync(services, result, ct)));
        return new Command("audit", "The audit trail") { query, AuditIntegrityCommands.Verify(), AuditIntegrityCommands.ExportDigest(), Output() };
    }

    private static async Task<int> ShowUsageAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var text = result.GetValue<string>("--month");
        var month = BillingMonth.Of(DateTimeOffset.UtcNow);
        if (text is not null && !BillingMonth.TryParse(text, out month))
        {
            throw Invalid("--month", "must be a month such as 2026-12");
        }

        var tenant = await TenantOfAsync(services, result, ct);
        var usage = await services.GetRequiredService<IUsageReport>().ReadMonthAsync(tenant.TenantId, month, tenant.Settings.Budget.MonthlyUsd, ct);
        decimal? used = usage.BudgetUsd > 0 ? decimal.Round(100 * usage.SpentUsd / usage.BudgetUsd, 2) : null;
        var evalRuns = usage.Days.Sum(day => day.EvalRuns);
        var output = OutputOf(result);
        await output.WriteAsync(
            new { Tenant = tenant.Identifier, usage.Month, usage.SpentUsd, usage.BudgetUsd, UsedPercent = used, usage.Days },
            [
                ("Tenant", tenant.Identifier), ("Month", usage.Month), ("Cost", Usd(usage.SpentUsd)), ("Budget", Usd(usage.BudgetUsd)),
                ("Used", used is { } percent ? string.Create(CultureInfo.InvariantCulture, $"{percent} %") : "no budget"),
                ("Runs", usage.Days.Sum(day => day.Runs)), ("Model calls", usage.Days.Sum(day => day.LlmCalls)),
                ("Evaluation", evalRuns == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"{evalRuns} runs, {usage.Days.Sum(day => day.EvalLlmCalls)} model calls, {Usd(usage.Days.Sum(day => day.EvalCostUsd))}; not in the other numbers and not in the budget")),
            ]);
        if (result.GetValue<string>("--output") != "json" && usage.Days.Count > 0)
        {
            await output.WriteRowsAsync(
                usage.Days,
                ["Day", "Runs", "Calls", "Input", "Cache read", "Cache write", "Output", "Cost USD"],
                day => [Day(day.Date), day.Runs, day.LlmCalls, day.TokensIn, day.TokensCacheRead, day.TokensCacheWrite, day.TokensOut, day.CostUsd]);
        }

        return ExitCodes.Ok;
    }

    private static async Task<int> QueryAsync(IServiceProvider services, ParseResult result, CancellationToken ct)
    {
        var today = IndiaTime.DateOf(DateTimeOffset.UtcNow);
        var to = DayOf("--to") ?? today;
        var from = DayOf("--from") ?? to.AddDays(-7);
        if (from > to || to.DayNumber - from.DayNumber >= MaxDays)
        {
            throw Invalid("--from", $"must be at most {MaxDays} days before --to, and not after it");
        }

        var limit = result.GetValue<int>("--limit");
        if (limit is < 1 or > MaxRows)
        {
            throw Invalid("--limit", $"must be from 1 to {MaxRows}");
        }

        var tenant = await TenantOfAsync(services, result, ct);
        var (runId, path) = (result.GetValue<string>("--run"), result.GetValue<string>("--csv"));
        var runs = await services.GetRequiredService<IAuditReader>().ReadRunsAsync(
            new(tenant.TenantId, from, to)
            {
                RunId = runId,
                UserId = result.GetValue<string>("--user"),
                Outcome = result.GetValue<string>("--outcome"),
                ErrorCode = result.GetValue<string>("--error-code"),
            },
            path is null ? limit : MaxCsvRows + 1,
            ct);
        var output = OutputOf(result);
        if (path is not null)
        {
            // Never a file that looks whole and is not (BR-AUD-E13-22, DR-0199).
            if (runs.Count > MaxCsvRows)
            {
                throw Invalid("--from", $"more than {MaxCsvRows} runs match: choose fewer days or a filter, and export the rest in a second file");
            }

            await WriteCsvAsync(path, tenant.Identifier, runs, ct);
            await output.WriteAsync(new { File = path, Rows = runs.Count }, [("File", path), ("Rows", runs.Count)]);
            return ExitCodes.Ok;
        }

        if (runId is not null)
        {
            if (runs.Count == 0)
            {
                throw new TenantAdminException(TenantAdminError.NotFound, "The tenant has no such run in these days.");
            }

            await output.WriteAsync(runs[0], typeof(AuditRun).GetProperties().Select(field => (field.Name, field.GetValue(runs[0]))));
            return ExitCodes.Ok;
        }

        await output.WriteRowsAsync(
            runs,
            ["Started", "Run", "User", "Role", "Outcome", "Error", "Tier", "Rows", "Calls", "Cost USD", "Question"],
            run => [run.StartedAt, run.RunId, run.UserId, run.Role, run.Outcome, run.ErrorCode, run.Tier, run.RowsReturned, run.LlmCalls, run.CostUsd, Short(run.QuestionMasked)]);
        return ExitCodes.Ok;

        DateOnly? DayOf(string option) => result.GetValue<string>(option) is not { } text ? null
            : DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day.Year is >= 2000 and <= 2100 ? day
            : throw Invalid(option, "must be a day such as 2026-12-31");
    }

    /// <summary>The columns of E13 §5.5, for Excel: UTF-8 with a mark, and no text that Excel would run as a formula.</summary>
    private static async Task WriteCsvAsync(string path, string tenant, IReadOnlyList<AuditRun> runs, CancellationToken ct)
    {
        try
        {
            await using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            await WriteAsync(CsvHeader);
            foreach (var run in runs)
            {
                await WriteAsync(
                [
                    run.RunId, Time(run.StartedAt), Time(run.StartedAt.ToOffset(India)), tenant, run.UserId, run.Role, run.UserAssertion, run.Client,
                    run.Outcome, run.ErrorCode, run.Tier, run.ReportId ?? MetricsOf(run), run.RowsReturned, run.Truncated, run.GuardOutcome, run.LlmCalls,
                    run.TokensIn, run.TokensCacheRead, run.TokensCacheWrite, run.TokensOut, run.CostUsd, (long)(run.EndedAt - run.StartedAt).TotalMilliseconds,
                    run.QuestionMasked, run.CatalogueVersion, run.PromptVersion, run.BuildSha, run.TraceId,
                ]);
            }

            Task WriteAsync(object?[] fields) => writer.WriteAsync((string.Join(',', fields.Select(Field)) + "\r\n").AsMemory(), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw Invalid("--csv", "the file cannot be written, or it exists already");
        }

        static string Field(object? value)
        {
            var text = value is string words ? ExportText.Clean(words) : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            return text.AsSpan().ContainsAny(",\"\r\n") ? $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : text;
        }

        static string Time(DateTimeOffset time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
    }

    private static string? MetricsOf(AuditRun run)
    {
        if (run.MetricSpecJson is null)
        {
            return null;
        }

        using var spec = System.Text.Json.JsonDocument.Parse(run.MetricSpecJson);
        return spec.RootElement.TryGetProperty("metrics", out var metrics) ? string.Join(' ', metrics.EnumerateArray().Select(metric => metric.GetString())) : null;
    }

    private static async Task<int> RunAsync(ParseResult result, Func<IServiceProvider, Task<int>> action)
    {
        var stderr = result.InvocationConfiguration.Error;
        try
        {
            return await CliServices.RunAsync(stderr, action);
        }
        catch (RunStoreException ex)
        {
            await stderr.WriteLineAsync($"AUDIT_UNAVAILABLE: {ex.Message}");
            return ExitCodes.AuditUnavailable;
        }
    }

    /// <summary>In any status: what a disabled or deleted tenant used can still be read.</summary>
    private static Task<TenantDetail> TenantOfAsync(IServiceProvider services, ParseResult result, CancellationToken ct) =>
        services.GetRequiredService<ITenantAdmin>().GetAsync(result.GetValue<string>("--tenant") ?? "", ct);

    private static TenantAdminException Invalid(string option, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was read.") { Fields = [new(option, message)] };

    private static Option<string> Tenant() =>
        new("--tenant") { Description = "Public identifier of the tenant (tn_...)", HelpName = "identifier", Required = true };

    private static Option<string> Output()
    {
        var output = new Option<string>("--output") { Description = "table or json", Recursive = true, DefaultValueFactory = _ => "table" };
        output.AcceptOnlyFromAmong("table", "json");
        return output;
    }

    private static TenantOutput OutputOf(ParseResult result) => new(result.InvocationConfiguration.Output, result.GetValue<string>("--output") == "json");

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Usd(decimal amount) => string.Create(CultureInfo.InvariantCulture, $"{amount} USD");

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        return line.Length <= 60 ? line : line[..57] + "...";
    }
}
