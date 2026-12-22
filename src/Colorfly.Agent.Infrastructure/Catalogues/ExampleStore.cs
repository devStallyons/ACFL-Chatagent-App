using Colorfly.Agent.Catalogue.Search;
using Colorfly.Agent.Core.Catalogues;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>
/// The active approved examples in memory, for <see cref="IExampleStore.Nearest"/> (FR-CAT-011). This process reloads them
/// after every change it makes; the others with the catalogue poll (<c>Catalogue:PollSeconds</c>).
/// </summary>
/// <param name="repository">Null without an agent database: then the store stays empty.</param>
/// <param name="stopWords">The stop words of the loaded catalogue, as its search leaves them out.</param>
internal sealed class ExampleStore(ExampleRepository? repository, Func<IReadOnlySet<string>?> stopWords, IOptions<CatalogueOptions> options) : IExampleStore
{
    private volatile ExampleIndex index = ExampleIndex.Empty;

    /// <summary>Active examples in memory.</summary>
    public int Count => index.Count;

    public IReadOnlyList<ApprovedExample> Nearest(string question, int k = 5)
    {
        var settings = options.Value.Examples;
        return index.Nearest(question, Math.Min(k, settings.K), settings.MinScore);
    }

    /// <summary>Uses these examples from now on; retired ones are left out.</summary>
    public void Use(IEnumerable<ApprovedExample> examples) => index = new ExampleIndex(examples, stopWords());

    /// <exception cref="Core.Runs.RunStoreException">The agent database cannot be used; the examples in memory stay.</exception>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (repository is not null)
        {
            Use(await repository.ReadActiveAsync(ct));
        }
    }
}
