using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Admin;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Core.Catalogues;

/// <summary>
/// The dynamic-report harvest (FR-CAT-013, E06 §3.8 UC-CAT-08): reads the registry views of a tenant and writes one draft
/// per active registry row into <c>app.catalogue_draft</c>. Drafts never reach the catalogue in use, search or the prompt
/// (BR-CAT-E06-20).
/// </summary>
public interface IDynamicReportHarvester
{
    /// <summary>The CLI runs it at once; the admin API runs it as a job of the queue <c>admin</c>.</summary>
    /// <param name="tenant">The tenant whose registry is read with its read-only login.</param>
    /// <param name="dryRun">Count only; nothing is written.</param>
    /// <param name="actor">Who started it, for the audit trail.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="AdminJobException"><c>registry_not_found</c>: the registry views are not in schema <c>ai</c>; nothing written.</exception>
    /// <exception cref="TenantDbUnavailableException">The database of the tenant cannot be reached; nothing written.</exception>
    Task<HarvestSummary> HarvestAsync(TenantContext tenant, bool dryRun, Actor actor, CancellationToken ct);
}

/// <summary>Starts harvests in the background (E14 §3.13 step 1: Hangfire, queue <c>admin</c>).</summary>
public interface IHarvestJobs
{
    /// <returns>The id of the job, as <c>GET /admin/v1/jobs</c> shows it.</returns>
    /// <exception cref="TenantAdminException">The job store cannot be used.</exception>
    string Enqueue(TenantContext tenant, bool dryRun, Actor actor);
}

/// <summary>
/// Review of the drafts (E14 §3.13, E06 §3.8 step 8, BR-ADM-E14-25). Routes <c>/admin/v1/tenants/{tenantId}/catalogue/drafts</c>;
/// CLI <c>catalogue drafts list|show|edit|publish|reject</c>. Publishing only exports YAML for a catalogue PR: the catalogue in
/// use never changes here.
/// </summary>
public interface ICatalogueDraftAdmin
{
    /// <param name="tenant">Whose drafts.</param>
    /// <param name="status">One of <see cref="DraftStatuses.All"/>, or null for all.</param>
    /// <param name="page">From 1.</param>
    /// <param name="pageSize">1-200.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>By table, the newest revision first.</returns>
    Task<AdminPage<CatalogueDraft>> ListAsync(TenantContext tenant, string? status, int page, int pageSize, CancellationToken ct);

    /// <exception cref="TenantAdminException">404 when the tenant has no such draft.</exception>
    Task<CatalogueDraft> GetAsync(TenantContext tenant, Guid draftId, CancellationToken ct);

    /// <summary>Changes the reviewable fields; every field given counts as confirmed.</summary>
    /// <exception cref="TenantAdminException">400 naming the field, 404, 409 when the draft is no longer a draft.</exception>
    Task<CatalogueDraft> EditAsync(TenantContext tenant, Guid draftId, DraftEdit edit, Actor actor, CancellationToken ct);

    /// <summary>Checks BR-ADM-E14-25, writes the entry as YAML into the folder and sets the status <c>published</c>.</summary>
    /// <param name="tenant">Whose draft.</param>
    /// <param name="draftId">The draft.</param>
    /// <param name="reviewer">Name of the reviewer; required.</param>
    /// <param name="folder">Where the YAML goes; null takes <c>Catalogue:DraftExportFolder</c>.</param>
    /// <param name="actor">Who publishes.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="TenantAdminException">400 naming every missing item, 404, 409.</exception>
    Task<DraftPublication> PublishAsync(TenantContext tenant, Guid draftId, string? reviewer, string? folder, Actor actor, CancellationToken ct);

    /// <summary>Sets the status <c>rejected</c> with the reason; a later harvest skips the row until it changes.</summary>
    /// <exception cref="TenantAdminException">400 without a reason or for an excluded draft, 404, 409.</exception>
    Task<CatalogueDraft> RejectAsync(TenantContext tenant, Guid draftId, string? reason, Actor actor, CancellationToken ct);
}

/// <summary>The statuses of a draft (E06 §6 <c>catalogue_draft.status</c>).</summary>
public static class DraftStatuses
{
    public const string Draft = "draft";
    public const string Published = "published";
    public const string Rejected = "rejected";

    /// <summary>A report of an area that the first release must not answer [DR-0226]; it can be neither published nor rejected.</summary>
    public const string Excluded = "excluded";

    public static IReadOnlyList<string> All { get; } = [Draft, Published, Rejected, Excluded];
}

/// <summary>What a harvest did (E06 §3.8 step 7).</summary>
/// <param name="Created">Registry rows seen for the first time, outside the excluded areas.</param>
/// <param name="Updated">Rows whose <c>LMD</c> or columns changed: a new revision.</param>
/// <param name="Unchanged">Rows as at the last harvest: skipped.</param>
/// <param name="Excluded">New or changed rows of an excluded area [DR-0226].</param>
/// <param name="DryRun">True when nothing was written.</param>
public sealed record HarvestSummary(int Created, int Updated, int Unchanged, int Excluded, bool DryRun);

/// <summary>A value that the harvest may have guessed (E06 §3.8 step 4).</summary>
/// <param name="Value">The value.</param>
/// <param name="Suggested">True while nobody has confirmed it.</param>
public sealed record DraftValue<T>(T Value, bool Suggested)
{
    /// <summary>What the reviewer should check.</summary>
    public string? Note { get; init; }
}

/// <param name="En">From <c>REPORT_NAME</c>.</param>
/// <param name="Hi">Null until the reviewer gives one; the export then uses the English title.</param>
public sealed record DraftTitle(string En, string? Hi);

/// <param name="Suggested">True while they are the words of the report name.</param>
public sealed record DraftSynonyms(IReadOnlyList<string> En, IReadOnlyList<string> Hi, IReadOnlyList<string> Hinglish, bool Suggested);

/// <summary>As <c>scopeColumn</c> of a report (E06 §5.2).</summary>
/// <param name="Column">An output column; null with <c>mode: unscoped</c>.</param>
/// <param name="KeyType"><c>dealer</c>, <c>accessory_dealer</c>, <c>mdd</c> or <c>none</c>.</param>
/// <param name="Mode"><c>predicate</c> or <c>unscoped</c>.</param>
public sealed record DraftScope(string? Column, string KeyType, string Mode);

/// <summary>One column of the report.</summary>
/// <param name="Name">Name in the proposed view: lower snake case.</param>
/// <param name="Source">Name in the <c>DTBL_*</c> table.</param>
/// <param name="SqlType">Type in the table.</param>
/// <param name="Type">Field type of the catalogue.</param>
/// <param name="Unit">For a number: <c>INR</c>, <c>units</c>, <c>percent</c> or another unit; null when none could be guessed.</param>
/// <param name="Pii"><c>none</c>, <c>name</c>, <c>phone</c>, <c>email</c>, <c>address</c>, <c>govt_id</c> or <c>other</c>.</param>
public sealed record DraftColumn(string Name, string Source, string SqlType, DraftValue<string> Type, DraftValue<string?> Unit, DraftValue<string> Pii)
{
    /// <summary>Types that need a unit before the draft can be published.</summary>
    public static IReadOnlyList<string> NumericTypes { get; } = ["int", "decimal", "currency", "percent"];

    [JsonIgnore]
    public bool IsNumeric => NumericTypes.Contains(Type.Value, StringComparer.Ordinal);
}

/// <summary>The proposed report entry of a draft (E06 §3.8 step 3).</summary>
/// <param name="Id"><c>dyn_&lt;role&gt;_&lt;name&gt;</c>.</param>
/// <param name="Title">Title.</param>
/// <param name="Synonyms">Words that users may use.</param>
/// <param name="AllowedRoles">Portal roles, from the role in the table name and <c>REPORT_IN</c>.</param>
/// <param name="ScopeColumn">Null until the reviewer sets it.</param>
/// <param name="FreshnessDataset">Empty until the reviewer sets it.</param>
/// <param name="UnitScale">Unit of the amounts as stored.</param>
/// <param name="BackingObject">The proposed view <c>ai.v_dtbl_&lt;role&gt;_&lt;name&gt;</c>, which a DBA still has to create and review.</param>
/// <param name="Output">The columns in the order of the table.</param>
public sealed record DraftEntry(
    string Id,
    DraftTitle Title,
    DraftSynonyms Synonyms,
    DraftValue<IReadOnlyList<string>> AllowedRoles,
    DraftScope? ScopeColumn,
    IReadOnlyList<string> FreshnessDataset,
    DraftValue<string> UnitScale,
    string BackingObject,
    IReadOnlyList<DraftColumn> Output);

/// <summary>One revision of the draft of one registry row (E06 §6 <c>catalogue_draft</c>).</summary>
/// <param name="DraftId">Id of the revision.</param>
/// <param name="TableName"><c>REPORT_TABLE_NAME</c>.</param>
/// <param name="ReportName"><c>REPORT_NAME</c>.</param>
/// <param name="ReportIn"><c>REPORT_IN</c>.</param>
/// <param name="RegistryLmd"><c>LMD</c> of the registry row when it was harvested, in the time of the portal (no zone).</param>
/// <param name="Revision">From 1; a changed registry row gets the next one.</param>
/// <param name="Status">One of <see cref="DraftStatuses.All"/>.</param>
/// <param name="ExcludedArea">The area of <c>excluded-areas.yaml</c>, for status <c>excluded</c>.</param>
/// <param name="Entry">The proposed entry.</param>
/// <param name="Findings">What keeps it from being published, such as <c>table not found</c>.</param>
/// <param name="ReviewedBy">Reviewer of the publication, or who rejected it.</param>
/// <param name="ReviewedAt">When.</param>
/// <param name="Reason">Why it was rejected.</param>
/// <param name="ExportPath">The YAML written when it was published.</param>
/// <param name="CreatedAt">When the harvest wrote it.</param>
/// <param name="UpdatedAt">Last change.</param>
public sealed record CatalogueDraft(
    Guid DraftId,
    string TableName,
    string ReportName,
    string? ReportIn,
    DateTime? RegistryLmd,
    int Revision,
    string Status,
    string? ExcludedArea,
    DraftEntry Entry,
    IReadOnlyList<string> Findings,
    string? ReviewedBy,
    DateTimeOffset? ReviewedAt,
    string? Reason,
    string? ExportPath,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The result of a publication: the draft, now <c>published</c>, and the YAML for the PR.</summary>
/// <param name="Draft">The draft.</param>
/// <param name="Path">The YAML file.</param>
public sealed record DraftPublication(CatalogueDraft Draft, string Path);
