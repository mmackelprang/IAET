using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Export;

/// <summary>
/// Extension methods for registering Prybar Export services with the DI container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers all <c>Prybar.Export</c> services with the DI container.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    public static IServiceCollection AddPrybarExport(this IServiceCollection services)
    {
        return services;
    }
}
