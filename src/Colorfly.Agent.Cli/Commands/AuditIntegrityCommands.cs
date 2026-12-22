using System.CommandLine;
using System.Globalization;
using Colorfly.Agent.Core.Audit;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Core.Tenancy;
using Colorfly.Agent.Infrastructure.Audit;
using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Cli.Commands;

/// <summary>
/// <c>audit verify</c> and <c>audit ledger-digest-export</c> (E13 §3.6, §5, BR-AUD-E13-05/06): "ok" or the first bad row,
/// exit 1 when the trail does not verify; the alert <c>AuditIntegrity</c> goes to stderr and to the audit trail.
/// </summary>
internal static class AuditIntegrityCommands
{
    public static Command Verify()
    {
        var verify = new Command("verify", "Verify the ledger or the hash chain of the audit tables; exit 1 names the first bad row")
        {
            new Option<string>("--from") { Description = "Hash chain: only rows from this day in India", HelpName = "yyyy-MM-dd" },
            new Option<string>("--to") { Description = "Hash chain: only rows up to this day in India", HelpName = "yyyy-MM-dd" },
            new Option<string>("--digest") { Description = "A file of ledger-digest-export to verify against (default: a digest made now)", HelpName = "file" },
            new Option<string>("--actor") { Description = $"Who runs the check, for the audit trail (or environment variable {CliServices.ActorEnv})" },
        };
        verify.SetAction((result, ct) => RunAsync(result, async (integrity, stdout, stderr) =>
        {
            var request = new AuditVerifyRequest(CliServices.ActorOf(result).Name)
            {
                From = DayOf(result, "--from") is { } from ? IndiaTime.StartOf(from) : null,
                To = DayOf(result, "--to") is { } to ? IndiaTime.StartOf(to.AddDays(1)) : null,
                DigestPath = result.GetValue<string>("--digest") is { Length: > 0 } digest ? Path.GetFullPath(digest) : null,
            };
            var verified = await integrity.VerifyAsync(request, ct);
            await stdout.WriteLineAsync(verified.Detail);
            if (verified.Ok)
            {
                return ExitCodes.Ok;
            }

            await stderr.WriteLineAsync($"ALERT {SqlAuditIntegrity.AlertRule}: {verified.Detail}");
            return ExitCodes.ValidationFailed; // 1: the trail does not verify (E13 §5)
        }));
        return verify;
    }

    public static Command ExportDigest()
    {
        var export = new Command("ledger-digest-export", "Write the digest of today outside the agent DB, as the daily job does")
        {
            new Option<string>("--out") { Description = "Folder (default Audit:DigestFolder, on the backup volume)", HelpName = "dir" },
        };
        export.SetAction((result, ct) => RunAsync(result, async (integrity, stdout, _) =>
        {
            var digest = await integrity.ExportDigestAsync(result.GetValue<string>("--out"), ct);
            await stdout.WriteLineAsync(digest.BlockId is { } block
                ? string.Create(CultureInfo.InvariantCulture, $"{digest.Path}: {digest.Mode}, ledger block {block}, {digest.Chains} hash chains")
                : string.Create(CultureInfo.InvariantCulture, $"{digest.Path}: {digest.Mode}, {digest.Chains} hash chains"));
            return ExitCodes.Ok;
        }));
        return export;
    }

    private static Task<int> RunAsync(ParseResult result, Func<IAuditIntegrity, TextWriter, TextWriter, Task<int>> action)
    {
        var (stdout, stderr) = (result.InvocationConfiguration.Output, result.InvocationConfiguration.Error);
        return CliServices.RunAsync(
            stderr,
            async services =>
            {
                try
                {
                    return await action(services.GetRequiredService<IAuditIntegrity>(), stdout, stderr);
                }
                catch (AuditWriteException ex)
                {
                    await stderr.WriteLineAsync($"AUDIT_UNAVAILABLE: {ex.Message}");
                    return ExitCodes.AuditUnavailable;
                }
            },
            services => services.AddAuditIntegrity(CliServices.Configuration(), jobs: false));
    }

    private static DateOnly? DayOf(ParseResult result, string option) =>
        result.GetValue<string>(option) is not { } text
            ? null
            : DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? day
                : throw new TenantAdminException(TenantAdminError.ValidationFailed, "Nothing was checked.") { Fields = [new(option, "must be a day such as 2026-12-18")] };
}
