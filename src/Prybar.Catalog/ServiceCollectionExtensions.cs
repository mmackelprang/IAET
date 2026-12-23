using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Catalog;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPrybarCatalog(this IServiceCollection services,
        string connectionString = "DataSource=catalog.db")
    {
        services.AddDbContext<CatalogDbContext>(options =>
            options.UseSqlite(connectionString));
        services.AddScoped<Prybar.Core.Abstractions.IEndpointCatalog, SqliteCatalog>();
        services.AddScoped<Prybar.Core.Abstractions.IStreamCatalog, SqliteStreamCatalog>();
        return services;
    }
}
