namespace Colorfly.Agent.Catalogue;

/// <summary>The catalogue that is in use.</summary>
public interface ICatalogue
{
    /// <exception cref="InvalidOperationException">There is none.</exception>
    CatalogueSnapshot Current { get; }
}
