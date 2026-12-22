using System.Text;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Places;

/// <summary>What a place name stands for (FR-CAT-014): the data has no city or district.</summary>
public static class PlaceTargets
{
    /// <summary>Code of a branch in the dealer mapping.</summary>
    public const string Branch = "sh_branch";

    /// <summary>A state. The dealer mapping has none yet, so it cannot be used.</summary>
    public const string State = "state";

    /// <summary>The first 1-10 characters of a dealer code.</summary>
    public const string DealerPrefix = "dealer_code_prefix";

    public static IReadOnlyList<string> All { get; } = [Branch, State, DealerPrefix];
}

/// <param name="Id">Id of the row.</param>
/// <param name="Alias">The name as it was entered.</param>
/// <param name="Language"><c>en</c>, <c>hi</c> or <c>hinglish</c>.</param>
/// <param name="TargetType">One of <see cref="PlaceTargets"/>.</param>
/// <param name="TargetCode">The code or its beginning.</param>
/// <param name="Label">Shown to the user; null shows the alias.</param>
public sealed record PlaceAlias(Guid Id, string Alias, string Language, string TargetType, string TargetCode, string? Label)
{
    public const int MaxLength = 100;

    /// <summary>Who made the last change (E14 §5.2); null on a row that was not read from the store.</summary>
    public string? UpdatedBy { get; init; }

    /// <summary>When the last change was made, UTC.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>The form that names are compared in: the same for every way to write them.</summary>
    public static string Normalise(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return string.Join(' ', name.Normalize(NormalizationForm.FormC).ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}

/// <summary>Finds the targets of a place name.</summary>
public interface IPlaceAliasResolver
{
    /// <returns>All targets of the name for this tenant; empty when it is not known. Changes are seen within 60 s.</returns>
    Task<IReadOnlyList<PlaceAlias>> ResolveAsync(Guid tenantId, string name, CancellationToken ct);
}

/// <summary>
/// Changes the place names of a tenant (E06 §3.9, E14 §3.12). Every change is committed only together with its audit event.
/// All methods throw <see cref="TenantAdminException"/>; those that check a code also throw
/// <see cref="TenantDbUnavailableException"/>, and then nothing is stored.
/// </summary>
public interface IPlaceAliasAdmin
{
    Task<IReadOnlyList<PlaceAlias>> ListAsync(TenantContext tenant, CancellationToken ct);

    Task<PlaceAlias> AddAsync(TenantContext tenant, PlaceAliasInput input, Actor actor, CancellationToken ct);

    /// <summary>Stores all rows or none (DR-0236).</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="csv">With the columns <c>alias,language,targetType,targetCode,label</c>.</param>
    /// <param name="dryRun">True to check only.</param>
    /// <param name="actor">Who imports.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<PlaceAliasImport> ImportAsync(TenantContext tenant, string csv, bool dryRun, Actor actor, CancellationToken ct);

    /// <param name="tenant">The tenant.</param>
    /// <param name="id">The row.</param>
    /// <param name="change">Null fields stay as they are.</param>
    /// <param name="actor">Who changes it.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<PlaceAlias> UpdateAsync(TenantContext tenant, Guid id, PlaceAliasInput change, Actor actor, CancellationToken ct);

    Task DeleteAsync(TenantContext tenant, Guid id, Actor actor, CancellationToken ct);
}

/// <summary>What an administrator enters.</summary>
public sealed record PlaceAliasInput
{
    public string? Alias { get; init; }

    public string? Language { get; init; }

    public string? TargetType { get; init; }

    public string? TargetCode { get; init; }

    public string? Label { get; init; }
}

/// <param name="Accepted">Rows without a mistake.</param>
/// <param name="Rejected">The other rows.</param>
/// <param name="Stored">Number of stored rows: all or 0.</param>
public sealed record PlaceAliasImport(int Accepted, IReadOnlyList<RejectedAlias> Rejected, int Stored);

/// <param name="Line">Line in the file; the header is line 1.</param>
/// <param name="Reason">Field and what is wrong with it.</param>
public sealed record RejectedAlias(int Line, string Reason);
