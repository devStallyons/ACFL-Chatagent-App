using Colorfly.Agent.Catalogue.Bundles;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>Section <c>Catalogue</c> (E06 §7.1, E14 §7.1): publishing and overrides.</summary>
internal sealed class CatalogueOptions
{
    public const string Section = "Catalogue";

    /// <summary>How often every instance looks for another Active version (E14 §8.3 <c>catalogue-poll</c>).</summary>
    public int PollSeconds { get; set; } = 30;

    /// <summary>A bundle of exactly this size is accepted, one byte more is not.</summary>
    public long MaxBundleBytes { get; set; } = CatalogueBundle.DefaultMaxBytes;

    /// <summary>How long a process keeps the overrides of a tenant (FR-CAT-008).</summary>
    public int OverrideRefreshSeconds { get; set; } = 60;

    /// <summary>Where the published bundles are unpacked; empty takes a folder in the temp folder of the process.</summary>
    public string? BundleVolume { get; set; }

    /// <summary><c>Catalogue:Examples:K</c> and <c>MinScore</c> (E06 §7.1, FR-CAT-011).</summary>
    public ExampleOptions Examples { get; set; } = new();

    public string BundleFolder => string.IsNullOrWhiteSpace(BundleVolume) ? Path.Combine(Path.GetTempPath(), "colorfly-catalogue") : BundleVolume;

    /// <summary>
    /// Where <c>POST …/catalogue/drafts/{draftId}/publish</c> writes the YAML for the catalogue PR (FR-CAT-013); the CLI takes
    /// <c>--out</c>. Empty takes a folder in the temp folder of the process.
    /// </summary>
    public string? DraftExportPath { get; set; }

    public string DraftExportFolder => string.IsNullOrWhiteSpace(DraftExportPath) ? Path.Combine(Path.GetTempPath(), "colorfly-drafts") : DraftExportPath;
}

internal sealed class CatalogueOptionsValidator : IValidateOptions<CatalogueOptions>
{
    public ValidateOptionsResult Validate(string? name, CatalogueOptions options) => options switch
    {
        { PollSeconds: < 5 or > 60 } => ValidateOptionsResult.Fail($"{CatalogueOptions.Section}:PollSeconds must be from 5 to 60."),
        { MaxBundleBytes: < 1_024 or > 100L * 1024 * 1024 } => ValidateOptionsResult.Fail($"{CatalogueOptions.Section}:MaxBundleBytes must be from 1 KB to 100 MB."),
        { OverrideRefreshSeconds: < 10 or > 300 } => ValidateOptionsResult.Fail($"{CatalogueOptions.Section}:OverrideRefreshSeconds must be from 10 to 300."),
        { Examples.K: < 0 or > 5 } => ValidateOptionsResult.Fail($"{CatalogueOptions.Section}:Examples:K must be from 0 to 5."),
        { Examples.MinScore: < 0 or > 1 } => ValidateOptionsResult.Fail($"{CatalogueOptions.Section}:Examples:MinScore must be from 0 to 1."),
        _ => ValidateOptionsResult.Success,
    };
}

/// <summary>Section <c>Catalogue:Examples</c>: how many approved examples a Tier 3 context gets, and how near they must be.</summary>
internal sealed class ExampleOptions
{
    public int K { get; set; } = 5;

    public double MinScore { get; set; } = 0.20;
}
