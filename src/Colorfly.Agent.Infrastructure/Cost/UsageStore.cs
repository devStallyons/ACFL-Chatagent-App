using System.Data;
using Colorfly.Agent.Core.Jobs;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Infrastructure.Runs;
using Microsoft.Data.SqlClient;
using static Colorfly.Agent.Infrastructure.Runs.AgentDatabase;

namespace Colorfly.Agent.Infrastructure.Cost;

/// <summary>Prices, cost of the calls, usage days and budget states in the schema <c>app</c>.</summary>
internal sealed class UsageStore(AgentDatabase database) : IUsageReport
{
    /// <summary>
    /// Sets the cost of rows <c>c</c> of <c>app.llm_call</c> (BR-AUD-E13-13); the one place with the formula. Continue it
    /// with an <c>OUTPUT</c>, <see cref="FromCallsWithPrice"/> and a <c>WHERE</c>.
    /// </summary>
    public const string SetCost =
        """
        UPDATE c SET
            price_id = p.price_id,
            cost_usd = CAST(
                (ISNULL(c.input_tokens, 0) * p.input_per_mtok + ISNULL(c.cache_write_tokens, 0) * p.cache_write_per_mtok
                    + ISNULL(c.cache_read_tokens, 0) * p.cache_read_per_mtok + ISNULL(c.output_tokens, 0) * p.output_per_mtok)
                / 1000000 * (1 + p.regional_premium) AS decimal(12, 6))
        """;

    /// <summary>With the price on the day of the call in India. Without one the cost stays unknown.</summary>
    public const string FromCallsWithPrice =
        """
        FROM app.llm_call c
        OUTER APPLY (
            SELECT TOP (1) * FROM app.price
            WHERE model_id = c.model_canonical_id AND route = c.route AND effective_from <= CAST(DATEADD(minute, 330, c.started_at) AS date)
            ORDER BY effective_from DESC) p
        """;

    /// <summary>Adds the prices that are not there yet. Gives those that are stored with other numbers.</summary>
    public async Task<IReadOnlyList<ModelPrice>> AddPricesAsync(IReadOnlyList<ModelPrice> prices, CancellationToken ct)
    {
        foreach (var price in prices)
        {
            await database.UseWithoutTenantAsync(
                async connection =>
                {
                    await using var command = new SqlCommand(
                        """
                        INSERT INTO app.price (model_id, route, effective_from, input_per_mtok, cache_write_per_mtok, cache_read_per_mtok, output_per_mtok, regional_premium, source_ref)
                        SELECT @model, @route, @from, @input, @cacheWrite, @cacheRead, @output, @premium, @source
                        WHERE NOT EXISTS (SELECT 1 FROM app.price WHERE model_id = @model AND route = @route AND effective_from = @from);
                        """,
                        connection);
                    AddAnsi(command, "@model", 32, price.ModelId);
                    AddAnsi(command, "@route", 12, price.Route);
                    AddDay(command, "@from", price.EffectiveFrom);
                    AddUsd(command, "@input", price.InputPerMTok);
                    AddUsd(command, "@cacheWrite", price.CacheWritePerMTok);
                    AddUsd(command, "@cacheRead", price.CacheReadPerMTok);
                    AddUsd(command, "@output", price.OutputPerMTok);
                    AddUsd(command, "@premium", price.RegionalPremium);
                    AddText(command, "@source", 200, price.SourceRef);
                    return await command.ExecuteNonQueryAsync(ct);
                },
                ct);
        }

        var stored = await ReadPricesAsync(ct);
        return prices.Where(price => !stored.Any(row => row with { SourceRef = price.SourceRef } == price)).ToList();
    }

    public Task<IReadOnlyList<ModelPrice>> ReadPricesAsync(CancellationToken ct) => database.UseWithoutTenantAsync<IReadOnlyList<ModelPrice>>(
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                SELECT model_id, route, effective_from, input_per_mtok, cache_write_per_mtok, cache_read_per_mtok, output_per_mtok, regional_premium, source_ref
                FROM app.price ORDER BY model_id, route, effective_from;
                """,
                connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var prices = new List<ModelPrice>();
            while (await reader.ReadAsync(ct))
            {
                prices.Add(new(
                    reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateOnly>(2), reader.GetDecimal(3), reader.GetDecimal(4),
                    reader.GetDecimal(5), reader.GetDecimal(6), reader.GetDecimal(7), reader.GetString(8)));
            }

            return prices;
        },
        ct);

    /// <summary>
    /// Adds up one day from <c>app.llm_call</c> and <c>app.run</c>, and gives its cost before and the sum of the calls. The
    /// lock on the row comes first, so of two instances the second one sees what the first one saw, and more.
    /// </summary>
    /// <param name="keepCostWithin">
    /// For the nightly check: a stored cost that differs from the sum by at most this part of it stays (BR-AUD-E13-15);
    /// null to always store the sum.
    /// </param>
    public Task<(decimal? Before, decimal After)> UpdateDayAsync(
        Guid tenantId, DateOnly day, DateTimeOffset now, CancellationToken ct, decimal? keepCostWithin = null) => database.UseAsync(
            tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                $"""
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                DECLARE @before decimal(14, 6);
                SELECT @before = cost_usd FROM app.usage_daily WITH (UPDLOCK, HOLDLOCK) WHERE tenant_id = @tenant AND usage_date = @day;
                DELETE FROM app.usage_daily WHERE tenant_id = @tenant AND usage_date = @day;

                {SetCost}
                {FromCallsWithPrice}
                WHERE c.tenant_id = @tenant AND c.started_at >= @from AND c.started_at < @to AND c.cost_usd IS NULL;

                INSERT INTO app.usage_daily
                    (tenant_id, usage_date, runs, llm_calls, tokens_in, tokens_cache_read, tokens_cache_write, tokens_out, cost_usd,
                     eval_runs, eval_llm_calls, eval_cost_usd, stt_requests, stt_seconds, updated_at)
                SELECT @tenant, @day, u.runs, u.calls, u.tokens_in, u.tokens_cache_read, u.tokens_cache_write, u.tokens_out, u.cost_usd,
                    e.runs, e.calls, e.cost_usd, v.requests, v.seconds, @now
                FROM ({SumOfDay(eval: false)}) u CROSS JOIN ({SumOfDay(eval: true)}) e
                CROSS JOIN (
                    -- Speech-to-text (E12): calls that reached the vendor, and the audio of those that gave a transcript.
                    SELECT COUNT(*) AS requests, ISNULL(SUM(IIF(status IN ('Ok', 'Empty'), CAST(duration_ms AS bigint), 0)), 0) / 1000 AS seconds
                    FROM app.voice_transcription
                    WHERE tenant_id = @tenant AND created_at >= @from AND created_at < @to AND status IN ('Ok', 'Empty', 'Failed')) v;

                DECLARE @after decimal(14, 6) = (SELECT cost_usd FROM app.usage_daily WHERE tenant_id = @tenant AND usage_date = @day);
                UPDATE app.usage_daily SET cost_usd = @before
                WHERE tenant_id = @tenant AND usage_date = @day AND @keep IS NOT NULL AND @before IS NOT NULL AND ABS(@before - @after) <= @keep * @after;

                SELECT @before, @after;
                COMMIT;
                """,
                connection);
            command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
            AddDay(command, "@day", day);
            AddTime(command, "@from", IndiaTime.StartOf(day));
            AddTime(command, "@to", IndiaTime.StartOf(day.AddDays(1)));
            AddTime(command, "@now", now);
            command.Parameters.Add(new SqlParameter("@keep", SqlDbType.Decimal) { Precision = 9, Scale = 6, Value = (object?)keepCostWithin ?? DBNull.Value });
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            var result = (reader.IsDBNull(0) ? (decimal?)null : reader.GetDecimal(0), reader.GetDecimal(1));
            await reader.NextResultAsync(ct); // an error of the commit comes here
            return result;
        },
        ct);

    /// <summary>
    /// The days that may not be complete: all since <paramref name="since"/>, and with <paramref name="older"/> also the
    /// earlier ones without a row or with calls that have no cost yet.
    /// </summary>
    /// <param name="job">The roll-up, on whose audited system connection every tenant is read.</param>
    public Task<IReadOnlyList<(Guid TenantId, DateOnly Day)>> FindDaysAsync(SystemJob job, DateOnly since, bool older, CancellationToken ct) =>
        database.UseForJobAsync<IReadOnlyList<(Guid, DateOnly)>>(
            job,
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    WITH work AS (
                        SELECT tenant_id, CAST(DATEADD(minute, 330, started_at) AS date) AS day, 0 AS no_cost FROM app.run WHERE status <> 'Running'
                        UNION
                        SELECT tenant_id, CAST(DATEADD(minute, 330, started_at) AS date), IIF(cost_usd IS NULL, 1, 0) FROM app.llm_call
                        UNION
                        SELECT tenant_id, CAST(DATEADD(minute, 330, created_at) AS date), 0 FROM app.voice_transcription WHERE status <> 'Rejected')
                    SELECT DISTINCT w.tenant_id, w.day FROM work w
                    WHERE w.day >= @since
                        OR (@older = 1 AND (w.no_cost = 1 OR NOT EXISTS (SELECT 1 FROM app.usage_daily u WHERE u.tenant_id = w.tenant_id AND u.usage_date = w.day)));
                    """,
                    connection);
                AddDay(command, "@since", since);
                AddBit(command, "@older", older);
                await using var reader = await command.ExecuteReaderAsync(ct);
                var days = new List<(Guid, DateOnly)>();
                while (await reader.ReadAsync(ct))
                {
                    days.Add((reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1)));
                }

                return days;
            },
            ct);

    public Task<decimal> ReadSpentAsync(Guid tenantId, BillingMonth month, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                "SELECT ISNULL(SUM(cost_usd), 0) FROM app.usage_daily WHERE tenant_id = @tenant AND usage_date >= @from AND usage_date < @to;", connection);
            AddMonth(command, tenantId, month);
            return (decimal)(await command.ExecuteScalarAsync(ct))!;
        },
        ct);

    public async Task<UsageMonth> ReadMonthAsync(Guid tenantId, BillingMonth month, decimal budgetUsd, CancellationToken ct)
    {
        var days = await database.UseAsync(
            tenantId,
            async connection =>
            {
                await using var command = new SqlCommand(
                    """
                    SELECT usage_date, runs, llm_calls, tokens_in, tokens_cache_read, tokens_cache_write, tokens_out, cost_usd,
                        eval_runs, eval_llm_calls, eval_cost_usd
                    FROM app.usage_daily WHERE tenant_id = @tenant AND usage_date >= @from AND usage_date < @to ORDER BY usage_date;
                    """,
                    connection);
                AddMonth(command, tenantId, month);
                await using var reader = await command.ExecuteReaderAsync(ct);
                var rows = new List<UsageDay>();
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(new(
                        reader.GetFieldValue<DateOnly>(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4),
                        reader.GetInt64(5), reader.GetInt64(6), reader.GetDecimal(7))
                    {
                        EvalRuns = reader.GetInt32(8),
                        EvalLlmCalls = reader.GetInt32(9),
                        EvalCostUsd = reader.GetDecimal(10),
                    });
                }

                return rows;
            },
            ct);
        return new(month.ToString(), days.Sum(day => day.CostUsd), budgetUsd, days);
    }

    /// <summary>Notes that the threshold was reached. False when that was known already: each is reported once a month.</summary>
    public Task<bool> ClaimThresholdAsync(Guid tenantId, BillingMonth month, int level, DateTimeOffset now, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                INSERT INTO app.budget_state (tenant_id, month)
                SELECT @tenant, @month WHERE NOT EXISTS (SELECT 1 FROM app.budget_state WHERE tenant_id = @tenant AND month = @month);

                UPDATE app.budget_state
                SET warned80_at = IIF(@level = 80, @now, warned80_at), blocked_at = IIF(@level = 100, @now, blocked_at)
                OUTPUT inserted.month
                WHERE tenant_id = @tenant AND month = @month AND IIF(@level = 80, warned80_at, blocked_at) IS NULL;
                """,
                connection);
            AddState(command, tenantId, month, level);
            AddTime(command, "@now", now);
            return await command.ExecuteScalarAsync(ct) is not null;
        },
        ct);

    /// <summary>Takes the note back, so that the threshold is reported at the next occasion.</summary>
    public Task ReleaseThresholdAsync(Guid tenantId, BillingMonth month, int level, CancellationToken ct) => database.UseAsync(
        tenantId,
        async connection =>
        {
            await using var command = new SqlCommand(
                """
                UPDATE app.budget_state
                SET warned80_at = IIF(@level = 80, NULL, warned80_at), blocked_at = IIF(@level = 100, NULL, blocked_at)
                WHERE tenant_id = @tenant AND month = @month;
                """,
                connection);
            AddState(command, tenantId, month, level);
            return await command.ExecuteNonQueryAsync(ct);
        },
        ct);

    /// <summary>One row for the day in <see cref="UpdateDayAsync"/>, with or without the runs of evaluations.</summary>
    private static string SumOfDay(bool eval)
    {
        var flag = eval ? "1" : "0";
        return $"""
            SELECT
                (SELECT COUNT(*) FROM app.run
                 WHERE tenant_id = @tenant AND started_at >= @from AND started_at < @to AND status <> 'Running' AND is_eval = {flag}) AS runs,
                COUNT(*) AS calls, ISNULL(SUM(CAST(c.input_tokens AS bigint)), 0) AS tokens_in,
                ISNULL(SUM(CAST(c.cache_read_tokens AS bigint)), 0) AS tokens_cache_read,
                ISNULL(SUM(CAST(c.cache_write_tokens AS bigint)), 0) AS tokens_cache_write,
                ISNULL(SUM(CAST(c.output_tokens AS bigint)), 0) AS tokens_out, ISNULL(SUM(c.cost_usd), 0) AS cost_usd
            FROM app.llm_call c
            JOIN app.run r ON r.run_id = c.run_id
            WHERE c.tenant_id = @tenant AND c.started_at >= @from AND c.started_at < @to AND r.is_eval = {flag}
            """;
    }

    private static void AddMonth(SqlCommand command, Guid tenantId, BillingMonth month)
    {
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
        AddDay(command, "@from", month.FirstDay);
        AddDay(command, "@to", month.NextMonth);
    }

    private static void AddState(SqlCommand command, Guid tenantId, BillingMonth month, int level)
    {
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@month", SqlDbType.Char, 7).Value = month.ToString();
        AddInt(command, "@level", level);
    }

    private static void AddDay(SqlCommand command, string name, DateOnly day) => command.Parameters.Add(name, SqlDbType.Date).Value = day;

    private static void AddUsd(SqlCommand command, string name, decimal value) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.Decimal) { Precision = 10, Scale = 4, Value = value });
}
