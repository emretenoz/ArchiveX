namespace ArchiveX.Application.Catalog;

public interface ICatalogStatistics
{
    Task<CatalogStatistics> GetAsync(CancellationToken cancellationToken = default);
}
